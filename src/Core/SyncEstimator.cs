using System.Diagnostics;

namespace DelayMeasure.Core;

public enum SyncSampleStatus
{
    Accepted,
    EpochMismatch,
    DuplicateOrReordered,
    InvalidTimestamps,
    OutsideWindow,
    ClockRegression,
    Inconsistent,
}

public enum ClockSyncStatus { Ready, WarmingUp, Stale, EpochMismatch, ClockRegression }

/// <summary>Maintains a 60-second history for one client to one VPS. Call serially.</summary>
public sealed class SyncEstimator
{
    private const long WindowNanoseconds = 60_000_000_000;
    private const long MinimumSpanNanoseconds = 10_000_000_000;
    private const long BucketNanoseconds = 5_000_000_000;
    private const int MinimumSamples = 12;

    private readonly Func<LocalTimestamp> readClock;
    private readonly ClockSyncAssumptions assumptions;
    private readonly List<SyncSample> history = [];
    private readonly Queue<(long ClientReceipt, long ServerSend)> pendingOrderChecks = new();
    private ClientClockEpoch clientEpoch;
    private ServerClockEpoch serverEpoch;
    private SyncSample? lastObserved;
    private SyncSample? lastAnchor;
    private long? latestCompletedServerSend;
    private LocalTimestamp? lastClockRead;
    private bool clientRegressed;
    private bool serverRegressed;
    private bool clockEpochMismatch;
    private ClockRegion? region;
    private ClockMap? map;
    private long version;

    public SyncEstimator(ClientClockEpoch clientEpoch, ServerClockEpoch serverEpoch,
        Func<LocalTimestamp> readClock, ClockSyncAssumptions assumptions)
    {
        this.readClock = readClock ?? throw new ArgumentNullException(nameof(readClock));
        this.assumptions = assumptions ?? throw new ArgumentNullException(nameof(assumptions));
        this.assumptions.Validate();
        Reset(clientEpoch, serverEpoch);
    }

    /// <summary>Authoritative epoch binding, also used after a known sleep, reconnect or frequency change.</summary>
    public void Reset(ClientClockEpoch client, ServerClockEpoch server)
    {
        if (client.Id == Guid.Empty || server.Id == Guid.Empty)
            throw new ArgumentException("Both clock epochs must be non-empty.");
        if ((clientRegressed && client == clientEpoch) || (serverRegressed && server == serverEpoch))
            throw new ArgumentException("A regressed clock requires a new epoch.");
        clientEpoch = client;
        serverEpoch = server;
        lastObserved = lastAnchor = null;
        latestCompletedServerSend = null;
        pendingOrderChecks.Clear();
        lastClockRead = null;
        clientRegressed = serverRegressed = clockEpochMismatch = false;
        ClearHistory();
    }

    /// <summary>
    /// Accepts transport-validated, matched exchanges. Sequence numbers follow client sends.
    /// Capture T4 at receipt, before any processing queue.
    /// </summary>
    public SyncSampleStatus Add(SyncSample sample)
    {
        var now = readClock();
        var status = CheckClock(now);
        if (status == ClockSyncStatus.EpochMismatch)
            return SyncSampleStatus.EpochMismatch;
        if (status == ClockSyncStatus.ClockRegression)
            return SyncSampleStatus.ClockRegression;
        if (sample.T1.Epoch != clientEpoch || sample.T4.Epoch != clientEpoch ||
            sample.T2.Epoch != serverEpoch || sample.T3.Epoch != serverEpoch)
            return SyncSampleStatus.EpochMismatch;
        if (lastObserved is SyncSample previous && sample.Sequence <= previous.Sequence)
            return SyncSampleStatus.DuplicateOrReordered;
        bool localRegression = sample.T4.Nanoseconds < sample.T1.Nanoseconds ||
            sample.T4.Nanoseconds > now.Nanoseconds;
        bool remoteRegression = sample.T3.Nanoseconds < sample.T2.Nanoseconds;
        localRegression |= lastObserved is SyncSample lastSend && sample.T1.Nanoseconds < lastSend.T1.Nanoseconds;
        if (localRegression || remoteRegression)
        {
            InvalidateRegressedClocks(localRegression, remoteRegression);
            return SyncSampleStatus.ClockRegression;
        }
        if (lastObserved is SyncSample lastReceipt && sample.T4.Nanoseconds < lastReceipt.T4.Nanoseconds)
            return SyncSampleStatus.DuplicateOrReordered;
        if (!ClockRegion.IsExchangeFeasible(sample, assumptions))
        {
            ClearHistory();
            return SyncSampleStatus.InvalidTimestamps;
        }

        // A server send is known to precede this server receive once its reply was
        // received by the client before this request was sent. Overlaps can reorder.
        while (pendingOrderChecks.TryPeek(out var prior) && prior.ClientReceipt < sample.T1.Nanoseconds)
        {
            pendingOrderChecks.Dequeue();
            latestCompletedServerSend = Math.Max(latestCompletedServerSend ?? long.MinValue, prior.ServerSend);
        }
        if (latestCompletedServerSend is long serverSend && sample.T2.Nanoseconds < serverSend)
        {
            InvalidateRegressedClocks(local: false, remote: true);
            return SyncSampleStatus.ClockRegression;
        }
        lastObserved = sample;
        pendingOrderChecks.Enqueue((sample.T4.Nanoseconds, sample.T3.Nanoseconds));

        if ((decimal)now.Nanoseconds - sample.T1.Nanoseconds > WindowNanoseconds)
            return SyncSampleStatus.OutsideWindow;

        if (lastAnchor is SyncSample anchor &&
            (decimal)sample.T4.Nanoseconds - anchor.T4.Nanoseconds > ClockMap.MaximumAnchorAgeNanoseconds)
            ClearHistory();
        lastAnchor = sample;
        RemoveExpired(now);
        history.Add(sample);
        map = null;
        region = ClockRegion.Fit(history, assumptions);
        if (region is not null)
            return SyncSampleStatus.Accepted;

        ClearHistory();
        // A clock change invalidates the previous lock. A valid new exchange can seed the next one.
        region = ClockRegion.Fit([sample], assumptions);
        if (region is not null)
            history.Add(sample);
        return SyncSampleStatus.Inconsistent;
    }

    public ClockSyncStatus GetMap(out ClockMap? result)
    {
        result = null;
        var now = readClock();
        var status = CheckClock(now);
        if (status != ClockSyncStatus.Ready)
            return status;
        // Keep captured history during a queue drain. Add resets it on an actual receipt gap.
        if (lastAnchor is SyncSample last &&
            (decimal)now.Nanoseconds - last.T4.Nanoseconds > ClockMap.MaximumAnchorAgeNanoseconds)
            return ClockSyncStatus.Stale;
        RemoveExpired(now);
        if (region is null || history.Count < MinimumSamples ||
            history[^1].ClientMidpoint - history[0].ClientMidpoint < MinimumSpanNanoseconds)
            return ClockSyncStatus.WarmingUp;
        result = map ??= BuildMap(region);
        return ClockSyncStatus.Ready;
    }

    private ClockMap BuildMap(ClockRegion feasible)
    {
        var rtts = history.Select(s => s.RoundTripNanoseconds).Order().ToArray();
        decimal medianRtt = MedianSorted(rtts);
        decimal anchor = history[0].ClientMidpoint;
        var selected = history.GroupBy(s => (long)((s.ClientMidpoint - anchor) / BucketNanoseconds))
            .Select(bucket => bucket.MinBy(s => s.RoundTripNanoseconds))
            .Where(s => s.RoundTripNanoseconds <= medianRtt).ToArray();
        var drifts = new List<decimal>();
        for (int i = 0; i < selected.Length; i++)
        {
            for (int j = i + 1; j < selected.Length; j++)
            {
                decimal span = selected[j].ClientMidpoint - selected[i].ClientMidpoint;
                if (span >= MinimumSpanNanoseconds / 2)
                    drifts.Add(((selected[j].ServerMidpoint - selected[i].ServerMidpoint) - span) *
                        ClockMap.PpmScale / span);
            }
        }
        var fit = feasible.SelectPoint(history, selected, drifts.Count == 0 ? 0 : Median(drifts), assumptions);
        decimal? mad = null;
        if (drifts.Count > 0)
        {
            var residuals = selected.Select(s => (ClockFraction.FromDecimal(s.ServerMidpoint) -
                feasible.Project(fit, ClockFraction.FromDecimal(s.ClientMidpoint))).ToDecimal()).ToArray();
            decimal residualMedian = Median(residuals);
            mad = Median(residuals.Select(r => Math.Abs(r - residualMedian)));
        }
        var stats = new ClockSyncStatistics(history.Count, selected.Length, rtts[0], medianRtt,
            rtts[(int)Math.Ceiling(rtts.Length * 0.95m) - 1], mad, drifts.Count,
            selected[^1].ClientMidpoint - selected[0].ClientMidpoint);
        return new(clientEpoch, serverEpoch, ++version, history[^1].T4, feasible, fit,
            history.Select(s => s.ClientMidpoint).ToArray(), stats, assumptions);
    }

    private static decimal Median(IEnumerable<decimal> values) => MedianSorted(values.Order().ToArray());

    private static decimal MedianSorted(decimal[] ordered) =>
        (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;

    private ClockSyncStatus CheckClock(LocalTimestamp now)
    {
        if (now.Epoch != clientEpoch)
        {
            clockEpochMismatch = true;
            ClearHistory();
        }
        if (clockEpochMismatch)
            return ClockSyncStatus.EpochMismatch;
        if (lastClockRead is LocalTimestamp last && now.Nanoseconds < last.Nanoseconds)
        {
            InvalidateRegressedClocks(local: true, remote: false);
            return ClockSyncStatus.ClockRegression;
        }
        lastClockRead = now;
        return clientRegressed || serverRegressed ? ClockSyncStatus.ClockRegression : ClockSyncStatus.Ready;
    }

    private void InvalidateRegressedClocks(bool local, bool remote)
    {
        clientRegressed |= local;
        serverRegressed |= remote;
        ClearHistory();
    }

    private void RemoveExpired(LocalTimestamp now)
    {
        if (history.RemoveAll(s => (decimal)now.Nanoseconds - s.T1.Nanoseconds > WindowNanoseconds) == 0)
            return;
        map = null;
        region = history.Count == 0 ? null : ClockRegion.Fit(history, assumptions);
    }

    private void ClearHistory()
    {
        history.Clear();
        region = null;
        map = null;
    }
}

/// <summary>Transport adapters can stamp Windows QPC and VPS Stopwatch using the existing unit conversions.</summary>
public static class MonotonicClock
{
    public static LocalTimestamp ReadClient(ClientClockEpoch epoch) =>
        TimeUnits.ToLocalTimestamp(new QpcTimestamp(epoch, Stopwatch.GetTimestamp()), Stopwatch.Frequency);

    public static ServerTimestamp ReadServer(ServerClockEpoch epoch) =>
        TimeUnits.ToServerTimestamp(epoch, Stopwatch.GetTimestamp(), Stopwatch.Frequency);
}
