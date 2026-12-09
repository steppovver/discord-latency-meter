using System.Numerics;

namespace DelayMeasure.Core;

/// <summary>One exchange. T1/T4 use one client's monotonic nanoseconds, T2/T3 one server's.</summary>
public readonly record struct SyncSample(
    ulong Sequence, LocalTimestamp T1, ServerTimestamp T2, ServerTimestamp T3, LocalTimestamp T4)
{
    /// <summary>RTT at unit relative clock rate, excluding observed server processing.</summary>
    /// <exception cref="InvalidOperationException">The stamps lack a common epoch on either side.</exception>
    public decimal RoundTripNanoseconds
    {
        get
        {
            RequirePairedEpochs();
            return ((decimal)T4.Nanoseconds - T1.Nanoseconds) - ((decimal)T3.Nanoseconds - T2.Nanoseconds);
        }
    }

    /// <summary>Midpoint estimate of server minus client at unit relative clock rate.</summary>
    /// <exception cref="InvalidOperationException">The stamps lack a common epoch on either side.</exception>
    public decimal OffsetNanoseconds
    {
        get
        {
            RequirePairedEpochs();
            return ServerMidpoint - ClientMidpoint;
        }
    }

    internal decimal ClientMidpoint => ((decimal)T1.Nanoseconds + T4.Nanoseconds) / 2;
    internal decimal ServerMidpoint => ((decimal)T2.Nanoseconds + T3.Nanoseconds) / 2;

    private void RequirePairedEpochs()
    {
        if (T1.Epoch.Id == Guid.Empty || T1.Epoch != T4.Epoch ||
            T2.Epoch.Id == Guid.Empty || T2.Epoch != T3.Epoch)
            throw new InvalidOperationException("Each pair of sync timestamps requires one non-empty clock epoch.");
    }
}

/// <summary>Conditional model assumptions in nanoseconds and parts per million.</summary>
public sealed record ClockSyncAssumptions
{
    public decimal MaximumDriftPpm { get; init; } = 500;
    public long StampRoundingNanoseconds { get; init; } = 2;
    public long StampAcquisitionNanoseconds { get; init; }
    public long NonAffineNanoseconds { get; init; }

    internal BigInteger ConstraintSlack => (BigInteger)StampRoundingNanoseconds +
        StampAcquisitionNanoseconds + NonAffineNanoseconds;

    internal void Validate()
    {
        if (MaximumDriftPpm is <= 0 or >= ClockMap.PpmScale ||
            StampRoundingNanoseconds < 1 || StampAcquisitionNanoseconds < 0 || NonAffineNanoseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(ClockSyncAssumptions));
    }
}
