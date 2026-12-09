using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class AudioTimelineTests
{
    private static readonly AudioStreamEpoch Stream = new(Guid.NewGuid());
    private static readonly ClientClockEpoch Clock = new(Guid.NewGuid());
    private const ulong OriginQ100 = 80_000_000_000_000_000;

    [Theory]
    [InlineData(441, 44100)]
    [InlineData(480, 48000)]
    public void MapsFractionalNativeFrameWithLargeOriginsAndStereoFrameCounts(int frames, int rate)
    {
        var timeline = new AudioTimeline(Stream, Clock);
        const ulong firstFrame = 9_000_000_000_000_000_000;
        // A stereo packet still spans 'frames' positions regardless of its 2 * frames samples.
        Assert.Null(Observe(timeline, firstFrame, OriginQ100, (uint)frames).Interval);
        var interval = Assert.IsType<AudioFrameInterval>(
            Observe(timeline, firstFrame + (uint)frames, OriginQ100 + 100_000, (uint)frames).Interval);

        decimal middle = firstFrame + frames / 2m;
        Assert.Equal(8_000_000_000_005_000_000L, interval.MapFrame(Stream, middle).Nanoseconds);
        Assert.Equal(8_000_000_000_000_000_000L, interval.MapFrame(Stream, firstFrame).Nanoseconds);
        Assert.Equal(8_000_000_000_010_000_000L, interval.MapFrame(Stream, firstFrame + (uint)frames).Nanoseconds);
        Assert.Equal(rate, interval.EstimatedSampleRateHz);
        Assert.Equal(0d, interval.NominalResidualNanoseconds(rate));
        Assert.Throws<ArgumentOutOfRangeException>(() => interval.MapFrame(Stream, firstFrame - 0.1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => interval.MapFrame(Stream, firstFrame + (uint)frames + 0.1m));
        Assert.Throws<ArgumentException>(() => interval.MapFrame(new AudioStreamEpoch(Guid.NewGuid()), middle));
    }

    [Fact]
    public async Task DelayedPacketProcessingLeavesFrameTimeUnchanged()
    {
        var immediate = new AudioTimeline(Stream, Clock);
        var delayed = new AudioTimeline(Stream, Clock);
        Observe(immediate, 0, OriginQ100);
        Observe(delayed, 0, OriginQ100);
        var before = Assert.IsType<AudioFrameInterval>(Observe(immediate, 480, OriginQ100 + 100_001).Interval);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var after = Assert.IsType<AudioFrameInterval>(Observe(delayed, 480, OriginQ100 + 100_001).Interval);

        Assert.Equal(before.MapFrame(Stream, 221.25m), after.MapFrame(Stream, 221.25m));
        Assert.InRange(after.NominalResidualNanoseconds(48_000), 99.999, 100.001);
    }

    [Theory]
    [InlineData(960, 200_000, AudioPacketFlags.None, AudioContinuity.FrameGap)]
    [InlineData(200, 200_000, AudioPacketFlags.None, AudioContinuity.FrameOverlap)]
    [InlineData(480, 200_000, AudioPacketFlags.DataDiscontinuity, AudioContinuity.Discontinuity)]
    [InlineData(480, 0, AudioPacketFlags.None, AudioContinuity.NonIncreasingTime)]
    public void RefusesToInterpolateAcrossBrokenContinuity(int position, int q100Offset, AudioPacketFlags flags, AudioContinuity reason)
    {
        var timeline = new AudioTimeline(Stream, Clock);
        Observe(timeline, 0, OriginQ100);

        Assert.Equal((reason, null), Observe(timeline, (ulong)position, OriginQ100 + (ulong)q100Offset, flags: flags));
        Assert.NotNull(Observe(timeline, (ulong)position + 480, OriginQ100 + (ulong)q100Offset + 100_000).Interval);
    }

    [Fact]
    public void EmptyDoesNotCreateAnchorAndSilentWithValidTimeKeepsContinuity()
    {
        var timeline = new AudioTimeline(Stream, Clock);
        Assert.Equal((AudioContinuity.FirstAnchor, null), Observe(timeline, 0, OriginQ100));
        Assert.Equal((AudioContinuity.Empty, null), Observe(timeline, 0, 0, 0));
        var silent = Observe(timeline, 480, OriginQ100 + 100_000, flags: AudioPacketFlags.Silent);
        Assert.Equal(AudioContinuity.Continuous, silent.Continuity);
        Assert.NotNull(silent.Interval);
    }

    [Fact]
    public void TimestampErrorIgnoresUnusableTimestampAndRequiresFreshAnchors()
    {
        var timeline = new AudioTimeline(Stream, Clock);
        Observe(timeline, 0, OriginQ100);
        Assert.Equal((AudioContinuity.TimestampError, null),
            Observe(timeline, 480, ulong.MaxValue, flags: AudioPacketFlags.TimestampError | AudioPacketFlags.Silent));
        Assert.Equal((AudioContinuity.FirstAnchor, null), Observe(timeline, 960, OriginQ100 + 200_000));
        Assert.NotNull(Observe(timeline, 1440, OriginQ100 + 300_000).Interval);
    }

    [Fact]
    public void PacketLossWithoutMetadataAndReopenedStreamDoNotReuseOldAnchors()
    {
        var timeline = new AudioTimeline(Stream, Clock);
        Observe(timeline, 0, OriginQ100);
        timeline.BreakContinuity();
        Assert.Equal((AudioContinuity.FirstAnchor, null), Observe(timeline, 960, OriginQ100 + 200_000));

        var newStream = new AudioStreamEpoch(Guid.NewGuid());
        var reopened = new AudioTimeline(newStream, Clock);
        Assert.Throws<ArgumentException>(() => Observe(reopened, 1440, OriginQ100 + 300_000));
        Assert.Throws<ArgumentException>(() => reopened.Observe(new AudioFramePosition(newStream, 0), 480,
            new Qpc100NanosecondTimestamp(new ClientClockEpoch(Guid.NewGuid()), OriginQ100), AudioPacketFlags.None));
        Assert.Equal((AudioContinuity.FirstAnchor, null),
            reopened.Observe(new AudioFramePosition(newStream, 0), 480,
                new Qpc100NanosecondTimestamp(Clock, OriginQ100 + 400_000), AudioPacketFlags.None));
    }

    private static (AudioContinuity Continuity, AudioFrameInterval? Interval) Observe(AudioTimeline timeline,
        ulong frame, ulong q100, uint count = 480, AudioPacketFlags flags = AudioPacketFlags.None) =>
        timeline.Observe(new AudioFramePosition(Stream, frame), count, new Qpc100NanosecondTimestamp(Clock, q100), flags);
}
