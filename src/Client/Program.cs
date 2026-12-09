using System.Runtime.InteropServices;
using DelayMeasure.Core;
using DelayMeasure.WindowsAudio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DelayMeasure.Client;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            switch (args)
            {
                case [] or ["help"] or ["--help"]:
                    return Usage(0);
                case ["list", ..] when args.Length <= 2:
                    if (args.Length == 1 || args[1] == "mic")
                        List(ProbeMode.Capture);
                    if (args.Length == 1 || args[1] == "loopback")
                        List(ProbeMode.Loopback);
                    return args.Length == 1 || args[1] is "mic" or "loopback" ? 0 : Usage(2);
                case ["record", var role, var device, var path, var seconds, "--consent"]:
                    if (!int.TryParse(seconds, out int duration) || duration is < 2 or > 11)
                        throw new ArgumentException("Укажите длительность от 2 до 11 секунд.");
                    RecordingFiles.CheckNew(path);
                    var recording = WasapiProbe.Record(ParseMode(role), Endpoint(ParseMode(role), device),
                        TimeSpan.FromSeconds(duration), new(Guid.NewGuid()), Console.Out, cancel.Token,
                        () => Console.WriteLine("Захват начался. Произнесите фразу или запустите воспроизведение."));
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
                default:
                    return Usage(2);
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(cancel.IsCancellationRequested ? "Операция отменена." : "Истекло время операции.");
            return 3;
        }
        catch (COMException error)
        {
            Console.Error.WriteLine($"WASAPI 0x{error.HResult:X8}. {error.Message} Проверьте устройство и разрешения Windows.");
            return 1;
        }
        catch (System.Net.WebSockets.WebSocketException error)
        {
            Console.Error.WriteLine($"Соединение с сессией прервано. Проверьте адрес, TLS, токен и подключение второго клиента. {error.Message}");
            return 1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or OverflowException or System.Text.Json.JsonException)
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
            throw new ArgumentException("Порядок аргументов match: запись микрофона A, затем loopback B.");
        var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, sourceRate));
        var match = SpeechMatcher.Match(reference.Samples, SpeechMatcher.Resample(receiver, receiverRate));
        PrintMatch(match);
        if (!match.Found)
            return 4;
        PrintPositions(reference.CenterSample, match.ReceiverStartSample + reference.Samples.Length / 2);
        PrintTiming("A", sourceTiming, reference.StartSample, source.Length);
        PrintTiming("B", receiverTiming, match.ReceiverStartSample, receiver.Length);
        Console.WriteLine("Односторонняя задержка A → B неизвестна. Начала файлов независимы, общей карты часов нет.");
        return 0;
    }

    private static void PrintTiming(string role, RecordingTiming? timing, int start, int count)
    {
        if (timing is null)
        {
            Console.WriteLine($"{role}: метаданные WASAPI отсутствуют.");
            return;
        }
        if (!timing.TryLocate(start, SpeechMatcher.ReferenceSamples, count, out var stamp))
        {
            Console.WriteLine($"{role}: окно без валидных непрерывных опор WASAPI.");
            return;
        }
        Console.WriteLine($"{role}: {timing.EndpointName} | QPC {stamp.Nanoseconds} нс | эпоха {stamp.Epoch.Id}");
    }

    private static int SelfTest(string? directory)
    {
        bool passed = true;
        foreach (bool distorted in new[] { false, true })
        {
            var (source, receiver) = SyntheticSpeech.Create(distorted);
            var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
            var match = SpeechMatcher.Match(Pcm16.Decode(Pcm16.Encode(reference.Samples)),
                SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate));
            double lag = (match.ReceiverStartSample - reference.StartSample) / 16d;
            bool ok = match.Found && Math.Abs(lag - SyntheticSpeech.ShiftMs) <= 5;
            Console.WriteLine($"Синтетика, искажения={(distorted ? "да" : "нет")}: истина {SyntheticSpeech.ShiftMs} мс, " +
                $"получено {(match.Found ? $"{lag:F0} мс" : "нет совпадения")}, {(ok ? "PASS" : "FAIL")}.");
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
        var duplicateMatch = SpeechMatcher.Match(
            SpeechMatcher.SelectReference(SpeechMatcher.Resample(clean, SyntheticSpeech.SourceRate)).Samples,
            SpeechMatcher.Resample(duplicate, SyntheticSpeech.ReceiverRate));
        bool rejected = duplicateMatch.Status == "Ambiguous";
        Console.WriteLine($"Синтетика, повторный фрагмент: {duplicateMatch.Status}, {(rejected ? "PASS" : "FAIL")}.");
        return passed && rejected ? 0 : 4;
    }

    internal static void PrintMatch(SpeechMatch match) =>
        Console.WriteLine($"DSP log-band ZNCC v0: {match.Status} | сходство {match.Score:F2} | отрыв {match.Margin:F2}" +
            (match.Found ? $" | наблюдаемая ширина/разброс до {match.ObservedSpreadMs:F1} мс" : ""));

    internal static void PrintPositions(int source, int receiver) =>
        Console.WriteLine($"Центры совпадения от начала записей: A {source / 16d:F1} мс, B {receiver / 16d:F1} мс.");

    internal static ProbeMode ParseMode(string role) => role switch
    {
        "mic" or "a" => ProbeMode.Capture,
        "loopback" or "b" => ProbeMode.Loopback,
        _ => throw new ArgumentException("Укажите mic/loopback для записи или a/b для Discord.")
    };

    internal static string Endpoint(ProbeMode mode, string selector)
    {
        var endpoints = WasapiProbe.List(mode);
        if (int.TryParse(selector, out int index) && index >= 1 && index <= endpoints.Count)
            return endpoints[index - 1].Id;
        if (endpoints.Any(device => device.Id == selector))
            return selector;
        throw new ArgumentException("Устройство не найдено. Проверьте список командой list.");
    }

    private static void List(ProbeMode mode)
    {
        var endpoints = WasapiProbe.List(mode);
        Console.WriteLine(mode == ProbeMode.Capture ? "Микрофоны (mic)" : "Конечные выходы (loopback)");
        for (int i = 0; i < endpoints.Count; i++)
            Console.WriteLine($"  {i + 1}. {endpoints[i].Name} | {endpoints[i].Id}");
        if (endpoints.Count == 0)
            Console.WriteLine("  Активных устройств нет.");
    }

    private static int Usage(int code)
    {
        Console.WriteLine("""
            DelayMeter list [mic|loopback]
            DelayMeter record mic|loopback <номер|ID> <новый.wav> <секунды 2..11> --consent
            DelayMeter match <микрофон-A.wav> <loopback-B.wav>
            DelayMeter self-test [каталог-синтетических-WAV]
            DelayMeter play <файл.wav> <номер|ID выхода>
            DelayMeter discord a|b <номер|ID> --consent
            """);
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
