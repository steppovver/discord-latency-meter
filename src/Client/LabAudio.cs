using System.Security.Cryptography;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DelayMeasure.Client;

internal interface ILabAudio
{
    Task<AudioRecording> Capture(ProbeMode mode, string endpoint, ClientClockEpoch epoch, Action started,
        Action? beforeStart, CancellationToken token, bool retainChannels = false);
}

internal sealed class LabAudio : ILabAudio
{
    public Task<AudioRecording> Capture(ProbeMode mode, string endpoint, ClientClockEpoch epoch, Action started,
        Action? beforeStart, CancellationToken token, bool retainChannels = false) => Task.Factory.StartNew(() =>
        WasapiProbe.Record(mode, endpoint, TimeSpan.FromSeconds(mode == ProbeMode.Capture
                ? TrialTiming.SourceSeconds : TrialTiming.ReceiverSeconds), epoch, TextWriter.Null, token,
            started, beforeStart, allowNoPackets: mode == ProbeMode.Loopback, retainChannels: retainChannels),
        token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

internal sealed class LabPlayback : IDisposable
{
    public const int DefaultVolumePercent = 15;
    public const int MaximumVolumePercent = 50;

    private readonly float[] samples;
    private readonly WaveFormat format;
    public string WaveSha256 { get; }
    internal int FrameCount => samples.Length / format.Channels;

    public LabPlayback(string path, int volumePercent)
    {
        if (volumePercent is < 1 or > MaximumVolumePercent)
            throw new ArgumentException("Playback volume must be from 1 to 50 percent.");
        using var file = File.OpenRead(path);
        WaveSha256 = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        using var wav = new WaveFileReader(file);
        var sourceFormat = wav.WaveFormat;
        if (sourceFormat is WaveFormatExtensible extensible)
            sourceFormat = extensible.ToStandardWaveFormat();
        if (sourceFormat.Channels is < 1 or > 2 || sourceFormat.SampleRate is < 8000 or > 96000 ||
            sourceFormat.Encoding == WaveFormatEncoding.Pcm && sourceFormat.BitsPerSample is not (16 or 24 or 32) ||
            sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat && sourceFormat.BitsPerSample != 32 ||
            sourceFormat.Encoding is not (WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat) ||
            sourceFormat.BlockAlign != sourceFormat.Channels * (sourceFormat.BitsPerSample / 8) ||
            sourceFormat.AverageBytesPerSecond != sourceFormat.SampleRate * sourceFormat.BlockAlign ||
            wav.Length % sourceFormat.BlockAlign != 0 ||
            wav.Length < 1.5 * sourceFormat.AverageBytesPerSecond || wav.Length > 4L * sourceFormat.AverageBytesPerSecond)
            throw new ArgumentException("Use a 1.5 to 4 second mono or stereo PCM or float WAV at 8-96 kHz.");

        using var raw = new RawSourceWaveStream(wav, sourceFormat);
        var input = raw.ToSampleProvider();
        format = input.WaveFormat;
        samples = new float[checked((int)(wav.Length / sourceFormat.BlockAlign) * format.Channels)];
        try
        {
            int read = 0;
            while (read < samples.Length)
            {
                int count = input.Read(samples.AsSpan(read));
                if (count == 0)
                    break;
                read += count;
            }
            if (read != samples.Length || samples.Any(s => !float.IsFinite(s)))
                throw new InvalidDataException("The playback WAV has incomplete or invalid samples.");
            float peak = samples.Max(s => Math.Abs(s));
            if (peak == 0)
                throw new InvalidDataException("The playback WAV is silent.");
            float gain = (volumePercent / 100f) / Math.Max(1f, peak);
            int fadeFrames = format.SampleRate * 30 / 1000;
            int frames = samples.Length / format.Channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float fade = Math.Min(1f, Math.Min(frame, frames - 1 - frame) / (float)fadeFrames);
                for (int channel = 0; channel < format.Channels; channel++)
                    samples[frame * format.Channels + channel] *= gain * fade;
            }
        }
        catch
        {
            Array.Clear(samples);
            throw;
        }
    }

    public Task Play(string endpoint, CancellationToken token) => Task.Factory.StartNew(() =>
        PlayOnAudioThread(endpoint, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void PlayOnAudioThread(string endpoint, CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(250))
            token.ThrowIfCancellationRequested();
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
        output.Init(new SampleToWaveProvider(OpenClip()));
        token.ThrowIfCancellationRequested();
        output.Play();
        try { completed.Task.WaitAsync(token).GetAwaiter().GetResult(); }
        finally { output.Stop(); }
    }

    public void Dispose() => Array.Clear(samples);

    internal ISampleProvider OpenClip() => new Clip(samples, format);

    private sealed class Clip(float[] samples, WaveFormat format) : ISampleProvider
    {
        private int position;
        public WaveFormat WaveFormat => format;

        public int Read(Span<float> buffer)
        {
            int length = Math.Min(buffer.Length, samples.Length - position);
            samples.AsSpan(position, length).CopyTo(buffer);
            position += length;
            return length;
        }
    }
}
