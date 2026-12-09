namespace DelayMeasure.Core;

public static class TimeUnits
{
    private const long NanosecondsPerSecond = 1_000_000_000;
    private const long Qpc100TicksPerSecond = 10_000_000;
    private const long NanosecondsPerQpc100Tick = 100;

    /// <summary>Converts a raw QPC reading to local nanoseconds, rounded to the nearest nanosecond.</summary>
    public static LocalTimestamp ToLocalTimestamp(QpcTimestamp timestamp, long frequencyHz)
    {
        RequireEpoch(timestamp.Epoch.Id, nameof(timestamp));
        long nanoseconds = checked((long)ScaleCounter(timestamp.CounterTicks, frequencyHz, NanosecondsPerSecond));
        return new LocalTimestamp(timestamp.Epoch, nanoseconds);
    }

    /// <summary>Converts an already scaled WASAPI QPC reading to local nanoseconds exactly.</summary>
    public static LocalTimestamp ToLocalTimestamp(Qpc100NanosecondTimestamp timestamp)
    {
        RequireEpoch(timestamp.Epoch.Id, nameof(timestamp));
        long nanoseconds = checked((long)((Int128)timestamp.Ticks100Nanoseconds * NanosecondsPerQpc100Tick));
        return new LocalTimestamp(timestamp.Epoch, nanoseconds);
    }

    /// <summary>Expresses a raw QPC reading in the same 100 ns units as WASAPI, rounding to the nearest tick.</summary>
    public static Qpc100NanosecondTimestamp ToQpc100Nanoseconds(QpcTimestamp timestamp, long frequencyHz)
    {
        RequireEpoch(timestamp.Epoch.Id, nameof(timestamp));
        ulong ticks = checked((ulong)ScaleCounter(timestamp.CounterTicks, frequencyHz, Qpc100TicksPerSecond));
        return new Qpc100NanosecondTimestamp(timestamp.Epoch, ticks);
    }

    /// <summary>Converts a server Stopwatch.GetTimestamp reading, using Stopwatch.Frequency, to signed nanoseconds.</summary>
    public static ServerTimestamp ToServerTimestamp(ServerClockEpoch epoch, long counterTicks, long frequencyHz)
    {
        RequireEpoch(epoch.Id, nameof(epoch));
        long nanoseconds = checked((long)ScaleCounter(counterTicks, frequencyHz, NanosecondsPerSecond));
        return new ServerTimestamp(epoch, nanoseconds);
    }

    /// <summary>Returns end minus start in nanoseconds within one client epoch.</summary>
    public static long ElapsedNanoseconds(LocalTimestamp end, LocalTimestamp start)
    {
        RequireSameEpoch(end.Epoch.Id, start.Epoch.Id);
        return checked(end.Nanoseconds - start.Nanoseconds);
    }

    /// <summary>Subtracts raw counter readings before scaling, preserving small signed deltas at large readings.</summary>
    public static long ElapsedNanoseconds(QpcTimestamp end, QpcTimestamp start, long frequencyHz)
    {
        RequireSameEpoch(end.Epoch.Id, start.Epoch.Id);
        Int128 counterDelta = (Int128)end.CounterTicks - start.CounterTicks;
        return checked((long)ScaleCounter(counterDelta, frequencyHz, NanosecondsPerSecond));
    }

    /// <summary>Returns end minus start in seconds within one server epoch.</summary>
    public static double ElapsedSeconds(ServerTimestamp end, ServerTimestamp start)
    {
        RequireSameEpoch(end.Epoch.Id, start.Epoch.Id);
        Int128 nanoseconds = (Int128)end.Nanoseconds - start.Nanoseconds;
        return (double)nanoseconds / NanosecondsPerSecond;
    }

    private static Int128 ScaleCounter(Int128 ticks, long frequencyHz, long unitsPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequencyHz);

        // All callers pass at most the difference of two Int64 readings.
        // Round ties away from zero without a floating-point intermediate.
        Int128 numerator = ticks * unitsPerSecond;
        Int128 halfFrequency = frequencyHz / 2;
        Int128 rounding = numerator < 0 ? -halfFrequency : halfFrequency;
        return (numerator + rounding) / frequencyHz;
    }

    private static void RequireEpoch(Guid epochId, string parameterName)
    {
        if (epochId == Guid.Empty)
            throw new ArgumentException("A timestamp requires a clock epoch.", parameterName);
    }

    private static void RequireSameEpoch(Guid endEpochId, Guid startEpochId)
    {
        if (endEpochId == Guid.Empty || endEpochId != startEpochId)
            throw new ArgumentException("Timestamps must belong to the same non-empty clock epoch.");
    }
}
