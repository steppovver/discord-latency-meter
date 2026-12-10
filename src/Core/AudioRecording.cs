namespace DelayMeasure.Core;

public sealed record AudioPacket(int FileFrame, int FrameCount, ulong NativeFrame, ulong Qpc100Ns,
    AudioPacketFlags Flags, bool PrecedingLoss);

public sealed record RecordingTiming(ProbeKind Kind, string EndpointName, string EndpointId, int SampleRate,
    int SourceChannels, int SelectedChannel, ClientClockEpoch ClockEpoch, AudioStreamEpoch StreamEpoch,
    AudioPacket[] Packets)
{
    public bool TryLocate(int startSample, int lengthSamples, int sampleCount, out LocalTimestamp time)
    {
        time = default;
        if (ClockEpoch.Id == Guid.Empty || StreamEpoch.Id == Guid.Empty || SampleRate <= 0 ||
            startSample < 0 || lengthSamples <= 0)
            return false;
        decimal Convert(int index) => index * (decimal)SampleRate / SpeechMatcher.SampleRate;
        decimal first = Convert(startSample), center = Convert(checked(startSample + lengthSamples / 2));
        decimal end = Convert(checked(startSample + lengthSamples - 1));
        var timeline = new AudioTimeline(StreamEpoch, ClockEpoch);
        int expected = 0;
        bool started = false, centered = false;
        foreach (var packet in Packets)
        {
            if (packet.FileFrame != expected || packet.FrameCount <= 0 || packet.FrameCount > sampleCount - expected ||
                packet.NativeFrame > ulong.MaxValue - (uint)packet.FrameCount)
                return false;
            expected += packet.FrameCount;
            if (packet.PrecedingLoss)
                timeline.BreakContinuity();
            var (_, interval) = timeline.Observe(new(StreamEpoch, packet.NativeFrame),
                (uint)packet.FrameCount, new(ClockEpoch, packet.Qpc100Ns), packet.Flags);
            if (interval is not { } pair)
            {
                started = centered = false;
                continue;
            }

            decimal lower = packet.FileFrame - (decimal)pair.FrameStep;
            decimal upper = packet.FileFrame;
            if (first >= lower && first <= upper)
                started = true;
            if (started && center >= lower && center <= upper)
            {
                time = pair.MapFrame(StreamEpoch, pair.StartFrame + center - lower);
                centered = true;
            }
            if (started && centered && end >= lower && end <= upper)
                return true;
        }
        return false;
    }
}

public enum ProbeKind { Microphone, Loopback }

public sealed record AudioRecording(float[] Samples, RecordingTiming Timing)
{
    public CaptureFormat? Format { get; init; }
    public CaptureCounts? Counts { get; init; }
    // Opt-in diagnostic copy in native channel order. Samples is still the selected DSP channel.
    public float[]? InterleavedChannels { get; init; }

    public void ClearAudio()
    {
        Array.Clear(Samples);
        if (InterleavedChannels is { } channels)
            Array.Clear(channels);
    }
}

public sealed record CaptureFormat(int SampleRateHz, int Channels, string Encoding, int ContainerBits, int ValidBits,
    int BlockAlignBytes, int? ChannelMask, Guid? Subtype);

public sealed record CaptureCounts(int Packets, int ValidTimestamps, int SilentPackets, int DataDiscontinuities,
    int TimestampErrors, int BufferErrors, int FrameGaps, int FrameOverlaps, int NonIncreasingQpc, int EmptyReads,
    int WaitTimeouts, int NegativeReadAges, double? MinimumReadAgeMs, double? MaximumReadAgeMs);
