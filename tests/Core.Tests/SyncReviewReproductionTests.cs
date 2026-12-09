using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class SyncReviewReproductionTests
{
    [Fact]
    public void AstraCounterexampleKeepsTheEntireFeasibleSegment()
    {
        var a = new ExchangeHistory();
        (int Second, int Up, int Rtt)[] initial =
        [
            (0, 3, 26), (1, 63, 104), (2, 6, 96), (3, 13, 28), (4, 12, 23),
            (5, 44, 50), (6, 1, 111), (7, 68, 102), (8, 13, 27),
        ];
        foreach (var (second, up, rtt) in initial)
            a.AcceptMs(second * 1000, second * 1000 + up, second * 1000 + up, second * 1000 + rtt);
        const long c = 10_000_000_000;
        a.Accept(c, c - 2, c - 2, c);
        a.Accept(c, c + 2, c + 2, c);
        a.AcceptMs(11000, 11031, 11031, 11072);

        var b = new ExchangeHistory(a.Server);
        for (long t = 0; t <= 12_000_000_000; t += 1_000_000_000)
            b.Accept(t, t, t, t);
        var aMap = a.Ready();
        const long tA = 1_000_000_000;
        const long tB = 1_150_000_000;
        Assert.Equal(ClockProjectionStatus.Success, aMap.TryProject(new(a.Client, tA), out var direct));
        Assert.Equal(ClockProjectionStatus.Success,
            aMap.TryUnproject(new ServerTimestamp(a.Server, tA), out var inverse));
        Assert.Equal(ClockProjectionStatus.Success,
            ClockDelay.TryMeasure(aMap, new(a.Client, tA), b.Ready(), new(b.Client, tB), out var delay));

        Assert.True(delay.LowerNanoseconds <= 150_000_000 && delay.UpperNanoseconds >= 150_000_000,
            $"Truth 150000000, estimate {delay.EstimateNanoseconds}, interval [{delay.LowerNanoseconds}, {delay.UpperNanoseconds}]");
        Assert.Equal(-250.0005m, aMap.MinimumDriftPpm);
        Assert.Equal(500m, aMap.MaximumDriftPpm);
        Assert.Equal(995_500_000, direct.Lower.Nanoseconds);
        Assert.Equal(1_002_250_005, direct.Upper.Nanoseconds);
        Assert.Equal(997_749_432, inverse.Lower.Nanoseconds);
        Assert.Equal(1_004_497_752, inverse.Upper.Nanoseconds);
        Assert.Equal((Int128)147_749_993, delay.LowerNanoseconds);
        Assert.Equal((Int128)154_500_002, delay.UpperNanoseconds);
    }

    [Fact]
    public void OverlappingRequestsKeepTheLock()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.Ready();
        history.AcceptMs(13000, 13800, 13800, 14600);
        history.AcceptMs(14000, 14810, 14810, 14900);
        Assert.Equal(15, history.Ready().Statistics.SampleCount);
        history.AcceptMs(15000, 15100, 15800, 15900);
        history.AcceptMs(15200, 15300, 16000, 16100);
        Assert.Equal(17, history.Ready().Statistics.SampleCount);
    }

    [Fact]
    public void DuplicatesAndUnmatchedEpochPacketsDoNotInvalidateTheLock()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        var map = history.Ready();
        var late = history.SampleMs(1000, 1005, 995, 1010) with { Sequence = 1 };
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(late));
        var unmatched = late with { Sequence = 100, T2 = new(new(Guid.NewGuid()), 1005_000_000) };
        Assert.Equal(SyncSampleStatus.EpochMismatch, history.Estimator.Add(unmatched));
        Assert.Same(map, history.Ready());
    }

    [Fact]
    public void TrustedServerRegressionInvalidatesTheCurrentLock()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        var frozen = history.Ready();
        var exchange = history.SampleMs(13000, 13010, 12990, 13020);
        history.Now = exchange.T4;
        var status = history.Estimator.Add(exchange);
        var ready = history.Estimator.GetMap(out var current);
        Assert.True(status == SyncSampleStatus.ClockRegression && ready == ClockSyncStatus.ClockRegression,
            $"Add = {status}, GetMap = {ready}");
        Assert.Null(current);
        Assert.Equal(ClockProjectionStatus.Success, frozen.TryProject(new(history.Client, 1_000_000_000), out _));
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        var next = history.SampleMs(14000, 14005, 14005, 14010);
        history.Now = next.T4;
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(next));

        var newServer = new ServerClockEpoch(Guid.NewGuid());
        history.Estimator.Reset(history.Client, newServer);
        Assert.Equal(SyncSampleStatus.EpochMismatch, history.Estimator.Add(next));
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        for (int i = 14; i <= 26; i++)
        {
            long t = i * 1_000_000_000L;
            history.Now = new(history.Client, t + 10_000_000);
            Assert.Equal(SyncSampleStatus.Accepted, history.Estimator.Add(new((ulong)i, new(history.Client, t),
                new(newServer, t + 5_000_000), new(newServer, t + 5_000_000), history.Now)));
        }
        Assert.Equal(newServer, history.Ready().ServerEpoch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalRegressionIsLatchedEvenAfterTheClockCatchesUp(bool withinExchange)
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.Ready();
        if (withinExchange)
        {
            var sample = history.SampleMs(14000, 13005, 13005, 13010);
            history.Now = sample.T4;
            Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(sample));
        }
        else
        {
            history.Now = new(history.Client, 11_000_000_000);
            Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out _));
        }
        history.Now = new(history.Client, 14_010_000_000);
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out _));
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, new(Guid.NewGuid())));
    }

    [Fact]
    public void ImpossibleRoundTripInvalidatesReadiness()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.Ready();
        var sample = history.SampleMs(13000, 13005, 13050, 13010);
        history.Now = sample.T4;
        Assert.Equal(SyncSampleStatus.InvalidTimestamps, history.Estimator.Add(sample));
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
    }

    [Fact]
    public void QueuedExchangesProduceTheSameMapAsImmediateProcessing()
    {
        var immediate = new ExchangeHistory();
        immediate.WarmUp();
        var queued = new ExchangeHistory(immediate.Server, client: immediate.Client)
        {
            Now = new(immediate.Client, 12_010_000_000),
        };
        queued.WarmUp(queued: true);
        var direct = immediate.Ready();
        var delayed = queued.Ready();
        Assert.Equal(direct.Statistics, delayed.Statistics);
        Assert.Equal(ClockProjectionStatus.Success,
            direct.TryProject(new(immediate.Client, 6_000_000_000), out var expected));
        Assert.Equal(ClockProjectionStatus.Success,
            delayed.TryProject(new(queued.Client, 6_000_000_000), out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void StaleReadsDuringQueueDrainAndActualReceiveGapsAreDistinct()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 12_010_000_000);
        for (int t = 0; t <= 12000; t += 1000)
        {
            history.Accept(history.SampleMs(t, t + 5, t + 5, t + 10), queued: true);
            if (t < 9000)
                Assert.Equal(ClockSyncStatus.Stale, history.Estimator.GetMap(out _));
        }
        Assert.Equal(13, history.Ready().Statistics.SampleCount);
        history.AcceptMs(15001, 15006, 15006, 15011);
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
    }

    [Fact]
    public void EmptySlopeFitReportsFallbackAndUnavailableMad()
    {
        var history = new ExchangeHistory();
        for (int t = 0; t < 4000; t += 250)
            history.AcceptMs(t, t + 5, t + 5, t + 10);
        for (int t = 4000; t <= 11000; t += 1000)
            history.AcceptMs(t, t + 10, t + 10, t + 20);
        var map = history.Ready();
        Assert.Equal(24, map.Statistics.SampleCount);
        Assert.Equal(1, map.Statistics.FitSampleCount);
        Assert.Equal(0, map.Statistics.FitPairCount);
        Assert.Equal(0, map.Statistics.FitSpanNanoseconds);
        Assert.True(map.Statistics.UsesFallbackRate);
        Assert.Null(map.Statistics.MidpointResidualMadNanoseconds);
        Assert.Equal(-500m, map.MinimumDriftPpm);
        Assert.Equal(500m, map.MaximumDriftPpm);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PublicDiagnosticsRejectMixedAndEmptyEpochs(int invalidStamp)
    {
        var history = new ExchangeHistory();
        var valid = history.SampleMs(0, 5, 5, 10);
        var invalid = invalidStamp switch
        {
            0 => valid with { T4 = valid.T4 with { Epoch = new(Guid.NewGuid()) } },
            1 => valid with { T3 = valid.T3 with { Epoch = new(Guid.NewGuid()) } },
            2 => valid with { T1 = new(default, 0), T4 = new(default, 10_000_000) },
            _ => valid with { T2 = new(default, 5_000_000), T3 = new(default, 5_000_000) },
        };
        Assert.Throws<InvalidOperationException>(() => invalid.RoundTripNanoseconds);
        Assert.Throws<InvalidOperationException>(() => invalid.OffsetNanoseconds);
    }

    [Fact]
    public void LinearAsymmetryImitatesDriftAndProducesNoMidpointScatter()
    {
        var history = new ExchangeHistory();
        for (int i = 0; i <= 35; i++)
        {
            long t = i * 1_000_000_000L;
            long received = t + 20_000_000 + i * 400_000;
            history.Accept(t, received, received, t + 40_000_000);
        }
        var map = history.Ready();
        Assert.Equal(400m, map.DriftPpm);
        Assert.False(map.Statistics.UsesFallbackRate);
        Assert.Equal(0m, map.Statistics.MidpointResidualMadNanoseconds);
        Assert.Equal(-500m, map.MinimumDriftPpm);
        Assert.Equal(500m, map.MaximumDriftPpm);
        const long truth = 20_020_000_000;
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(new(history.Client, truth), out var p));
        Assert.Equal(truth + 8_000_000, p.Estimate.Nanoseconds);
        Assert.InRange(truth, p.Lower.Nanoseconds, p.Upper.Nanoseconds);
    }

    [Fact]
    public void ContinuousAnchorsMeasureNinetyMillisecondsOfDriftAndDetectAPhaseContinuousRateChange()
    {
        var history = new ExchangeHistory();
        const long second = 1_000_000_000;
        for (int i = 0; i <= 601; i++)
        {
            long t = i * second;
            long server = t + i * 150_000;
            history.Accept(t, server, server, t);
        }
        var map = history.Ready();
        Assert.Equal(150m, map.DriftPpm);
        const long eventTime = 600 * second;
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(new(history.Client, eventTime), out var p));
        Assert.Equal(90_000_000, p.Estimate.Nanoseconds - eventTime);
        Assert.InRange(eventTime + 90_000_000, p.Lower.Nanoseconds, p.Upper.Nanoseconds);
        // The new rate starts at second 601 with continuous phase.
        const long changed = 602 * second + 601 * 150_000 - 150_000;
        var exchange = history.Sample(602 * second, changed, changed, 602 * second);
        history.Now = exchange.T4;
        Assert.Equal(SyncSampleStatus.Inconsistent, history.Estimator.Add(exchange));
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        for (int i = 603; i <= 614; i++)
        {
            long t = i * second;
            long s = t + 601 * 150_000 - (i - 601) * 150_000;
            history.Accept(t, s, s, t);
        }
        Assert.Equal(-150m, history.Ready().DriftPpm);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(250_000, true)]
    public void BetweenAnchorNonAffineErrorRequiresADeclaredAllowance(int allowance, bool covers)
    {
        var history = new ExchangeHistory(assumptions: new() { NonAffineNanoseconds = allowance });
        for (long t = 0; t <= 12_000_000_000; t += 1_000_000_000)
            history.Accept(t, t, t, t);
        const long local = 5_500_000_000;
        const long truth = local + 250_000;
        Assert.Equal(ClockProjectionStatus.Success,
            history.Ready().TryProject(new(history.Client, local), out var p));
        Assert.Equal(covers, p.Lower.Nanoseconds <= truth && truth <= p.Upper.Nanoseconds);
    }

    internal sealed class ExchangeHistory
    {
        private ulong sequence;

        internal ExchangeHistory(ServerClockEpoch? server = null, ClockSyncAssumptions? assumptions = null,
            ClientClockEpoch? client = null)
        {
            Client = client ?? new(Guid.NewGuid());
            Server = server ?? new(Guid.NewGuid());
            Now = new(Client, 0);
            Estimator = new(Client, Server, () => Now, assumptions ?? new());
        }

        internal ClientClockEpoch Client { get; }
        internal ServerClockEpoch Server { get; }
        internal SyncEstimator Estimator { get; }
        internal LocalTimestamp Now { get; set; }

        internal SyncSample Sample(long t1, long t2, long t3, long t4) =>
            new(sequence++, new(Client, t1), new(Server, t2), new(Server, t3), new(Client, t4));

        internal SyncSample SampleMs(long t1, long t2, long t3, long t4) =>
            Sample(t1 * 1_000_000, t2 * 1_000_000, t3 * 1_000_000, t4 * 1_000_000);

        internal void Accept(long t1, long t2, long t3, long t4) => Accept(Sample(t1, t2, t3, t4));

        internal void AcceptMs(long t1, long t2, long t3, long t4) => Accept(SampleMs(t1, t2, t3, t4));

        internal void Accept(SyncSample sample, bool queued = false)
        {
            if (!queued)
                Now = sample.T4;
            Assert.Equal(SyncSampleStatus.Accepted, Estimator.Add(sample));
        }

        internal void WarmUp(bool queued = false)
        {
            for (int t = 0; t <= 12000; t += 1000)
                Accept(SampleMs(t, t + 5, t + 5, t + 10), queued);
        }

        internal ClockMap Ready()
        {
            Assert.Equal(ClockSyncStatus.Ready, Estimator.GetMap(out var map));
            return Assert.IsType<ClockMap>(map);
        }
    }
}
