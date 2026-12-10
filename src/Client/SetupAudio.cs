using System.Globalization;
using System.Runtime.InteropServices;
using DelayMeasure.Core;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class SetupAudio
{
    public static async Task<SavedWave> Configure(SettingsStore store, CancellationToken token, bool russian = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.WavePath)!);
        while (true)
        {
            string staged = Path.Combine(Path.GetDirectoryName(store.WavePath)!, $"{Guid.NewGuid():N}.wav");
            try
            {
                string choice = russian
                    ? SetupCli.Choice("Источник фразы: 1 — Windows TTS, 2 — запись голоса, 3 — файл WAV", "1", "1", "2", "3") switch
                    {
                        "1" => "tts",
                        "2" => "mic",
                        _ => "file"
                    }
                    : SetupCli.Choice("Test audio: file, mic, or tts", File.Exists(store.WavePath) ? "keep" : "file",
                    "file", "mic", "tts", "keep");
                switch (choice)
                {
                    case "keep":
                        return Validate(store.WavePath, token);
                    case "file":
                        string source = SetupCli.Prompt(russian ? "Путь к файлу WAV" : "Path to the speech WAV").Trim('"');
                        var info = new FileInfo(source);
                        if (info.Length > 4 * 1024 * 1024)
                            throw new ArgumentException("The selected WAV is too large for a 4-second test clip.");
                        File.Copy(source, staged);
                        break;
                    case "mic":
                        var microphone = russian ? Menu.Device("Физический микрофон для записи фразы", ProbeMode.Capture) :
                            SetupCli.Device("Physical microphone for recording the test WAV", ProbeMode.Capture);
                        Console.WriteLine(russian ? "После сигнала произнесите разнообразную фразу за 3–4 секунды." :
                            "Use a physical microphone. After the start signal, speak a varied phrase for 3 to 4 seconds.");
                        if (russian ? SetupCli.Choice("Записать и сохранить фразу на этом ПК? 1 — да, 0 — нет", "0", "0", "1") != "1" :
                            SetupCli.Choice("Record and store this phrase locally?", "no", "yes", "no") != "yes")
                            continue;
                        var recording = WasapiProbe.Record(ProbeMode.Capture, microphone.Id, TimeSpan.FromSeconds(4),
                            new(Guid.NewGuid()), TextWriter.Null, token, () => Console.WriteLine(russian ? "Говорите." : "Speak now."));
                        try { RecordingFiles.WriteWave(staged, recording.Samples, recording.Timing.SampleRate); }
                        finally { recording.ClearAudio(); }
                        break;
                    case "tts":
                        if (await Synthesize(staged, token) is not { } synthesized)
                        {
                            Console.WriteLine(russian ? "Windows TTS не смог создать подходящую фразу. Запишите голос или выберите WAV." :
                                "No usable installed Windows TTS voice produced a valid clip. Choose mic to record a phrase, or import a WAV.");
                            continue;
                        }
                        File.Move(staged, store.WavePath, overwrite: true);
                        return synthesized with { Path = store.WavePath };
                }
                var wave = Validate(staged, token);
                File.Move(staged, store.WavePath, overwrite: true);
                return wave with { Path = store.WavePath };
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
                System.Runtime.InteropServices.COMException)
            {
                Console.WriteLine(russian ? "Не удалось подготовить WAV. Выберите разборчивую фразу длиной 1,5–4 секунды." : $"Test WAV setup failed. {error.Message}");
            }
            finally { File.Delete(staged); }
        }
    }

    public static SavedWave Validate(string path, CancellationToken token)
    {
        using var playback = new LabPlayback(path, LabPlayback.MaximumVolumePercent);
        var source = playback.OpenClip();
        int channels = source.WaveFormat.Channels;
        int rate = source.WaveFormat.SampleRate;
        var frames = new float[playback.FrameCount];
        var buffer = new float[1024 * channels];
        float codeToSampleScale = LabPlayback.MaximumVolumePercent / 100f;
        int position = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i += channels)
            {
                float sum = 0;
                for (int channel = 0; channel < channels; channel++)
                    sum += buffer[i + channel];
                frames[position++] = sum / (channels * codeToSampleScale);
            }
        }
        var normalized = SpeechMatcher.Resample(frames, rate);
        try
        {
            if (SpeechMatcher.SelectSpeech(normalized, token: token).Reference is not { } reference)
                throw new InvalidDataException("Use a varied speech phrase with enough clear speech and little background noise.");
            int padding = SpeechMatcher.SampleRate / 4;
            var padded = new float[normalized.Length + 2 * padding];
            normalized.CopyTo(padded, padding);
            try
            {
                var match = SpeechMatcher.Match(reference.Samples, padded, token);
                if (!match.Found)
                    throw new InvalidDataException($"The test phrase is unsuitable ({match.Status}). Use a clear phrase without repetitions.");
            }
            finally
            {
                Array.Clear(padded);
                Array.Clear(reference.Samples);
            }
            return new(path, playback.WaveSha256);
        }
        finally
        {
            Array.Clear(normalized);
            Array.Clear(frames);
            Array.Clear(buffer);
        }
    }

    internal static Task<SavedWave?> Synthesize(string path, CancellationToken token) =>
        Task.Run(() => WindowsSpeech(path, token), token);

    private static SavedWave? WindowsSpeech(string path, CancellationToken token)
    {
        const int createForWrite = 3; // SAPI SpeechStreamFileMode.SSFMCreateForWrite
        const int asyncSpeak = 1; // SAPI SpeechVoiceSpeakFlags.SVSFlagsAsync
        const int purge = 2; // SAPI SpeechVoiceSpeakFlags.SVSFPurgeBeforeSpeak
        using var phrase = new StreamReader(typeof(SetupAudio).Assembly
            .GetManifestResourceStream("DelayMeasure.Client.RussianTestPhrase.txt")!);
        string russian = phrase.ReadToEnd().Trim();
        var voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
        var streamType = Type.GetTypeFromProgID("SAPI.SpFileStream");
        if (voiceType is null || streamType is null)
            return null;

        dynamic? voice = null;
        dynamic? voices = null;
        try
        {
            voice = Activator.CreateInstance(voiceType)!;
            voice.Rate = 1;
            voices = voice.GetVoices("", "");
            int count = voices.Count;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                dynamic? selected = null;
                dynamic? stream = null;
                try
                {
                    selected = voices.Item(i);
                    string langs = selected.GetAttribute("Language");
                    int lcid = int.Parse(langs.Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    string? text = CultureInfo.GetCultureInfo(lcid).TwoLetterISOLanguageName switch
                    {
                        "en" => "A quiet river carries bright leaves past the old wooden bridge.",
                        "ru" => russian,
                        _ => null
                    };
                    if (text is null)
                        continue;

                    voice.Voice = selected;
                    stream = Activator.CreateInstance(streamType)!;
                    stream.Open(path, createForWrite, false);
                    try
                    {
                        voice.AudioOutputStream = stream;
                        voice.Speak(text, asyncSpeak);
                        var deadline = System.Diagnostics.Stopwatch.StartNew();
                        while (!voice.WaitUntilDone(100))
                        {
                            if (token.IsCancellationRequested || deadline.Elapsed > TimeSpan.FromSeconds(10))
                            {
                                voice.Speak("", purge);
                                token.ThrowIfCancellationRequested();
                                throw new TimeoutException();
                            }
                        }
                    }
                    finally { stream.Close(); }
                    return Validate(path, token);
                }
                catch (Exception error) when (error is COMException or TimeoutException or FormatException or IOException or
                    InvalidDataException or ArgumentException)
                {
                    File.Delete(path);
                }
                finally
                {
                    if (stream is not null)
                        Marshal.ReleaseComObject((object)stream);
                    if (selected is not null)
                        Marshal.ReleaseComObject((object)selected);
                }
            }
        }
        catch (COMException) { }
        finally
        {
            if (voices is not null)
                Marshal.ReleaseComObject((object)voices);
            if (voice is not null)
                Marshal.ReleaseComObject((object)voice);
        }
        return null;
    }
}
