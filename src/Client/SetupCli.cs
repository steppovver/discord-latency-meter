using System.Diagnostics;
using System.Globalization;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class SetupCli
{
    public static async Task<int> Setup(SettingsStore store, CancellationToken token)
    {
        var old = store.Load();
        string role = Choice("Role", old.Role ?? "a", "a", "b");
        string server = SettingsStore.ParseServer(Prompt("Server",
            old.Server ?? Environment.GetEnvironmentVariable("DLM_SERVER") ?? SettingsStore.DefaultServer)).AbsoluteUri;
        var settings = old with { Role = role, Server = server };
        if (role == "a")
        {
            string mode = Choice("Lab mode", old.LastSenderMode ?? old.A?.Mode ?? "manual", "manual", "playback");
            var previous = old.SenderFor(mode);
            var microphone = Device("A microphone", ProbeMode.Capture, previous?.Microphone);
            int rounds = Number("Number of attempts", previous?.Rounds ?? 3, 1, LabProtocol.MaximumRounds);
            int pause = Number("Pause between attempts (ms)", previous?.PauseMs ?? 1500, 500, 10000);
            var output = mode == "playback" ? Device("A playback output", ProbeMode.Loopback, previous?.Output) : null;
            int volume = mode == "playback" ? Number("Digital volume percent", previous?.Volume ?? LabPlayback.DefaultVolumePercent,
                1, LabPlayback.MaximumVolumePercent) : LabPlayback.DefaultVolumePercent;
            await ConfigureToken(store, role, token);
            var wave = mode == "playback" ? await SetupAudio.Configure(store, token) : null;
            settings = settings.WithSender(new(microphone, output, mode, volume, rounds, pause, wave));
        }
        else
        {
            settings = settings with { B = Device("B final playback output for loopback", ProbeMode.Loopback, old.B) };
            await ConfigureToken(store, role, token);
        }

        store.Save(settings);
        Console.WriteLine("Saved settings for this Windows user.");
        if (Choice("Enroll a trusted peer now?", "no", "yes", "no") == "yes")
            return Trust(store, ["add"]);
        return 0;
    }

    public static async Task<int> Config(SettingsStore store, string[] arguments, CancellationToken token)
    {
        switch (arguments)
        {
            case [] or ["show"]:
                var settings = store.Load();
                Console.WriteLine($"Role: {settings.Role?.ToUpperInvariant() ?? "unset"}");
                Console.WriteLine($"Saved server: {settings.Server ?? "unset"}");
                Console.WriteLine($"Saved token: {(store.HasToken ? "present (Windows DPAPI)" : "unset")}");
                foreach (string variable in new[] { "DLM_SERVER", "DLM_TOKEN", "DLM_LAB_CODE" })
                    if (Environment.GetEnvironmentVariable(variable) is not null)
                        Console.WriteLine($"{variable} environment override is set.");
                Console.WriteLine($"A last mode: {settings.LastSenderMode ?? settings.A?.Mode ?? "unset"}");
                foreach (string mode in new[] { "manual", "playback" })
                {
                    if (settings.SenderFor(mode) is not { } a)
                        continue;
                    PrintEndpoint("A microphone", a.Microphone);
                    PrintEndpoint("A output", a.Output);
                    Console.WriteLine($"A lab: {a.Mode}, {a.Rounds} attempts, {a.PauseMs} ms pause, playback volume {a.Volume}%");
                    if (a.Wave is { } wave)
                        Console.WriteLine($"Test WAV: {wave.Path} | SHA-256 {wave.Sha256}");
                }
                PrintEndpoint("B loopback", settings.B);
                Console.WriteLine($"Reports: {store.Reports}");
                return 0;
            case ["token"]:
                store.SetToken(Secret("Server token"));
                Console.WriteLine("Saved the server token with Windows DPAPI.");
                return 0;
            case ["token", "ssh"]:
                if (store.Load().Role != "a")
                    throw new ArgumentException("SSH token retrieval is available on A. Run DelayMeter setup.");
                store.SetToken(await FetchToken(token));
                Console.WriteLine("Saved the server token with Windows DPAPI.");
                return 0;
            case ["token", "clear"]:
                store.RevokeToken();
                Console.WriteLine("Removed the saved token from this Windows account.");
                return 0;
            case ["reset"]:
                if (Choice("Remove settings, saved token, and trusted peers?", "no", "yes", "no") == "yes")
                {
                    store.Reset();
                    Console.WriteLine("Configuration reset. The test WAV and reports are kept.");
                }
                return 0;
            default:
                throw new ArgumentException("Run DelayMeter config --help.");
        }
    }

    public static int Trust(SettingsStore store, string[] arguments)
    {
        var settings = store.Load();
        string role = settings.Role ?? throw new ArgumentException("Run DelayMeter setup and select a role first.");
        if (arguments is ["clear"])
        {
            if (Choice("Remove all trusted peers for this role?", "no", "yes", "no") == "yes")
                store.ClearPeers(role);
            return 0;
        }

        var peers = store.Peers(role);
        switch (arguments)
        {
            case [] or ["list"]:
                foreach (var peer in peers)
                    Console.WriteLine($"{peer.Name} | {peer.Server}");
                if (peers.Length == 0)
                    Console.WriteLine("No trusted peers. Run DelayMeter trust add.");
                return 0;
            case ["revoke", var name]:
                var remaining = peers.Where(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (remaining.Length == peers.Length)
                    throw new ArgumentException("No trusted peer with that name.");
                store.SavePeers(role, remaining);
                Console.WriteLine("Trust revoked here. Stop any running lab process and revoke the peer on the other PC as well.");
                return 0;
            case ["add"]:
                var server = SettingsStore.ParseServer(Environment.GetEnvironmentVariable("DLM_SERVER") ?? settings.Server);
                Console.WriteLine($"Enroll for {server.AbsoluteUri}. Exchange enrollment values privately with the other participant.");
                string alias = Prompt(role == "a" ? "Name for B" : "Name for A");
                if (alias.Length > 64 || alias.StartsWith('-') || alias.Any(char.IsControl) ||
                    peers.Any(p => p.Name.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Choose a unique peer name of 1 to 64 characters.");
                if (Choice("Trust this participant for future explicitly consented lab sessions?", "no", "yes", "no") != "yes")
                    return 0;
                string key = role == "a" ? Wire.NewSecret() : Secret("Enrollment invitation from A").ToUpperInvariant();
                if (!LabPairing.IsSecret(key))
                    throw new ArgumentException("Invalid enrollment invitation.");
                var paired = new TrustedPeer(alias, server.AbsoluteUri, key);
                if (role == "a")
                {
                    if (Console.IsOutputRedirected)
                        throw new InvalidOperationException("Enroll in an interactive console without output redirection.");
                    Console.WriteLine($"Private enrollment invitation for B: {key}");
                    Console.WriteLine("On B run setup or trust add. Enter the confirmation shown on B.");
                    if (!Wire.SecretEquals(paired.Confirmation, Secret("Confirmation from B").ToUpperInvariant()))
                        throw new InvalidOperationException("Confirmation did not match. Check the invitation and server on both PCs and enroll again.");
                }
                store.SavePeers(role, [.. peers, paired]);
                if (role == "b")
                    Console.WriteLine($"Confirmation for A: {paired.Confirmation}");
                Console.WriteLine($"Trusted peer '{alias}' saved.");
                return 0;
            default:
                throw new ArgumentException("Run DelayMeter trust --help.");
        }
    }

    internal static SavedEndpoint Device(string label, ProbeMode mode, SavedEndpoint? previous = null)
    {
        var endpoints = WasapiProbe.List(mode);
        if (endpoints.Count == 0)
            throw new InvalidOperationException($"No active devices for {label}. Reconnect or enable a device, then run setup again.");
        int saved = 0;
        Console.WriteLine(label);
        for (int i = 0; i < endpoints.Count; i++)
        {
            var endpoint = endpoints[i];
            Console.WriteLine($"  {i + 1}. {endpoint.Name}");
            if (previous?.Id == endpoint.Id)
                saved = i + 1;
        }
        if (previous is not null && saved == 0)
            Console.WriteLine($"'{previous.Name}' is no longer active. Select its replacement.");
        int selection = Number("Device number", saved == 0 ? null : saved, 1, endpoints.Count);
        return new(endpoints[selection - 1].Id, endpoints[selection - 1].Name);
    }

    private static void PrintEndpoint(string label, SavedEndpoint? endpoint)
    {
        if (endpoint is not null)
            Console.WriteLine($"{label}: {endpoint.Name} | {endpoint.Id}");
    }

    private static async Task ConfigureToken(SettingsStore store, string role, CancellationToken token)
    {
        string? environmentToken = Environment.GetEnvironmentVariable("DLM_TOKEN");
        var choices = new List<string> { "enter" };
        if (role == "a")
            choices.Add("ssh");
        if (!string.IsNullOrWhiteSpace(environmentToken))
            choices.Add("env");
        if (store.HasToken)
            choices.Add("keep");
        string fallback = store.HasToken ? "keep" : choices.Contains("env") ? "env" : "enter";
        while (true)
        {
            string choice = Choice("Server token source", fallback, [.. choices]);
            if (choice == "keep")
                return;
            try
            {
                store.SetToken(choice switch
                {
                    "ssh" => await FetchToken(token),
                    "env" => environmentToken!,
                    _ => Secret("Server token"),
                });
                return;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or TimeoutException)
            {
                Console.WriteLine(error.Message);
                fallback = "enter";
            }
        }
    }

    private static async Task<string> FetchToken(CancellationToken token)
    {
        string ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh))
            throw new InvalidOperationException("Windows OpenSSH is unavailable. Install it or choose enter.");
        var start = new ProcessStartInfo(ssh) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "ConnectionAttempts=2",
            "-o", "StrictHostKeyChecking=yes", "root@79.141.174.15", "sed -n 's/^DLM_TOKEN=//p' /opt/delay-meter/.env" })
            start.ArgumentList.Add(argument);
        start.Environment.Remove("DLM_TOKEN");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows OpenSSH.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("SSH token retrieval timed out. Check connectivity or choose enter.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(output, error);
        }
        string value = (await output).Trim();
        if (process.ExitCode != 0 || value.Length == 0 || value.Any(c => c < 33 || c > 126))
            throw new InvalidOperationException("Could not retrieve the token. Check the VPS host key, SSH key access, and connectivity, or choose enter.");
        return value;
    }

    internal static string Prompt(string label, string? fallback = null)
    {
        while (true)
        {
            Console.Write(fallback is null ? $"{label}: " : $"{label} [{fallback}]: ");
            string input = Console.ReadLine()?.Trim() ?? throw new OperationCanceledException();
            if (input.Length != 0)
                return input;
            if (fallback is not null)
                return fallback;
        }
    }

    internal static string Choice(string label, string fallback, params string[] choices)
    {
        while (true)
        {
            string answer = Prompt($"{label} ({string.Join("/", choices)})", fallback).ToLowerInvariant();
            if (choices.Contains(answer))
                return answer;
        }
    }

    private static int Number(string label, int? fallback, int min, int max)
    {
        while (true)
        {
            if (int.TryParse(Prompt($"{label} ({min}..{max})", fallback?.ToString(CultureInfo.InvariantCulture)),
                NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max)
                return value;
        }
    }

    internal static string Secret(string label)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Enter credentials in an interactive console.");
        Console.Write($"{label} (hidden): ");
        var value = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Escape)
                throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Backspace && value.Count > 0)
                value.RemoveAt(value.Count - 1);
            else if (!char.IsControl(key.KeyChar))
                value.Add(key.KeyChar);
        }
        Console.WriteLine();
        return new string([.. value]).Trim();
    }
}
