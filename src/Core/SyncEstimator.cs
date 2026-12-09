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
    CausalHistoryFull,
    CausalOrderUnknown,
}

public enum ClockSyncStatus
{
    Ready, WarmingUp, Stale, EpochMismatch, ClockRegression, CausalHistoryFull, CausalOrderUnknown,
}

/// <summary>Maintains a 60-second fit window and bounded causal history. Call serially.</summary>
public sealed class SyncEstimator
{
    private const long WindowNanoseconds = 60_000_000_000;
    private const long MinimumSpanNanoseconds = 10_000_000_000;
    private const long BucketNanoseconds = 5_000_000_000;
    private const int MinimumSamples = 12;
    private const int MaximumConfirmedExchanges = 4096;

    private readonly Func<LocalTimestamp> readClock;
    private readonly ClockSyncAssumptions assumptions;
    private readonly List<SyncSample> history = [];
    private readonly Dictionary<ulong, (long T1, long T2, long T3, long T4)> confirmedExchanges = [];
    private readonly HashSet<ClientClockEpoch> retiredClientEpochs = [];
    private readonly HashSet<ServerClockEpoch> retiredServerEpochs = [];
    private ClientClockEpoch clientEpoch;
    private ServerClockEpoch serverEpoch;
    private SyncSample? lastObserved;
    private SyncSample? lastAnchor;
    private LocalTimestamp? lastClockRead;
    private bool clientRegressed;
    private bool serverRegressed;
    private bool clockEpochMismatch;
    private bool causalHistoryFull;
    private bool causalOrderUnknown;
    private long? priorClientMaxServerSend;
    private long clientResetBoundary;
    private ClockRegion? region;
    private ClockMap? map;
    private long version;

    public SyncEstimator(ClientClockEpoch clientEpoch, ServerClockEpoch serverEpoch,
        Func<LocalTimestamp> readClock, ClockSyncAssumptions assumptions)
    {
        this.readClock = readClock ?? throw new ArgumentNullException(nameof(readClock));
        this.assumptions = assumptions ?? throw new ArgumentNullException(nameof(assumptions));
        this.assumptions.Validate();
        ValidateEpochs(clientEpoch, serverEpoch);
        this.clientEpoch = clientEpoch;
        this.serverEpoch = serverEpoch;
    }

    /// <summary>Rebinds after an authoritative change of at least one monotonic clock epoch.</summary>
    /// <remarks>
    /// Before changing the client epoch, stop the old request stream and submit its captured replies.
    /// The clock reader must already supply the new client epoch. Send new requests strictly after
    /// the timestamp read at Reset. The caller must validate epoch provenance and discard retired replies.
    /// </remarks>
    public void Reset(ClientClockEpoch client, ServerClockEpoch server)
    {
        ValidateEpochs(client, server);
        bool newClient = client != clientEpoch;
        bool newServer = server != serverEpoch;
        if (!newClient && !newServer)
            throw new ArgumentException("Reset requires a change of clock epoch.");
        if (retiredClientEpochs.Contains(client) || retiredServerEpochs.Contains(server))
            throw new ArgumentException("A retired clock epoch cannot be rebound.");
        if ((clientRegressed && !newClient) || (serverRegressed && !newServer))
            throw new ArgumentException("A regressed clock requires a new epoch.");
        if ((causalHistoryFull || causalOrderUnknown) && !newServer)
            throw new ArgumentException("Incomplete server causal history requires a new server epoch.");

        if (newClient)
        {
            var boundary = readClock();
            if (boundary.Epoch != client)
                throw new ArgumentException("The clock reader must supply the new client epoch.", nameof(client));
            retiredClientEpochs.Add(clientEpoch);
            clientResetBoundary = boundary.Nanoseconds;
            lastClockRead = boundary;
            clientRegressed = clockEpochMismatch = false;
        }
        if (newServer)
        {
            retiredServerEpochs.Add(serverEpoch);
            priorClientMaxServerSend = null;
            serverRegressed = causalHistoryFull = causalOrderUnknown = false;
        }
        else
        {
            // All retained replies were captured before Reset. Only new sends after
            // the boundary can be ordered against them across client clock epochs.
            foreach (var exchange in confirmedExchanges.Values)
                if (priorClientMaxServerSend is not long max || exchange.T3 > max)
                    priorClientMaxServerSend = exchange.T3;
        }
        clientEpoch = client;
        serverEpoch = server;
        lastObserved = lastAnchor = null;
        confirmedExchanges.Clear();
        ClearHistory();
    }

    private static void ValidateEpochs(ClientClockEpoch client, ServerClockEpoch server)
    {
        if (client.Id == Guid.Empty || server.Id == Guid.Empty)
            throw new ArgumentException("Both clock epochs must be non-empty.");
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
        if (status == ClockSyncStatus.CausalHistoryFull)
            return SyncSampleStatus.CausalHistoryFull;
        if (status == ClockSyncStatus.CausalOrderUnknown)
            return SyncSampleStatus.CausalOrderUnknown;
        // A matched sequence identifies one exchange. A repeated reply is not new evidence.
        if (confirmedExchanges.ContainsKey(sample.Sequence))
            return SyncSampleStatus.DuplicateOrReordered;
        long t1 = sample.T1.Nanoseconds;
        long t2 = sample.T2.Nanoseconds;
        long t3 = sample.T3.Nanoseconds;
        long t4 = sample.T4.Nanoseconds;
        if (t4 > now.Nanoseconds)
            return SyncSampleStatus.InvalidTimestamps;

        // Within a confirmed exchange, the protocol orders the stamps independently of Add.
        if (t4 < t1 || t3 < t2)
        {
            InvalidateRegressedClocks(local: t4 < t1, remote: t3 < t2);
            return SyncSampleStatus.ClockRegression;
        }
        if (!ClockRegion.IsExchangeFeasible(sample, assumptions))
        {
            if (IsReordered(sample))
                return SyncSampleStatus.DuplicateOrReordered;
            ClearHistory();
            return SyncSampleStatus.InvalidTimestamps;
        }

        if (priorClientMaxServerSend.HasValue && t1 <= clientResetBoundary)
        {
            causalOrderUnknown = true;
            ClearHistory();
            return SyncSampleStatus.CausalOrderUnknown;
        }

        bool localRegression = false;
        bool remoteRegression = priorClientMaxServerSend is long priorServerSend && t2 < priorServerSend;
        // Sequence orders client sends. Compare both directions regardless of processing order.
        // Client receipt before client send orders the corresponding server events.
        foreach (var (sequence, prior) in confirmedExchanges)
        {
            localRegression |= sequence < sample.Sequence ? prior.T1 > t1 : t1 > prior.T1;
            remoteRegression |= (prior.T4 < t1 && prior.T3 > t2) || (t4 < prior.T1 && t3 > prior.T2);
            if (localRegression && remoteRegression)
                break;
        }
        if (localRegression || remoteRegression)
        {
            InvalidateRegressedClocks(localRegression, remoteRegression);
            return SyncSampleStatus.ClockRegression;
        }

        // Arbitrarily late delivery makes eviction unsafe within this binding.
        if (confirmedExchanges.Count == MaximumConfirmedExchanges)
        {
            causalHistoryFull = true;
            ClearHistory();
            return SyncSampleStatus.CausalHistoryFull;
        }
        confirmedExchanges.Add(sample.Sequence, (t1, t2, t3, t4));
        return UpdateModel(sample, now);
    }

    private bool IsReordered(SyncSample sample) =>
        lastObserved is SyncSample previous &&
        (sample.Sequence <= previous.Sequence || sample.T4.Nanoseconds < previous.T4.Nanoseconds);

    private SyncSampleStatus UpdateModel(SyncSample sample, LocalTimestamp now)
    {
        if (IsReordered(sample))
            return SyncSampleStatus.DuplicateOrReordered;
        lastObserved = sample;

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
        if (clientRegressed || serverRegressed)
            return ClockSyncStatus.ClockRegression;
        if (causalOrderUnknown)
            return ClockSyncStatus.CausalOrderUnknown;
        return causalHistoryFull ? ClockSyncStatus.CausalHistoryFull : ClockSyncStatus.Ready;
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
