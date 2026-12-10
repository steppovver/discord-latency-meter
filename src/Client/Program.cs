using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DelayMeasure.Core;
using DelayMeasure.WindowsAudio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DelayMeasure.Client;

internal static class Program
{
    private static readonly Dictionary<string, string> CommandArguments = new(StringComparer.Ordinal)
    {
        ["list"] = "[mic|loopback]",
        ["record"] = "mic|loopback <number|ID> <new.wav> <seconds 2..11> --consent",
        ["match"] = "<microphone-A.wav> <loopback-B.wav>",
        ["self-test"] = "[synthetic-WAV-directory]",
        ["play"] = "<file.wav> <output-number|ID>",
        ["discord"] = "a|b <number|ID> --consent",
        ["setup"] = "",
        ["config"] = "[show|token [ssh|clear]|reset]",
        ["trust"] = "[list|add|revoke <name>|clear]",
        ["report"] = "latest",
        ["lab-agent"] = "[b <loopback-number|ID>] --consent [--save-audio] [--reports <directory>] [--peer <name>|--one-time]",
        ["lab"] = "[a <mic-number|ID>] --consent [--rounds 1..30] [--mode manual|playback] " +
            "[--peer <name>|--one-time] " +
            "[--wav <file.wav> --output <speaker-number|ID> --volume 1..50] [--pause-ms 500..10000] [--reports <directory>] [--save-audio]",
        ["lab-control"] = "<mic-number|ID> <playback-number|ID> <speech.wav> <volume 1..50> <directory> --consent --save-audio",
        ["analyze-audio"] = "--a <a.wav> --b <b.wav> --output <analysis.json> [--lab-results <results.json>]",
    };

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        if (args.Length == 0)
            return await Menu.Run(SettingsStore.Local());
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            switch (args)
            {
                case ["help"] or ["--help"]:
                    return Usage(0);
                case ["help", var topic] when CommandArguments.ContainsKey(topic):
                    return Usage(0, topic);
                case [var command, "--help"] when CommandArguments.ContainsKey(command):
                    return Usage(0, command);
                case ["list", ..] when args.Length <= 2:
                    if (args.Length == 1 || args[1] == "mic")
                        List(ProbeMode.Capture);
                    if (args.Length == 1 || args[1] == "loopback")
                        List(ProbeMode.Loopback);
                    return args.Length == 1 || args[1] is "mic" or "loopback" ? 0 : Usage(2);
                case ["record", var role, var device, var path, var seconds, "--consent"]:
                    if (!int.TryParse(seconds, out int duration) || duration is < 2 or > 11)
                        throw new ArgumentException("Specify a duration from 2 to 11 seconds.");
                    RecordingFiles.CheckNew(path);
                    var recording = WasapiProbe.Record(ParseMode(role), Endpoint(ParseMode(role), device),
                        TimeSpan.FromSeconds(duration), new(Guid.NewGuid()), Console.Out, cancel.Token,
                        () => Console.WriteLine("Capture started. Say the test phrase or start playback."));
                    RecordingFiles.Save(path, recording);
                    return 0;
                case ["match", var source, var receiver]:
                    return OfflineMatch(source, receiver);
                case ["self-test", ..] when args.Length <= 2:
                    return SelfTest(args.Length == 2 ? args[1] : null);
                case ["play", var wav, var outputDevice]:
                    Play(wav, Endpoint(ProbeMode.Loopback, outputDevice), cancel.Token);
                    return 0;
                case ["discord", var role, var device, "--consent"]:
                    return await DiscordTrial.Run(ParseMode(role), device, cancel.Token);
                case ["setup"]:
                    return await SetupCli.Setup(SettingsStore.Local(), cancel.Token);
                case ["config", .. var config]:
                    return await SetupCli.Config(SettingsStore.Local(), config, cancel.Token);
                case ["trust", .. var trust]:
                    return SetupCli.Trust(SettingsStore.Local(), trust);
                case ["report", "latest"]:
                    return LatestReport.Print(SettingsStore.Local().Reports, Console.Out);
                case ["lab-agent", "b", var device, .. var agentOptions]:
                    return await LabCli.Agent(device, agentOptions, cancel.Token);
                case ["lab", "a", var device, .. var options]:
                    return await LabCli.Sender(device, options, cancel.Token);
                case ["lab-agent", .. var agentOptions]:
                    return await LabCli.Agent(null, agentOptions, cancel.Token);
                case ["lab", .. var labOptions]:
                    return await LabCli.Sender(null, labOptions, cancel.Token);
                case ["lab-control", var mic, var render, var wav, var volumeText, var root, "--consent", "--save-audio"]:
                    if (!int.TryParse(volumeText, NumberStyles.None, CultureInfo.InvariantCulture, out int volume))
                        throw new ArgumentException("Specify the volume as an integer from 1 to 50.");
                    return await LabControl.Run(mic, render, wav, volume, root, cancel.Token);
                case ["analyze-audio", "--a", var a, "--b", var b, "--output", var report]:
                    return AudioAnalysis.Run(a, b, report, cancel.Token);
                case ["analyze-audio", "--a", var a, "--b", var b, "--output", var report, "--lab-results", var online]:
                    return AudioAnalysis.Run(a, b, report, cancel.Token, online);
                default:
                    return Usage(2);
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(cancel.IsCancellationRequested ? "Operation canceled." : "Operation timed out.");
            return 3;
        }
        catch (TimeoutException error)
        {
            Console.Error.WriteLine(error.Message);
            return 3;
        }
        catch (COMException error)
        {
            Console.Error.WriteLine($"WASAPI error 0x{error.HResult:X8}. Check the audio device and Windows permissions.");
            return 1;
        }
        catch (System.Net.WebSockets.WebSocketException error)
        {
            Console.Error.WriteLine($"Session connection failed. Check the server address, TLS, access token, and the other client's connection. {error.Message}");
            return 1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or OverflowException or System.Text.Json.JsonException or
            System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static int OfflineMatch(string sourcePath, string receiverPath)
    {
        var (source, sourceRate, sourceTiming) = RecordingFiles.Read(sourcePath);
        var (receiver, receiverRate, receiverTiming) = RecordingFiles.Read(receiverPath);
        if (sourceTiming?.Kind == ProbeKind.Loopback || receiverTiming?.Kind == ProbeKind.Microphone)
            throw new ArgumentException("For match, specify microphone recording A first and Loopback recording B second.");
        var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, sourceRate));
        var match = SpeechMatcher.Match(reference.Samples, SpeechMatcher.Resample(receiver, receiverRate));
        PrintMatch(match);
        if (!match.Found)
            return 4;
        PrintPositions(reference.CenterSample, match.ReceiverStartSample + reference.Samples.Length / 2);
        PrintTiming("A", sourceTiming, reference.StartSample, source.Length);
        PrintTiming("B", receiverTiming, match.ReceiverStartSample, receiver.Length);
        Console.WriteLine("One-way latency A to B is unknown. The recordings have independent start times and no shared clock map.");
        return 0;
    }

    private static void PrintTiming(string role, RecordingTiming? timing, int start, int count)
    {
        if (timing is null)
        {
            Console.WriteLine($"{role}: WASAPI metadata is missing.");
            return;
        }
        if (!timing.TryLocate(start, SpeechMatcher.ReferenceSamples, count, out var stamp))
        {
            Console.WriteLine($"{role}: The window has no continuous, valid WASAPI timestamps.");
            return;
        }
        Console.WriteLine($"{role}: {timing.EndpointName} | QPC {stamp.Nanoseconds} ns | epoch {stamp.Epoch.Id}");
    }

    private static int SelfTest(string? directory)
    {
        bool passed = true;
        foreach (bool distorted in new[] { false, true })
        {
            var (source, receiver) = SyntheticSpeech.Create(distorted);
            var selection = SpeechMatcher.SelectSpeech(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
            if (selection.Reference is not { } reference)
            {
                PrintSelection(selection, 2000);
                passed = false;
                continue;
            }
            var match = SpeechMatcher.Match(Pcm16.Decode(Pcm16.Encode(reference.Samples)),
                SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate));
            double lag = (match.ReceiverStartSample - reference.StartSample) / 16d;
            bool ok = match.Found && Math.Abs(lag - SyntheticSpeech.ShiftMs) <= 5;
            Console.WriteLine($"Synthetic test, distortion={(distorted ? "yes" : "no")}: expected {SyntheticSpeech.ShiftMs} ms, " +
                $"observed {(match.Found ? $"{lag:F0} ms" : "no match")}, {(ok ? "PASS" : "FAIL")}.");
            PrintMatch(match);
            passed &= ok;
            if (directory is not null && distorted)
            {
                Directory.CreateDirectory(directory);
                RecordingFiles.WriteWave(Path.Combine(directory, "synthetic-source.wav"), source, SyntheticSpeech.SourceRate);
                RecordingFiles.WriteWave(Path.Combine(directory, "synthetic-receiver.wav"), receiver, SyntheticSpeech.ReceiverRate);
            }
        }
        var (clean, duplicate) = SyntheticSpeech.Create(false, duplicate: true);
        var repeatSource = SpeechMatcher.SelectSpeech(SpeechMatcher.Resample(clean, SyntheticSpeech.SourceRate));
        var duplicateMatch = repeatSource.Reference is { } clip
            ? SpeechMatcher.Match(clip.Samples, SpeechMatcher.Resample(duplicate, SyntheticSpeech.ReceiverRate))
            : null;
        bool rejected = duplicateMatch?.Status == "Ambiguous";
        Console.WriteLine($"Synthetic test, repeated clip: {duplicateMatch?.Status ?? repeatSource.Status}, {(rejected ? "PASS" : "FAIL")}.");
        return passed && rejected ? 0 : 4;
    }

    internal static void PrintSelection(SpeechSelection selection, double recordingMs)
    {
        Console.WriteLine($"A capture: {recordingMs:F0} ms of PCM | peak {selection.PeakFullScale:F6} full scale.");
        if (selection.NoiseFloorRms is { } floor)
            Console.WriteLine($"A source activity: {selection.AbsoluteActiveMs} ms above band floor | noise floor RMS estimate {floor:F6} " +
                $"| {selection.ActiveMs} ms active above noise (power > {SpeechMatcher.NoisePowerRatio:F0}x floor) " +
                $"| longest run {selection.LongestActiveMs} ms.");
        Console.WriteLine($"A reference checks (1500 ms): band activity >= {SpeechMatcher.MinimumSourceActiveMs} ms, " +
            $"above noise >= {SpeechMatcher.MinimumAboveNoiseMs} ms, continuous >= {SpeechMatcher.MinimumContinuousMs} ms, " +
            $"each third >= {SpeechMatcher.MinimumThirdMs} ms and >= {SpeechMatcher.MinimumModulatedBands} modulated bands.");
        if (selection.Reference is { } clip)
        {
            double startMs = 1000d * clip.StartSample / SpeechMatcher.SampleRate;
            double endMs = 1000d * (clip.StartSample + clip.Samples.Length) / SpeechMatcher.SampleRate;
            Console.WriteLine($"A reference: [{startMs:F1} .. {endMs:F1}) ms from recording start (offset {startMs:F1} ms) " +
                $"| active {selection.SelectedActiveMs} ms | longest {selection.SelectedLongestActiveMs} ms " +
                $"| weakest third {selection.SelectedWeakestThirdMs} ms | minimum modulated bands per third {selection.SelectedMinimumModulatedBands}.");
            return;
        }
        string reason = selection.Status switch
        {
            "SourceTooShort" => "Less than 1500 ms of PCM was captured.",
            "InsufficientSourceActivity" => "No 1500 ms window meets both activity totals. Check the mic and speak after the prompt.",
            "SourceActivityTooBrief" => $"No candidate has {SpeechMatcher.MinimumContinuousMs} ms of continuous activity.",
            "FragmentActivityTooSparse" => $"No candidate has {SpeechMatcher.MinimumThirdMs} ms of activity in each third.",
            "InsufficientSpectralVariation" => "At least one third of every activity-qualified clip lacks enough changing frequency bands.",
            _ => "No activity-qualified structured clip has continuous WASAPI anchors."
        };
        Console.WriteLine($"A reference rejected: {selection.Status}. {reason}");
    }

    internal static void PrintMatch(SpeechMatch match)
    {
        bool evaluated = match.SourceActiveMs.HasValue && match.Status != "InsufficientSourceActivity";
        Console.WriteLine($"DSP log-band ZNCC v0: {match.Status}" +
            (evaluated ? $" | score {match.Score:F3} (min {SpeechMatcher.MinimumScore:F2}) " +
                $"| margin {match.Margin:F3} (min {SpeechMatcher.MinimumMargin:F2}, competitor outside +/-{SpeechMatcher.PeakExclusionMs} ms)" : "") +
            (match.Found ? $" | observed width/spread up to {match.ObservedSpreadMs:F1} ms" : ""));
        if (match.SourceActiveMs is { } activity)
            Console.WriteLine($"DSP reference band activity: {activity:F0} ms (min {SpeechMatcher.MinimumSourceActiveMs} ms).");
        if (match.SubwindowScores is { } scores)
            Console.WriteLine($"DSP subwindows 1/2/3: {string.Join(" / ", scores.Select(score => $"{score:F3}"))} " +
                $"(each >= {SpeechMatcher.MinimumScore:F2}).");
        if (match.SubwindowSpreadMs is { } spread)
            Console.WriteLine($"DSP subwindow alignment spread: {spread:F0} ms (max {SpeechMatcher.MaximumSpreadMs} ms).");
        if (match.PeakRadiusMs is { } radius)
            Console.WriteLine($"DSP peak radius within {SpeechMatcher.PeakDrop:F2} of best score: {radius:F0} ms " +
                $"(max {SpeechMatcher.PeakExclusionMs} ms, touches search boundary: {match.PeakTouchesBoundary}).");
        else if (match.PeakTouchesBoundary)
            Console.WriteLine("DSP peak is at the search boundary. A match needs receiver audio on both sides.");
    }

    internal static void PrintPositions(int source, int receiver) =>
        Console.WriteLine($"Match centers from the start of each recording: A {source / 16d:F1} ms, B {receiver / 16d:F1} ms.");

    internal static ProbeMode ParseMode(string role) => role switch
    {
        "mic" or "a" => ProbeMode.Capture,
        "loopback" or "b" => ProbeMode.Loopback,
        _ => throw new ArgumentException("Specify mic or loopback for record, or a or b for discord.")
    };

    internal static string Endpoint(ProbeMode mode, string selector) =>
        ResolveEndpoint(WasapiProbe.List(mode), selector).Id;

    internal static AudioEndpoint ResolveEndpoint(IReadOnlyList<AudioEndpoint> endpoints, string selector)
    {
        if (int.TryParse(selector, out int index) && index >= 1 && index <= endpoints.Count)
            return endpoints[index - 1];
        foreach (var endpoint in endpoints)
            if (endpoint.Id == selector)
                return endpoint;
        throw new ArgumentException("Audio device not found. Run list to see active devices.");
    }

    private static void List(ProbeMode mode)
    {
        var endpoints = WasapiProbe.List(mode);
        Console.WriteLine(mode == ProbeMode.Capture ? "Microphones (mic)" : "Playback devices (Loopback)");
        for (int i = 0; i < endpoints.Count; i++)
            Console.WriteLine($"  {i + 1}. {endpoints[i].Name} | {endpoints[i].Id}");
        if (endpoints.Count == 0)
            Console.WriteLine("  No active devices.");
    }

    private static int Usage(int code, string? command = null)
    {
        if (command is null)
        {
            foreach (var (name, arguments) in CommandArguments)
                Console.WriteLine($"DelayMeter {name} {arguments}");
            Console.WriteLine("DelayMeter help [command]");
        }
        else
            Console.WriteLine($"DelayMeter {command} {CommandArguments[command]}");
        return code;
    }

    private static void Play(string path, string endpoint, CancellationToken token)
    {
        using var source = new WaveFileReader(path);
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDevice(endpoint);
        using var output = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().WithLatency(50).Build();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is { } failure)
                completed.TrySetException(failure);
            else
                completed.TrySetResult();
        };
        output.Init(source);
        output.Play();
        completed.Task.WaitAsync(token).GetAwaiter().GetResult();
    }
}
