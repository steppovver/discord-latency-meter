namespace DelayMeasure.Core;

public enum ClockProjectionStatus
{
    Success,
    EpochMismatch,
    Unbracketed,
    ClockUncertain,
    Overflow,
}

/// <summary>A point and conditional bounds in one server epoch. All stamps are nanoseconds.</summary>
public readonly record struct ServerTimeProjection(ServerTimestamp Estimate, ServerTimestamp Lower, ServerTimestamp Upper);

/// <summary>A point and conditional bounds in one client epoch. All stamps are nanoseconds.</summary>
public readonly record struct LocalTimeProjection(LocalTimestamp Estimate, LocalTimestamp Lower, LocalTimestamp Upper);

/// <summary>Receiver minus sender, in server nanoseconds. Bounds include both network clock mappings.</summary>
public readonly record struct ClockDelay(Int128 EstimateNanoseconds, Int128 LowerNanoseconds, Int128 UpperNanoseconds)
{
    public static ClockProjectionStatus TryMeasure(ClockMap senderMap, LocalTimestamp sender,
        ClockMap receiverMap, LocalTimestamp receiver, out ClockDelay delay)
    {
        delay = default;
        if (senderMap.ServerEpoch != receiverMap.ServerEpoch)
            return ClockProjectionStatus.EpochMismatch;
        var senderStatus = senderMap.TryProject(sender, out var a);
        if (senderStatus != ClockProjectionStatus.Success)
            return senderStatus;
        var receiverStatus = receiverMap.TryProject(receiver, out var b);
        if (receiverStatus != ClockProjectionStatus.Success)
            return receiverStatus;

        Int128 lower = (Int128)b.Lower.Nanoseconds - a.Upper.Nanoseconds;
        Int128 upper = (Int128)b.Upper.Nanoseconds - a.Lower.Nanoseconds;
        if (upper - lower > 100_000_000)
            return ClockProjectionStatus.ClockUncertain;
        delay = new((Int128)b.Estimate.Nanoseconds - a.Estimate.Nanoseconds, lower, upper);
        return ClockProjectionStatus.Success;
    }
}

/// <summary>Descriptive diagnostics. The midpoint MAD is neither a confidence interval nor a bias bound.</summary>
public readonly record struct ClockSyncStatistics(int SampleCount, int FitSampleCount,
    decimal MinimumRttNanoseconds, decimal MedianRttNanoseconds, decimal P95RttNanoseconds,
    decimal MidpointResidualMadNanoseconds);

/// <summary>Immutable model for a single client and server epoch, with bracketing support.</summary>
public sealed class ClockMap
{
    internal const decimal PpmScale = 1_000_000;
    internal const long MaximumAnchorAgeNanoseconds = 3_000_000_000;
    // Outward padding for finite decimal arithmetic in the centred model.
    private const decimal NumericPaddingNanoseconds = 1;

    private readonly ClockRegion region;
    private readonly ClockVertex point;
    private readonly decimal[] anchors;

    internal ClockMap(ClientClockEpoch clientEpoch, ServerClockEpoch serverEpoch, long version,
        LocalTimestamp lastReceivedAt, ClockRegion region, ClockVertex point, decimal[] anchors,
        ClockSyncStatistics statistics, ClockSyncAssumptions assumptions)
    {
        ClientEpoch = clientEpoch;
        ServerEpoch = serverEpoch;
        Version = version;
        LastReceivedAt = lastReceivedAt;
        this.region = region;
        this.point = point;
        this.anchors = anchors;
        Statistics = statistics;
        Assumptions = assumptions;
    }

    public ClientClockEpoch ClientEpoch { get; }
    public ServerClockEpoch ServerEpoch { get; }
    public long Version { get; }
    public LocalTimestamp LastReceivedAt { get; }
    public ClockSyncStatistics Statistics { get; }
    public ClockSyncAssumptions Assumptions { get; }
    public decimal DriftPpm => point.DriftPpm;
    public decimal MinimumDriftPpm => region.Vertices.Min(v => v.DriftPpm);
    public decimal MaximumDriftPpm => region.Vertices.Max(v => v.DriftPpm);

    public ClockProjectionStatus TryProject(LocalTimestamp timestamp, out ServerTimeProjection projection)
    {
        projection = default;
        if (timestamp.Epoch != ClientEpoch)
            return ClockProjectionStatus.EpochMismatch;
        decimal c = timestamp.Nanoseconds;
        var support = CheckSupport(c, c);
        if (support != ClockProjectionStatus.Success)
            return support;

        decimal pad = Assumptions.NonAffineNanoseconds + NumericPaddingNanoseconds;
        decimal lo = region.Vertices.Min(v => region.Project(v, c)) - pad;
        decimal hi = region.Vertices.Max(v => region.Project(v, c)) + pad;
        if (!TryRoundBounds(region.Project(point, c), lo, hi, out var rounded))
            return ClockProjectionStatus.Overflow;
        projection = new(new(ServerEpoch, rounded.Estimate), new(ServerEpoch, rounded.Lower),
            new(ServerEpoch, rounded.Upper));
        return ClockProjectionStatus.Success;
    }

    public ClockProjectionStatus TryUnproject(ServerTimestamp timestamp, out LocalTimeProjection projection) =>
        TryUnproject(new ServerTimeProjection(timestamp, timestamp, timestamp), out projection);

    /// <summary>Inverse projection that also propagates uncertainty from the input server interval.</summary>
    public ClockProjectionStatus TryUnproject(ServerTimeProjection timestamp, out LocalTimeProjection projection)
    {
        projection = default;
        if (timestamp.Estimate.Epoch != ServerEpoch || timestamp.Lower.Epoch != ServerEpoch ||
            timestamp.Upper.Epoch != ServerEpoch)
            return ClockProjectionStatus.EpochMismatch;
        if (timestamp.Lower.Nanoseconds > timestamp.Estimate.Nanoseconds ||
            timestamp.Estimate.Nanoseconds > timestamp.Upper.Nanoseconds)
            throw new ArgumentException("Expected a server interval containing its estimate.", nameof(timestamp));

        decimal pad = Assumptions.NonAffineNanoseconds + NumericPaddingNanoseconds;
        try
        {
            decimal lo = region.Vertices.Min(v => region.Unproject(v, timestamp.Lower.Nanoseconds - pad));
            decimal hi = region.Vertices.Max(v => region.Unproject(v, timestamp.Upper.Nanoseconds + pad));
            decimal estimate = region.Unproject(point, timestamp.Estimate.Nanoseconds);
            if (!TryRoundBounds(estimate, lo, hi, out var rounded))
                return ClockProjectionStatus.Overflow;
            var support = CheckSupport(rounded.Lower, rounded.Upper);
            if (support != ClockProjectionStatus.Success)
                return support;
            projection = new(new(ClientEpoch, rounded.Estimate), new(ClientEpoch, rounded.Lower),
                new(ClientEpoch, rounded.Upper));
            return ClockProjectionStatus.Success;
        }
        catch (OverflowException)
        {
            return ClockProjectionStatus.Overflow;
        }
    }

    private ClockProjectionStatus CheckSupport(decimal lower, decimal upper)
    {
        if (lower <= anchors[0] || upper >= anchors[^1])
            return ClockProjectionStatus.Unbracketed;
        if (Distance(lower) > MaximumAnchorAgeNanoseconds || Distance(upper) > MaximumAnchorAgeNanoseconds)
            return ClockProjectionStatus.ClockUncertain;
        for (int i = 1; i < anchors.Length; i++)
        {
            decimal middle = (anchors[i - 1] + anchors[i]) / 2;
            if (middle > lower && middle < upper && middle - anchors[i - 1] > MaximumAnchorAgeNanoseconds)
                return ClockProjectionStatus.ClockUncertain;
        }
        return ClockProjectionStatus.Success;
    }

    private decimal Distance(decimal c) => anchors.Min(anchor => Math.Abs(c - anchor));

    private static bool TryRoundBounds(decimal estimate, decimal lo, decimal hi,
        out (long Estimate, long Lower, long Upper) result)
    {
        result = default;
        decimal lower = Math.Floor(lo);
        decimal upper = Math.Ceiling(hi);
        if (lower < long.MinValue || upper > long.MaxValue)
            return false;
        result = ((long)Math.Clamp(Math.Round(estimate, MidpointRounding.AwayFromZero), lower, upper),
            (long)lower, (long)upper);
        return true;
    }
}
