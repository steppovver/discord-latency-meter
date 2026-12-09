using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class TimeUnitsTests
{
    private static readonly ClientClockEpoch ClientEpoch = new(new Guid("10000000-0000-0000-0000-000000000001"));
    private static readonly ServerClockEpoch ServerEpoch = new(new Guid("20000000-0000-0000-0000-000000000001"));

    [Theory]
    [InlineData(0L, 10_000_000L, 0L)]
    [InlineData(12_345_678L, 10_000_000L, 1_234_567_800L)]
    [InlineData(3_579_545L, 3_579_545L, 1_000_000_000L)]
    [InlineData(1L, 3_579_545L, 279L)]
    [InlineData(1L, 3_000_000L, 333L)]
    [InlineData(1L, 2_000_000_000L, 1L)]
    [InlineData(-1L, 2_000_000_000L, -1L)]
    [InlineData(long.MaxValue, long.MaxValue, 1_000_000_000L)]
    [InlineData(long.MaxValue, 1_000_000_000L, long.MaxValue)]
    [InlineData(long.MinValue, 1_000_000_000L, long.MinValue)]
    public void RawQpcConvertsToNanoseconds(long ticks, long frequencyHz, long expectedNanoseconds)
    {
        var timestamp = new QpcTimestamp(ClientEpoch, ticks);

        Assert.Equal(new LocalTimestamp(ClientEpoch, expectedNanoseconds),
            TimeUnits.ToLocalTimestamp(timestamp, frequencyHz));
    }

    [Theory]
    [InlineData(1L, 25_000_000L, 0UL)]
    [InlineData(1L, 20_000_000L, 1UL)]
    [InlineData(1L, 16_000_000L, 1UL)]
    [InlineData(1L, 20_000_001L, 0UL)]
    [InlineData(3L, 20_000_000L, 2UL)]
    [InlineData(long.MaxValue, 10_000_000L, (ulong)long.MaxValue)]
    public void RawQpcRoundsDirectlyToHundredNanosecondTicks(long ticks, long frequencyHz, ulong expected)
    {
        var timestamp = new QpcTimestamp(ClientEpoch, ticks);

        Assert.Equal(new Qpc100NanosecondTimestamp(ClientEpoch, expected),
            TimeUnits.ToQpc100Nanoseconds(timestamp, frequencyHz));
    }

    [Fact]
    public void WasapiUnitsConvertWithoutApplyingQpcFrequencyAgain()
    {
        var q100 = new Qpc100NanosecondTimestamp(ClientEpoch, 10_000_002);
        var raw = new QpcTimestamp(ClientEpoch, 4_000_001);

        LocalTimestamp packetTime = TimeUnits.ToLocalTimestamp(q100);
        LocalTimestamp counterTime = TimeUnits.ToLocalTimestamp(raw, 4_000_000);

        Assert.Equal(new LocalTimestamp(ClientEpoch, 1_000_000_200), packetTime);
        Assert.Equal(50L, TimeUnits.ElapsedNanoseconds(counterTime, packetTime));
        Assert.Equal(-50L, TimeUnits.ElapsedNanoseconds(packetTime, counterTime));
    }

    [Fact]
    public void WasapiNanosecondConversionDetectsTheInt64Boundary()
    {
        const ulong lastRepresentableTick = (ulong)long.MaxValue / 100;
        var valid = new Qpc100NanosecondTimestamp(ClientEpoch, lastRepresentableTick);
        var overflow = new Qpc100NanosecondTimestamp(ClientEpoch, lastRepresentableTick + 1);
        var largest = new Qpc100NanosecondTimestamp(ClientEpoch, ulong.MaxValue);

        Assert.Equal(9_223_372_036_854_775_800L, TimeUnits.ToLocalTimestamp(valid).Nanoseconds);
        Assert.Throws<OverflowException>(() => TimeUnits.ToLocalTimestamp(overflow));
        Assert.Throws<OverflowException>(() => TimeUnits.ToLocalTimestamp(largest));
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void RawQpcThrowsWhenScaledNanosecondsDoNotFit(long ticks)
    {
        var timestamp = new QpcTimestamp(ClientEpoch, ticks);

        Assert.Throws<OverflowException>(() => TimeUnits.ToLocalTimestamp(timestamp, 1));
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(-1L)]
    public void RawQpcThrowsWhenScaledHundredNanosecondTicksDoNotFit(long ticks)
    {
        var timestamp = new QpcTimestamp(ClientEpoch, ticks);

        Assert.Throws<OverflowException>(() => TimeUnits.ToQpc100Nanoseconds(timestamp, 1));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void CounterConversionsRejectNonPositiveFrequencies(long frequencyHz)
    {
        var timestamp = new QpcTimestamp(ClientEpoch, 10);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimeUnits.ToLocalTimestamp(timestamp, frequencyHz));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeUnits.ToQpc100Nanoseconds(timestamp, frequencyHz));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeUnits.ToServerTimestamp(ServerEpoch, 10, frequencyHz));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeUnits.ElapsedNanoseconds(timestamp, timestamp, frequencyHz));
    }

    [Fact]
    public void RawQpcSubtractsBeforeScalingEvenWhenAbsoluteTimesOverflow()
    {
        var start = new QpcTimestamp(ClientEpoch, long.MaxValue - 1);
        var end = new QpcTimestamp(ClientEpoch, long.MaxValue);

        Assert.Equal(333L, TimeUnits.ElapsedNanoseconds(end, start, 3_000_000));
        Assert.Equal(-333L, TimeUnits.ElapsedNanoseconds(start, end, 3_000_000));
        Assert.Equal(-1L, TimeUnits.ElapsedNanoseconds(start, end, 2_000_000_000));
    }

    [Fact]
    public void RawQpcDifferenceCanExceedInt64BeforeScaling()
    {
        var start = new QpcTimestamp(ClientEpoch, long.MinValue);
        var end = new QpcTimestamp(ClientEpoch, long.MaxValue);

        Assert.Equal(2_000_000_000L, TimeUnits.ElapsedNanoseconds(end, start, long.MaxValue));
        Assert.Throws<OverflowException>(() => TimeUnits.ElapsedNanoseconds(end, start, 1_000_000_000));
    }

    [Fact]
    public void LocalNanosecondDifferenceThrowsOnOverflowInEitherDirection()
    {
        var start = new LocalTimestamp(ClientEpoch, long.MinValue);
        var end = new LocalTimestamp(ClientEpoch, long.MaxValue);

        Assert.Throws<OverflowException>(() => TimeUnits.ElapsedNanoseconds(end, start));
        Assert.Throws<OverflowException>(() => TimeUnits.ElapsedNanoseconds(start, end));
    }

    [Fact]
    public void ServerSecondsUseTheSignedDifferenceBeforeConvertingToDouble()
    {
        var start = TimeUnits.ToServerTimestamp(ServerEpoch, long.MaxValue - 1, 1_000_000_000);
        var end = TimeUnits.ToServerTimestamp(ServerEpoch, long.MaxValue, 1_000_000_000);

        Assert.Equal(ServerEpoch, end.Epoch);
        Assert.Equal(long.MaxValue, end.Nanoseconds);
        Assert.Equal(0.000000001, TimeUnits.ElapsedSeconds(end, start));
        Assert.Equal(-0.000000001, TimeUnits.ElapsedSeconds(start, end));
        Assert.Equal(0d, TimeUnits.ElapsedSeconds(end, end));
        Assert.Throws<OverflowException>(() => TimeUnits.ToServerTimestamp(ServerEpoch, long.MaxValue, 1));
    }

    [Fact]
    public void ServerSecondDifferenceCanExceedTheInt64NanosecondRange()
    {
        var start = new ServerTimestamp(ServerEpoch, long.MinValue);
        var end = new ServerTimestamp(ServerEpoch, long.MaxValue);

        Assert.Equal(18_446_744_073.709553, TimeUnits.ElapsedSeconds(end, start));
    }

    [Fact]
    public void DifferencesRejectDifferentEpochsEvenWhenTheReadingsMatch()
    {
        var otherClientEpoch = new ClientClockEpoch(new Guid("10000000-0000-0000-0000-000000000002"));
        var otherServerEpoch = new ServerClockEpoch(new Guid("20000000-0000-0000-0000-000000000002"));

        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedNanoseconds(
            new QpcTimestamp(ClientEpoch, 10), new QpcTimestamp(otherClientEpoch, 10), 10_000_000));
        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedNanoseconds(
            new LocalTimestamp(ClientEpoch, 10), new LocalTimestamp(otherClientEpoch, 10)));
        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedSeconds(
            new ServerTimestamp(ServerEpoch, 10), new ServerTimestamp(otherServerEpoch, 10)));
    }

    [Fact]
    public void MissingEpochCannotBeConvertedOrUsedForAValidDifference()
    {
        Assert.Throws<ArgumentException>(() => TimeUnits.ToLocalTimestamp(default(QpcTimestamp), 10_000_000));
        Assert.Throws<ArgumentException>(() => TimeUnits.ToLocalTimestamp(default(Qpc100NanosecondTimestamp)));
        Assert.Throws<ArgumentException>(() => TimeUnits.ToQpc100Nanoseconds(default, 10_000_000));
        Assert.Throws<ArgumentException>(() => TimeUnits.ToServerTimestamp(default, 0, 10_000_000));
        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedNanoseconds(default, default, 10_000_000));
        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedNanoseconds(default, default));
        Assert.Throws<ArgumentException>(() => TimeUnits.ElapsedSeconds(default, default));
    }
}
