using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using NAudio.Wave;

namespace DelayMeasure.Client;

internal sealed record DiagnosticAudioMetadata(int Version, Guid RunId, Guid TrialId, string Role, int FrameCount,
    ulong? FirstValidQpc100Ns, string WaveSha256, CaptureCounts? Wasapi, RecordingTiming Timing,
    string? SourceSelection, ReferenceWindow? Reference, string? ReferencePcm16Sha256 = null,
    string? PlaybackWaveSha256 = null, int? PlaybackVolumePercent = null);

internal sealed record DiagnosticInput(float[] Samples, int Rate, int Channels, DiagnosticAudioMetadata? Metadata, string Sha256);

internal static class DiagnosticAudio
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Save(string root, Guid runId, Guid trialId, string role, AudioRecording recording,
        string? sourceSelection = null, ReferenceWindow? reference = null, byte[]? referencePcm = null,
        string? playbackWaveSha256 = null, int? playbackVolumePercent = null)
    {
        var frames = recording.InterleavedChannels ??
            throw new InvalidOperationException("The capture has no native-channel diagnostic copy.");
        int channels = recording.Timing.SourceChannels;
        if (frames.Length != (long)recording.Samples.Length * channels)
            throw new InvalidDataException("The diagnostic WAV frame and channel counts disagree.");
        string directory = Path.GetFullPath(Path.Combine(root, runId.ToString("N")));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{trialId:N}-{role}.wav");
        RecordingFiles.CheckNew(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool wavePublished = false, committed = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew))
            using (var wave = new WaveFileWriter(stream,
                WaveFormat.CreateIeeeFloatWaveFormat(recording.Timing.SampleRate, channels)))
            {
                var bytes = MemoryMarshal.AsBytes(frames.AsSpan());
                byte[] block = new byte[64 * 1024];
                try
                {
                    while (!bytes.IsEmpty)
                    {
                        int count = Math.Min(block.Length, bytes.Length);
                        bytes[..count].CopyTo(block);
                        wave.Write(block, 0, count);
                        bytes = bytes[count..];
                    }
                }
                finally { Array.Clear(block); }
            }
            string hash;
            using (var wave = File.OpenRead(temp))
                hash = Convert.ToHexString(SHA256.HashData(wave));
            ulong? first = recording.Timing.Packets.FirstOrDefault(p =>
                p.Qpc100Ns != 0 && !p.Flags.HasFlag(AudioPacketFlags.TimestampError))?.Qpc100Ns;
            using (var metadata = new FileStream(temp + ".json", FileMode.CreateNew))
                JsonSerializer.Serialize(metadata, new DiagnosticAudioMetadata(2, runId, trialId, role,
                    recording.Samples.Length, first, hash, recording.Counts, recording.Timing, sourceSelection, reference,
                    referencePcm is null ? null : Convert.ToHexString(SHA256.HashData(referencePcm)),
                    playbackWaveSha256, playbackVolumePercent), Json);
            File.Move(temp, path);
            wavePublished = true;
            File.Move(temp + ".json", path + ".json");
            committed = true;
            return path;
        }
        finally
        {
            File.Delete(temp);
            File.Delete(temp + ".json");
            if (wavePublished && !committed)
                File.Delete(path);
        }
    }

    public static DiagnosticInput Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 72L * 1024 * 1024)
            throw new InvalidDataException("The diagnostic WAV file exceeds the size limit.");
        string hash = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        using var wave = new WaveFileReader(file);
        var format = wave.WaveFormat is WaveFormatExtensible extended ? extended.ToStandardWaveFormat() : wave.WaveFormat;
        if (format.SampleRate is < 8000 or > 384000 || format.Channels is < 1 or > 32 ||
            format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is not (16 or 24 or 32) ||
            format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample != 32 ||
            format.Encoding is not (WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat) ||
            format.BlockAlign != format.Channels * (format.BitsPerSample / 8) ||
            wave.Length % format.BlockAlign != 0 || wave.Length > 64L * 1024 * 1024 ||
            wave.Length / format.BlockAlign > (long)format.SampleRate * SpeechMatcher.MaximumRecordingSeconds)
            throw new InvalidDataException("Expected PCM16/24/32 or float32 WAV, up to 16 seconds and 64 MiB of audio.");
        int count = (int)(wave.Length / format.BlockAlign);
        DiagnosticAudioMetadata? metadata = null;
        if (File.Exists(path + ".json"))
        {
            using var sidecar = File.OpenRead(path + ".json");
            if (sidecar.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("The WAV metadata is too large.");
            // Version 1 belongs to the standalone record command and has no trial provenance.
            using var document = JsonDocument.Parse(sidecar);
            if (document.RootElement.TryGetProperty("version", out var version) && version.GetInt32() == 2)
            {
                metadata = document.RootElement.Deserialize<DiagnosticAudioMetadata>(Json);
                if (metadata is not { Timing.Packets: not null } || metadata.WaveSha256 != hash ||
                    metadata.FrameCount != count || metadata.Timing.SampleRate != format.SampleRate ||
                    metadata.Timing.SourceChannels != format.Channels ||
                    (uint)metadata.Timing.SelectedChannel >= format.Channels)
                    throw new InvalidDataException("Diagnostic metadata and WAV disagree.");
            }
            else if (!document.RootElement.TryGetProperty("Version", out version) || version.GetInt32() != 1)
                throw new InvalidDataException("Unknown WAV metadata format.");
            else if (!document.RootElement.TryGetProperty("WaveSha256", out var legacy) || legacy.GetString() != hash)
                throw new InvalidDataException("The metadata belongs to a different WAV file.");
        }
        int channel = metadata?.Timing.SelectedChannel ?? 0;
        using var raw = new RawSourceWaveStream(wave, format);
        var reader = raw.ToSampleProvider();
        var samples = new float[count];
        var block = new float[1024 * format.Channels];
        try
        {
            int position = 0;
            while (position < count)
            {
                int read = reader.Read(block.AsSpan(0, Math.Min(block.Length, (count - position) * format.Channels)));
                if (read == 0 || read % format.Channels != 0)
                    throw new InvalidDataException("The WAV has incomplete frames.");
                for (int i = channel; i < read; i += format.Channels)
                {
                    float sample = block[i];
                    if (!float.IsFinite(sample))
                        throw new InvalidDataException("The WAV contains non-finite samples.");
                    samples[position++] = sample;
                }
            }
            return new(samples, format.SampleRate, format.Channels, metadata, hash);
        }
        finally { Array.Clear(block); }
    }
}
