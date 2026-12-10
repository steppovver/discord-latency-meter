using DelayMeasure.Core;
using NAudio.Wave;

namespace DelayMeasure.WindowsAudio;

/// <summary>Copies the first two front channels before ReleaseBuffer. One channel is selected for the whole clip.</summary>
internal sealed class RecordingCollector(ClientClockEpoch clockEpoch, bool retainChannels = false) : IDisposable
{
    public ClientClockEpoch ClockEpoch => clockEpoch;
    public CaptureCounts? Counts { get; set; }

    private string endpointName = "", endpointId = "";
    private ProbeMode mode;
    private AudioStreamEpoch streamEpoch;
    private WaveFormat format = null!;
    private WaveFormatEncoding encoding;
    private float[][] channels = [];
    private double[] energy = [];
    private readonly List<AudioPacket> packets = [];
    private int count;
    private bool loss;

    public void Initialize(ProbeMode probeMode, string name, string id, AudioStreamEpoch stream,
        WaveFormat waveFormat, WaveFormatEncoding pcmEncoding, TimeSpan duration)
    {
        if (!WasapiProbe.SupportsPcm(pcmEncoding, waveFormat.BitsPerSample) ||
            waveFormat.BlockAlign != waveFormat.Channels * (waveFormat.BitsPerSample / 8) ||
            waveFormat.SampleRate is < 8000 or > 384000 ||
            duration.TotalSeconds is <= 0 or > SpeechMatcher.MaximumRecordingSeconds - 1)
            throw new InvalidOperationException("Unsupported WASAPI format or recording duration.");
        mode = probeMode;
        endpointName = name;
        endpointId = id;
        streamEpoch = stream;
        format = waveFormat;
        encoding = pcmEncoding;
        int capacity = (int)Math.Ceiling((duration.TotalSeconds + 0.5) * format.SampleRate);
        int frontChannels = Math.Min(format.Channels, 2);
        int retained = retainChannels ? format.Channels : frontChannels;
        if (retainChannels && (long)capacity * retained * sizeof(float) > 64 * 1024 * 1024)
            throw new InvalidOperationException("The selected native format exceeds the diagnostic capture limit.");
        channels = Enumerable.Range(0, retained).Select(_ => new float[capacity]).ToArray();
        energy = new double[frontChannels];
    }

    public void BreakContinuity() => loss = true;

    public unsafe void Append(IntPtr pointer, int frames, ulong position, ulong q100, AudioPacketFlags flags)
    {
        if (frames > channels[0].Length - count)
            throw new InvalidOperationException("WASAPI recording exceeded its frame limit.");
        if (!flags.HasFlag(AudioPacketFlags.Silent))
        {
            if (pointer == IntPtr.Zero)
                throw new InvalidOperationException("WASAPI returned a null PCM buffer.");
            var bytes = new ReadOnlySpan<byte>((void*)pointer, checked(frames * format.BlockAlign));
            for (int channel = 0; channel < channels.Length; channel++)
            {
                int offset = channel * (format.BitsPerSample / 8);
                bool front = channel < energy.Length;
                double channelEnergy = front ? energy[channel] : 0;
                for (int frame = 0; frame < frames; frame++)
                {
                    float sample = WasapiProbe.ReadSample(bytes[(frame * format.BlockAlign + offset)..], encoding,
                        format.BitsPerSample);
                    if (!float.IsFinite(sample))
                        throw new InvalidOperationException("WASAPI returned non-finite PCM.");
                    channels[channel][count + frame] = sample;
                    channelEnergy += sample * sample;
                }
                if (front)
                    energy[channel] = channelEnergy;
            }
        }

        packets.Add(new(count, frames, position, q100, flags, loss));
        count += frames;
        loss = false;
    }

    public AudioRecording Build()
    {
        int selected = Array.IndexOf(energy, energy.Max());
        var timing = new RecordingTiming(mode == ProbeMode.Capture ? ProbeKind.Microphone : ProbeKind.Loopback,
            endpointName, endpointId, format.SampleRate, format.Channels, selected, ClockEpoch, streamEpoch,
            packets.ToArray());
        var samples = channels[selected].AsSpan(0, count).ToArray();
        float[]? interleaved = null;
        if (retainChannels)
        {
            interleaved = new float[count * channels.Length];
            for (int channel = 0; channel < channels.Length; channel++)
                for (int frame = 0; frame < count; frame++)
                    interleaved[frame * channels.Length + channel] = channels[channel][frame];
        }
        var extensible = format as WaveFormatExtensible;
        return new(samples, timing)
        {
            Counts = Counts,
            InterleavedChannels = interleaved,
            Format = new(format.SampleRate, format.Channels, encoding.ToString(), format.BitsPerSample,
                extensible?.ValidBitsPerSample ?? format.BitsPerSample, format.BlockAlign, extensible?.ChannelMask,
                extensible?.SubFormat)
        };
    }

    public void Dispose()
    {
        foreach (var channel in channels)
            Array.Clear(channel);
    }
}
