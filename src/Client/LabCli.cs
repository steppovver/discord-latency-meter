using System.Globalization;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class LabCli
{
    public static Task<int> Agent(string device, string[] arguments, CancellationToken token)
    {
        string? root = arguments switch
        {
            ["--consent"] => null,
            ["--consent", "--save-audio"] => Path.GetFullPath("lab-audio"),
            ["--consent", "--save-audio", "--reports", var directory] => Path.GetFullPath(directory),
            _ => throw new ArgumentException("Run DelayMeter lab-agent --help.")
        };
        Console.WriteLine("Lab consent: record only the private test call on the selected final output, one window per trial.");
        if (root is not null)
            Console.WriteLine("Audio retention consent: keep the complete local capture for paired, mutually authorized trials.");
        return Connect().Receiver(Program.Endpoint(ProbeMode.Loopback, device), token, root);
    }

    public static async Task<int> Sender(string device, string[] arguments, CancellationToken token)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        bool consent = false, saveAudio = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            string key = arguments[i];
            if (key == "--consent" && !consent)
            {
                consent = true;
                continue;
            }
            if (key == "--save-audio" && !saveAudio)
            {
                saveAudio = true;
                continue;
            }
            if (key is not ("--rounds" or "--mode" or "--wav" or "--output" or "--volume" or "--pause-ms" or "--reports") ||
                i + 1 == arguments.Length || arguments[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(key, arguments[++i]))
                throw new ArgumentException("Invalid lab options. Run DelayMeter lab --help.");
        }
        if (!consent)
            throw new ArgumentException("Lab capture requires --consent from each participant.");
        string mode = options.GetValueOrDefault("--mode", "manual");
        if (mode is not ("manual" or "playback"))
            throw new ArgumentException("Lab mode must be manual or playback.");

        string? path = options.GetValueOrDefault("--wav");
        string? speaker = options.GetValueOrDefault("--output");
        bool playback = mode == "playback";
        if (playback ? path is null || speaker is null : path is not null || speaker is not null || options.ContainsKey("--volume"))
            throw new ArgumentException("Set --wav and --output in playback mode. Playback options apply only in playback mode.");
        int rounds = Number("--rounds", 10, 1, LabProtocol.MaximumRounds);
        int pause = Number("--pause-ms", 1500, 500, 10000);
        int volume = Number("--volume", LabPlayback.DefaultVolumePercent, 1, LabPlayback.MaximumVolumePercent);
        string root = Path.GetFullPath(options.GetValueOrDefault("--reports", "lab-results"));
        string endpoint = Program.Endpoint(ProbeMode.Capture, device);
        string? render = speaker is null ? null : Program.Endpoint(ProbeMode.Loopback, speaker);
        string? renderName = render is null ? null : WasapiProbe.List(ProbeMode.Loopback).First(d => d.Id == render).Name;
        using var player = path is null ? null : new LabPlayback(path, volume);
        var run = Connect();
        string? code = Environment.GetEnvironmentVariable("DLM_LAB_CODE");
        if (code?.Length != 64 || !code.All(Uri.IsHexDigit))
            throw new ArgumentException("Set DLM_LAB_CODE to the one-time pairing code from consenting B.");

        Console.WriteLine("Lab consent: record the selected microphone endpoint for each trial, and relay one 1.5 s reference when selected.");
        Console.WriteLine("Confirm all participants consent and the intended endpoints on A and B are selected.");
        if (saveAudio)
            Console.WriteLine("Audio retention consent: keep the complete local capture for paired, mutually authorized trials.");
        if (playback)
            Console.WriteLine("Discord echo cancellation may suppress acoustic playback. Start with low speaker volume; use Manual if suppression is suspected.");
        return await run.Sender(code, endpoint, new(mode, rounds, root, pause, renderName, playback ? volume : null)
            { SaveAudio = saveAudio, PlaybackWaveSha256 = player?.WaveSha256 },
            player is null ? null : cancellation => player.Play(render!, cancellation), token);

        int Number(string name, int fallback, int min, int max)
        {
            if (!options.TryGetValue(name, out string? value))
                return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < min || number > max)
                throw new ArgumentException($"{name} must be from {min} to {max}.");
            return number;
        }
    }

    private static LabRun Connect()
    {
        var address = Environment.GetEnvironmentVariable("DLM_SERVER");
        var access = Environment.GetEnvironmentVariable("DLM_TOKEN");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)))
            throw new ArgumentException("Set DLM_SERVER to wss://host[:port] or use ws://localhost:port for local testing.");
        if (string.IsNullOrWhiteSpace(access))
            throw new ArgumentException("Set DLM_TOKEN to the server's access token.");
        return new(uri, access, new LabAudio(), Console.Out, Countdown);
    }

    private static void Countdown(CancellationToken token)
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
