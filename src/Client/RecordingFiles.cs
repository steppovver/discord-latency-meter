using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DelayMeasure.Core;
using NAudio.Wave;

namespace DelayMeasure.Client;

internal static class RecordingFiles
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record Sidecar(int Version, string WaveSha256, RecordingTiming Timing);

    public static void CheckNew(string path)
    {
        if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The recording path must end in .wav.");
        if (File.Exists(path) || File.Exists(path + ".json"))
            throw new IOException("The recording or metadata file already exists. Choose a new name.");
    }

    public static void Save(string path, AudioRecording recording)
    {
        WriteWave(path, recording.Samples, recording.Timing.SampleRate);
        using var wave = File.OpenRead(path);
        string hash = Convert.ToHexString(SHA256.HashData(wave));
        using var metadata = new FileStream(path + ".json", FileMode.CreateNew);
        JsonSerializer.Serialize(metadata, new Sidecar(1, hash, recording.Timing), Json);
        Console.WriteLine($"Saved {path} and {path}.json | frames {recording.Samples.Length} | " +
            $"source channel {recording.Timing.SelectedChannel + 1}/{recording.Timing.SourceChannels}.");
    }

    public static void WriteWave(string path, float[] samples, int rate)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var wave = new WaveFileWriter(file, new WaveFormat(rate, 16, 1));
        byte[] pcm = Pcm16.Encode(samples);
        wave.Write(pcm, 0, pcm.Length);
    }

    public static (float[] Samples, int Rate, RecordingTiming? Timing) Read(string path)
    {
        using var file = File.OpenRead(path);
        RecordingTiming? timing = null;
        if (File.Exists(path + ".json"))
        {
            using var sidecar = File.OpenRead(path + ".json");
            if (sidecar.Length > 8 * 1024 * 1024)
                throw new IOException("The metadata file is too large.");
            var metadata = JsonSerializer.Deserialize<Sidecar>(sidecar, Json);
            if (metadata is not { Version: 1, Timing.Packets: not null } ||
                metadata.WaveSha256 != Convert.ToHexString(SHA256.HashData(file)))
                throw new IOException("The metadata belongs to a different WAV file or uses an unknown format.");
            timing = metadata.Timing;
            file.Position = 0;
        }
        using var wave = new WaveFileReader(file);
        int rate = wave.WaveFormat.SampleRate;
        if (wave.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16, Channels: 1 } ||
            rate is < 8000 or > 384000 || wave.Length > 24L * rate || wave.Length % 2 != 0 ||
            (timing is not null && timing.SampleRate != rate))
            throw new IOException("Expected a mono PCM16 WAV file at 8-384 kHz, up to 12 seconds long.");
        byte[] bytes = new byte[(int)wave.Length];
        wave.ReadExactly(bytes);
        return (Pcm16.Decode(bytes), rate, timing);
    }
}
