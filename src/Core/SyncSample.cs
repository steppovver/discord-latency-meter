namespace DelayMeasure.Core;

/// <summary>One exchange. T1/T4 use one client's monotonic nanoseconds, T2/T3 one server's.</summary>
public readonly record struct SyncSample(
    ulong Sequence, LocalTimestamp T1, ServerTimestamp T2, ServerTimestamp T3, LocalTimestamp T4)
{
    /// <summary>RTT at unit relative clock rate, excluding observed server processing.</summary>
    public decimal RoundTripNanoseconds => RoundTripAtRate(1m);

    /// <summary>Midpoint estimate of server minus client at unit relative clock rate.</summary>
    public decimal OffsetNanoseconds =>
        ((decimal)T2.Nanoseconds - T1.Nanoseconds + ((decimal)T3.Nanoseconds - T4.Nanoseconds)) / 2;

    internal decimal ClientMidpoint => ((decimal)T1.Nanoseconds + T4.Nanoseconds) / 2;
    internal decimal ServerMidpoint => ((decimal)T2.Nanoseconds + T3.Nanoseconds) / 2;

    internal decimal RoundTripAtRate(decimal rate) =>
        rate * ((decimal)T4.Nanoseconds - T1.Nanoseconds) - ((decimal)T3.Nanoseconds - T2.Nanoseconds);
}

/// <summary>Conditional model assumptions in nanoseconds and parts per million.</summary>
public sealed record ClockSyncAssumptions
{
    public decimal MaximumDriftPpm { get; init; } = 500;
    public long StampRoundingNanoseconds { get; init; } = 2;
    public long StampAcquisitionNanoseconds { get; init; }
    public long NonAffineNanoseconds { get; init; }

    internal decimal ConstraintSlack => (decimal)StampRoundingNanoseconds +
        StampAcquisitionNanoseconds + NonAffineNanoseconds;

    internal void Validate()
    {
        if (MaximumDriftPpm is <= 0 or >= ClockMap.PpmScale || ClockRegion.Rate(-MaximumDriftPpm) <= 0 ||
            StampRoundingNanoseconds < 1 || StampAcquisitionNanoseconds < 0 || NonAffineNanoseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(ClockSyncAssumptions));
    }
}
