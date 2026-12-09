namespace DelayMeasure.Core;

[Flags]
public enum AudioPacketFlags
{
    None = 0,
    DataDiscontinuity = 1,
    Silent = 2,
    TimestampError = 4,
}

public enum AudioContinuity
{
    Empty,
    FirstAnchor,
    Continuous,
    Discontinuity,
    FrameGap,
    FrameOverlap,
    TimestampError,
    NonIncreasingTime,
}

/// <summary>Two bracketing first-frame timestamps in one continuous segment of one audio stream.</summary>
public readonly record struct AudioFrameInterval(
    AudioStreamEpoch StreamEpoch,
    LocalTimestamp Start,
    LocalTimestamp End,
    ulong StartFrame,
    ulong EndFrame)
{
    public ulong FrameStep => EndFrame - StartFrame;
    public long Nanoseconds => TimeUnits.ElapsedNanoseconds(End, Start);

    /// <summary>Interpolates a native frame (all channels) into local QPC nanoseconds. No extrapolation.</summary>
    public LocalTimestamp MapFrame(AudioStreamEpoch streamEpoch, decimal frame)
    {
        if (streamEpoch != StreamEpoch || streamEpoch.Id == Guid.Empty)
            throw new ArgumentException("Frame and anchors must belong to the same audio stream.", nameof(streamEpoch));
        if (frame < StartFrame || frame > EndFrame || EndFrame <= StartFrame)
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame must be bracketed by the anchors.");

        decimal fraction = (frame - StartFrame) / FrameStep;
        decimal time = Start.Nanoseconds + fraction * Nanoseconds;
        return new LocalTimestamp(Start.Epoch, (long)Math.Round(time, MidpointRounding.AwayFromZero));
    }

    public double EstimatedSampleRateHz => FrameStep * 1_000_000_000d / Nanoseconds;

    /// <summary>Observed interval minus nominal frame duration, in nanoseconds.</summary>
    public double NominalResidualNanoseconds(int nominalSampleRateHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalSampleRateHz);
        return Nanoseconds - FrameStep * 1_000_000_000d / nominalSampleRateHz;
    }
}

/// <summary>Builds intervals between adjacent WASAPI packet anchors. Delivery time is outside this contract.</summary>
public sealed class AudioTimeline
{
    private readonly AudioStreamEpoch streamEpoch;
    private readonly ClientClockEpoch clockEpoch;
    private Anchor? previous;

    public AudioTimeline(AudioStreamEpoch streamEpoch, ClientClockEpoch clockEpoch)
    {
        if (streamEpoch.Id == Guid.Empty || clockEpoch.Id == Guid.Empty)
            throw new ArgumentException("Audio and clock epochs must be non-empty.");
        this.streamEpoch = streamEpoch;
        this.clockEpoch = clockEpoch;
    }

    /// <summary>Forgets the anchor after a known loss with no usable packet metadata.</summary>
    public void BreakContinuity() => previous = null;

    public (AudioContinuity Continuity, AudioFrameInterval? Interval) Observe(
        AudioFramePosition firstFrame, uint frameCount, Qpc100NanosecondTimestamp packetTime, AudioPacketFlags flags)
    {
        if (firstFrame.StreamEpoch != streamEpoch || packetTime.Epoch != clockEpoch)
            throw new ArgumentException("Packet belongs to a different stream or clock epoch.");
        if (frameCount == 0)
            return (AudioContinuity.Empty, null);
        if (flags.HasFlag(AudioPacketFlags.TimestampError))
        {
            BreakContinuity();
            return (AudioContinuity.TimestampError, null);
        }

        var current = new Anchor(firstFrame.Frames, frameCount, TimeUnits.ToLocalTimestamp(packetTime));
        Anchor? prior = previous;
        previous = current;
        if (flags.HasFlag(AudioPacketFlags.DataDiscontinuity))
            return (AudioContinuity.Discontinuity, null);
        if (prior is not Anchor start)
            return (AudioContinuity.FirstAnchor, null);
        if (current.Frame < start.Frame || current.Frame - start.Frame < start.Count)
            return (AudioContinuity.FrameOverlap, null);
        if (current.Frame - start.Frame > start.Count)
            return (AudioContinuity.FrameGap, null);
        if (current.Time.Nanoseconds <= start.Time.Nanoseconds)
            return (AudioContinuity.NonIncreasingTime, null);

        return (AudioContinuity.Continuous,
            new AudioFrameInterval(streamEpoch, start.Time, current.Time, start.Frame, current.Frame));
    }

    private readonly record struct Anchor(ulong Frame, uint Count, LocalTimestamp Time);
}
