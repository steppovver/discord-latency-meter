using System.Globalization;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class LabCli
{
    public static Task<int> Agent(string? device, string[] arguments, CancellationToken token)
    {
        var options = Parse(arguments, sender: false);
        var store = SettingsStore.Local();
        var settings = store.Load();
        RequireRole(device, settings, "b");
        string endpoint = Resolve(ProbeMode.Loopback, device, settings.B).Id;
        var (server, access) = store.Connection(settings);
        var peer = Peer(store, "b", server, options, useProfile: device is null);
        string reports = Path.GetFullPath(options.Values.GetValueOrDefault("--reports", store.Reports));
        Console.WriteLine("Lab consent: record only the private test call on the selected final output, one window per trial.");
        if (options.SaveAudio)
            Console.WriteLine("Audio retention consent: keep the complete local capture for paired, mutually authorized trials.");
        return Connect(server, access).Receiver(endpoint, token, options.SaveAudio ? reports : null, peer, reports);
    }

    public static async Task<int> Sender(string? device, string[] arguments, CancellationToken token)
    {
        var options = Parse(arguments, sender: true);
        var store = SettingsStore.Local();
        var settings = store.Load();
        RequireRole(device, settings, "a");
        var values = options.Values;
        string mode = values.GetValueOrDefault("--mode",
            device is null ? settings.LastSenderMode ?? settings.A?.Mode ?? "manual" : "manual");
        if (mode is not ("manual" or "playback"))
            throw new ArgumentException("Lab mode must be manual or playback.");

        bool playback = mode == "playback";
        var saved = settings.SenderFor(mode) ?? (settings.LastSenderMode is null ? settings.A : null);
        if (!playback && (values.ContainsKey("--wav") || values.ContainsKey("--output") || values.ContainsKey("--volume")))
            throw new ArgumentException("Playback options apply only in playback mode.");
        string? path = playback ? values.GetValueOrDefault("--wav") ?? saved?.Wave?.Path : null;
        if (playback && path is null)
            throw new ArgumentException("Set up the test WAV using DelayMeter setup or provide --wav.");
        int rounds = Number("--rounds", (device is null ? saved?.Rounds : null) ?? 10, 1, LabProtocol.MaximumRounds);
        int pause = Number("--pause-ms", (device is null ? saved?.PauseMs : null) ?? 1500, 500, 10000);
        int volume = Number("--volume", (device is null ? saved?.Volume : null) ?? LabPlayback.DefaultVolumePercent, 1, LabPlayback.MaximumVolumePercent);
        string root = Path.GetFullPath(values.GetValueOrDefault("--reports", store.Reports));
        var endpoint = Resolve(ProbeMode.Capture, device, saved?.Microphone);
        var render = playback ? Resolve(ProbeMode.Loopback, values.GetValueOrDefault("--output"), saved?.Output) : (AudioEndpoint?)null;
        using var player = path is null ? null : new LabPlayback(path, volume);
        if (player is not null && !values.ContainsKey("--wav") && player.WaveSha256 != saved?.Wave?.Sha256)
            throw new InvalidDataException("The saved test WAV has changed. Run DelayMeter setup to validate and save it again.");
        var (server, access) = store.Connection(settings);
        var run = Connect(server, access);
        string? code = Environment.GetEnvironmentVariable("DLM_LAB_CODE");
        if (code is not null && values.ContainsKey("--peer"))
            throw new ArgumentException("DLM_LAB_CODE is set. Clear it to select a trusted peer.");
        var peer = code is null ? Peer(store, "a", server, options, useProfile: device is null) : null;
        if (peer is null)
        {
            if (code is null && Console.IsInputRedirected)
                throw new ArgumentException("Set DLM_LAB_CODE to the one-time pairing code from consenting B.");
            code ??= SetupCli.Secret("One-time pairing code from consenting B");
            if (code.Length != 64 || !code.All(Uri.IsHexDigit))
                throw new ArgumentException("Enter the 64-character one-time pairing code from consenting B.");
        }

        Console.WriteLine("Lab consent: record the selected microphone endpoint for each trial, and relay one 1.5 s reference when selected.");
        Console.WriteLine("Confirm all participants consent and the intended endpoints on A and B are selected.");
        if (options.SaveAudio)
            Console.WriteLine("Audio retention consent: keep the complete local capture for paired, mutually authorized trials.");
        if (playback)
            Console.WriteLine("Discord echo cancellation may suppress acoustic playback. Start with low speaker volume; use Manual if suppression is suspected.");
        return await run.Sender(code, endpoint.Id, new(mode, rounds, root, pause, render?.Name, playback ? volume : null)
            { SaveAudio = options.SaveAudio, PlaybackWaveSha256 = player?.WaveSha256 },
            player is null ? null : cancellation => player.Play(render!.Value.Id, cancellation), token, peer);

        int Number(string name, int fallback, int min, int max)
        {
            if (!values.TryGetValue(name, out string? value))
                return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < min || number > max)
                throw new ArgumentException($"{name} must be from {min} to {max}.");
            return number;
        }
    }

    private static void RequireRole(string? device, LabSettings settings, string role)
    {
        if (device is null && settings.Role != role)
            throw new ArgumentException($"Run DelayMeter setup and choose role {role.ToUpperInvariant()}, or specify an explicit device.");
    }

    private static AudioEndpoint Resolve(ProbeMode mode, string? selector, SavedEndpoint? saved) => selector is not null
        ? Program.ResolveEndpoint(WasapiProbe.List(mode), selector)
        : (saved ?? throw new ArgumentException("Run DelayMeter setup to select an audio device.")).Resolve(WasapiProbe.List(mode));

    private static TrustedPeer? Peer(SettingsStore store, string role, Uri server, Parsed options, bool useProfile)
    {
        string? name = options.Values.GetValueOrDefault("--peer");
        return options.OneTime || !useProfile && name is null ? null : TrustedPeer.Select(store.Peers(role), server, name);
    }

    private sealed record Parsed(Dictionary<string, string> Values, bool SaveAudio, bool OneTime);

    private static Parsed Parse(string[] arguments, bool sender)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < arguments.Length; i++)
        {
            string key = arguments[i];
            if (key is "--consent" or "--save-audio" or "--one-time")
            {
                if (!flags.Add(key))
                    throw new ArgumentException("Duplicate lab option.");
                continue;
            }
            if (!(key is "--reports" or "--peer" || sender && key is ("--rounds" or "--mode" or "--wav" or "--output" or "--volume" or "--pause-ms")) ||
                i + 1 == arguments.Length || arguments[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !values.TryAdd(key, arguments[++i]))
                throw new ArgumentException("Invalid lab options. Run DelayMeter lab --help or lab-agent --help.");
        }
        if (!flags.Contains("--consent"))
            throw new ArgumentException("Lab capture requires --consent from each participant, on each launch.");
        bool oneTime = flags.Contains("--one-time");
        if (oneTime && values.ContainsKey("--peer"))
            throw new ArgumentException("Choose either --one-time or --peer.");
        return new(values, flags.Contains("--save-audio"), oneTime);
    }

    private static LabRun Connect(Uri server, string access) => new(server, access, new LabAudio(), Console.Out, Countdown);

    internal static void Countdown(CancellationToken token)
    {
        for (int seconds = TrialTiming.CountdownSeconds; seconds > 0; seconds--)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine(seconds);
            if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                token.ThrowIfCancellationRequested();
        }
    }
}
