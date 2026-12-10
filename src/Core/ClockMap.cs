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

public enum ClockDelayRejection
{
    None, ServerEpochMismatch, InvalidProjectionBounds, CombinedWidthExceeded,
}

/// <summary>Width in server nanoseconds, available once both projections have valid bounds in one epoch.</summary>
public readonly record struct ClockDelayDiagnostics(ClockDelayRejection Rejection, Int128? CombinedWidthNanoseconds);

/// <summary>Receiver minus sender, in server nanoseconds. Bounds include both network clock mappings.</summary>
public readonly record struct ClockDelay(Int128 EstimateNanoseconds, Int128 LowerNanoseconds, Int128 UpperNanoseconds)
{
    public const long MaximumCombinedWidthNanoseconds = 100_000_000;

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
        return TryMeasure(a, b, out delay);
    }

    /// <summary>Combines independent, already-bracketed projections of the same marker.</summary>
    public static ClockProjectionStatus TryMeasure(ServerTimeProjection sender, ServerTimeProjection receiver,
        out ClockDelay delay) => TryMeasure(sender, receiver, out delay, out _);

    public static ClockProjectionStatus TryMeasure(ServerTimeProjection sender, ServerTimeProjection receiver,
        out ClockDelay delay, out ClockDelayDiagnostics diagnostics) =>
        TryMeasure(sender, receiver, out delay, out diagnostics, out _);

    /// <summary>Also returns diagnostic bounds when both projections are valid but too wide.</summary>
    public static ClockProjectionStatus TryMeasure(ServerTimeProjection sender, ServerTimeProjection receiver,
        out ClockDelay delay, out ClockDelayDiagnostics diagnostics, out ClockDelay? unacceptedDelay)
    {
        delay = default;
        unacceptedDelay = null;
        var epoch = sender.Estimate.Epoch;
        if (epoch.Id == Guid.Empty || sender.Lower.Epoch != epoch || sender.Upper.Epoch != epoch ||
            receiver.Estimate.Epoch != epoch || receiver.Lower.Epoch != epoch || receiver.Upper.Epoch != epoch)
        {
            diagnostics = new(ClockDelayRejection.ServerEpochMismatch, null);
            return ClockProjectionStatus.EpochMismatch;
        }
        if (sender.Lower.Nanoseconds > sender.Estimate.Nanoseconds || sender.Estimate.Nanoseconds > sender.Upper.Nanoseconds ||
            receiver.Lower.Nanoseconds > receiver.Estimate.Nanoseconds || receiver.Estimate.Nanoseconds > receiver.Upper.Nanoseconds)
        {
            diagnostics = new(ClockDelayRejection.InvalidProjectionBounds, null);
            return ClockProjectionStatus.ClockUncertain;
        }
        Int128 lower = (Int128)receiver.Lower.Nanoseconds - sender.Upper.Nanoseconds;
        Int128 upper = (Int128)receiver.Upper.Nanoseconds - sender.Lower.Nanoseconds;
        Int128 width = upper - lower;
        if (width > MaximumCombinedWidthNanoseconds)
        {
            diagnostics = new(ClockDelayRejection.CombinedWidthExceeded, width);
            unacceptedDelay = new((Int128)receiver.Estimate.Nanoseconds - sender.Estimate.Nanoseconds, lower, upper);
            return ClockProjectionStatus.ClockUncertain;
        }
        diagnostics = new(ClockDelayRejection.None, width);
        delay = new((Int128)receiver.Estimate.Nanoseconds - sender.Estimate.Nanoseconds, lower, upper);
        return ClockProjectionStatus.Success;
    }
}

/// <summary>Descriptive diagnostics. The midpoint MAD is neither a confidence interval nor a bias bound.</summary>
public readonly record struct ClockSyncStatistics(int SampleCount, int FitSampleCount,
    decimal MinimumRttNanoseconds, decimal MedianRttNanoseconds, decimal P95RttNanoseconds,
    decimal? MidpointResidualMadNanoseconds, int FitPairCount, decimal FitSpanNanoseconds)
{
    public bool UsesFallbackRate => FitPairCount == 0;
}

/// <summary>Signed distances to the fit-window endpoints and distance to the nearest sync midpoint, in client nanoseconds.</summary>
public readonly record struct ClockAnchorSupport(decimal SinceFirstAnchorNanoseconds, decimal UntilLastAnchorNanoseconds,
    decimal NearestAnchorDistanceNanoseconds);

/// <summary>Immutable model for a single client and server epoch, with bracketing support.</summary>
public sealed class ClockMap
{
    internal const long PpmScale = 1_000_000;
    public const long MaximumAnchorAgeNanoseconds = 3_000_000_000;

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
    public decimal DriftPpm => point.DriftPpm.ToDecimal();
    /// <summary>Lower feasible drift in ppm, rounded down to decimal precision.</summary>
    public decimal MinimumDriftPpm => region.Vertices.Min(v => v.DriftPpm).ToDecimal(direction: -1);
    /// <summary>Upper feasible drift in ppm, rounded up to decimal precision.</summary>
    public decimal MaximumDriftPpm => region.Vertices.Max(v => v.DriftPpm).ToDecimal(direction: 1);

    public ClockProjectionStatus TryProject(LocalTimestamp timestamp, out ServerTimeProjection projection) =>
        TryProject(timestamp, out projection, out _);

    public ClockProjectionStatus TryProject(LocalTimestamp timestamp, out ServerTimeProjection projection,
        out ClockAnchorSupport? support)
    {
        projection = default;
        support = null;
        if (timestamp.Epoch != ClientEpoch)
            return ClockProjectionStatus.EpochMismatch;
        long c = timestamp.Nanoseconds;
        var status = CheckSupport(c, c, out decimal nearest);
        support = new(c - anchors[0], anchors[^1] - c, nearest);
        if (status != ClockProjectionStatus.Success)
            return status;

        long pad = Assumptions.NonAffineNanoseconds;
        var lo = region.Vertices.Min(v => region.Project(v, c)) - pad;
        var hi = region.Vertices.Max(v => region.Project(v, c)) + pad;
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

        long pad = Assumptions.NonAffineNanoseconds;
        ClockFraction serverLower = (ClockFraction)timestamp.Lower.Nanoseconds - pad;
        ClockFraction serverUpper = (ClockFraction)timestamp.Upper.Nanoseconds + pad;
        var lo = region.Vertices.Min(v => region.Unproject(v, serverLower));
        var hi = region.Vertices.Max(v => region.Unproject(v, serverUpper));
        var estimate = region.Unproject(point, timestamp.Estimate.Nanoseconds);
        if (!TryRoundBounds(estimate, lo, hi, out var rounded))
            return ClockProjectionStatus.Overflow;
        var support = CheckSupport(rounded.Lower, rounded.Upper, out _);
        if (support != ClockProjectionStatus.Success)
            return support;
        projection = new(new(ClientEpoch, rounded.Estimate), new(ClientEpoch, rounded.Lower),
            new(ClientEpoch, rounded.Upper));
        return ClockProjectionStatus.Success;
    }

    private ClockProjectionStatus CheckSupport(decimal lower, decimal upper, out decimal nearest)
    {
        nearest = Distance(lower);
        if (lower <= anchors[0] || upper >= anchors[^1])
            return ClockProjectionStatus.Unbracketed;
        if (nearest > MaximumAnchorAgeNanoseconds || (upper != lower && Distance(upper) > MaximumAnchorAgeNanoseconds))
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

    private static bool TryRoundBounds(ClockFraction estimate, ClockFraction lo, ClockFraction hi,
        out (long Estimate, long Lower, long Upper) result)
    {
        result = default;
        var lower = lo.Round(direction: -1);
        var upper = hi.Round(direction: 1);
        if (lower < long.MinValue || upper > long.MaxValue)
            return false;
        result = ((long)estimate.Round(direction: 0), (long)lower, (long)upper);
        return true;
    }
}
