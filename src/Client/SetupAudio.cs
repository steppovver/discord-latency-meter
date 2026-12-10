using System.Diagnostics;
using DelayMeasure.Core;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class SetupAudio
{
    public static async Task<SavedWave> Configure(SettingsStore store, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.WavePath)!);
        while (true)
        {
            string staged = Path.Combine(Path.GetDirectoryName(store.WavePath)!, $"{Guid.NewGuid():N}.wav");
            try
            {
                string choice = SetupCli.Choice("Test audio: file, mic, or tts", File.Exists(store.WavePath) ? "keep" : "file",
                    "file", "mic", "tts", "keep");
                switch (choice)
                {
                    case "keep":
                        return Validate(store.WavePath, token);
                    case "file":
                        string source = SetupCli.Prompt("Path to the speech WAV").Trim('"');
                        var info = new FileInfo(source);
                        if (info.Length > 4 * 1024 * 1024)
                            throw new ArgumentException("The selected WAV is too large for a 4-second test clip.");
                        File.Copy(source, staged);
                        break;
                    case "mic":
                        var microphone = SetupCli.Device("Physical microphone for recording the test WAV", ProbeMode.Capture);
                        Console.WriteLine("Use a physical microphone. After the start signal, speak a varied phrase for 3 to 4 seconds.");
                        if (SetupCli.Choice("Record and store this phrase locally?", "no", "yes", "no") != "yes")
                            continue;
                        var recording = WasapiProbe.Record(ProbeMode.Capture, microphone.Id, TimeSpan.FromSeconds(4),
                            new(Guid.NewGuid()), TextWriter.Null, token, () => Console.WriteLine("Speak now."));
                        try { RecordingFiles.WriteWave(staged, recording.Samples, recording.Timing.SampleRate); }
                        finally { recording.ClearAudio(); }
                        break;
                    case "tts":
                        if (await Synthesize(staged, token) is not { } synthesized)
                        {
                            Console.WriteLine("No usable installed Windows TTS voice produced a valid clip. Choose mic to record a phrase, or import a WAV.");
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
                Console.WriteLine($"Test WAV setup failed. {error.Message}");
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

    internal static async Task<SavedWave?> Synthesize(string path, CancellationToken token)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(powershell))
            return null;
        var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName System.Speech
            $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
            try {
                $index = 0
                foreach ($entry in $synth.GetInstalledVoices()) {
                    if (!$entry.Enabled) { continue }
                    $language = $entry.VoiceInfo.Culture.TwoLetterISOLanguageName
                    $phrase = switch ($language) {
                        'en' { 'A quiet river carries bright leaves past the old wooden bridge.' }
                        'ru' { $env:DLM_SETUP_RUSSIAN_PHRASE }
                    }
                    if (!$phrase) { continue }
                    try {
                        $synth.SelectVoice($entry.VoiceInfo.Name)
                        $synth.Rate = 1
                        $synth.SetOutputToWaveFile(($env:DLM_SETUP_AUDIO_TEMP + '.candidate-' + $index))
                        try { $synth.Speak($phrase) } finally { $synth.SetOutputToNull() }
                    } catch { }
                    $index++
                }
            } finally { $synth.Dispose() }
            """ })
            start.ArgumentList.Add(argument);
        start.Environment["DLM_SETUP_AUDIO_TEMP"] = path;
        using var phrase = new StreamReader(typeof(SetupAudio).Assembly
            .GetManifestResourceStream("DelayMeasure.Client.RussianTestPhrase.txt")!);
        start.Environment["DLM_SETUP_RUSSIAN_PHRASE"] = phrase.ReadToEnd().Trim();
        start.Environment.Remove("DLM_TOKEN");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows TTS.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        string pattern = Path.GetFileName(path) + ".candidate-*";
        try
        {
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            if (process.ExitCode != 0)
                return null;
            foreach (string candidate in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, pattern))
            {
                try
                {
                    var wave = Validate(candidate, token);
                    File.Move(candidate, path);
                    return wave with { Path = path };
                }
                catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException) { }
            }
            return null;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            foreach (string candidate in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, pattern))
                File.Delete(candidate);
        }
    }
}
