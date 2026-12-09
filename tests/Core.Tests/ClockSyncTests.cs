using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class ClockSyncTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 20)]
    [InlineData(-250, -50)]
    [InlineData(5000, 150)]
    [InlineData(-2000, -150)]
    [InlineData(2000, 0)]
    public void SymmetricRouteRecoversOffsetsAndDrift(int offsetMs, int ppm)
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), offsetMs, ppm);
        var first = client.Exchange(0, 12, 12, processingMs: 8);
        decimal expectedNominalRtt = 32_000_000m / client.Rate - 8_000_000m;
        Assert.InRange(first.RoundTripNanoseconds, expectedNominalRtt - 1, expectedNominalRtt + 1);
        if (ppm == 0)
            Assert.Equal(offsetMs * 1_000_000m, first.OffsetNanoseconds);
        Fill(client, 1, 45, _ => (12, 12));
        var map = client.GetMap();
        Assert.InRange(map.DriftPpm, ppm - 0.001m, ppm + 0.001m);
        Assert.InRange((decimal)ppm, map.MinimumDriftPpm, map.MaximumDriftPpm);
        long truth = 20_600_000_000;
        var qpc = new QpcTimestamp(client.Epoch, client.At(truth).Nanoseconds / 100);
        LocalTimestamp local = TimeUnits.ToLocalTimestamp(qpc, 10_000_000);
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(local, out var projection));
        Assert.InRange(projection.Estimate.Nanoseconds, truth - 102, truth + 102);
        Assert.InRange(truth, projection.Lower.Nanoseconds, projection.Upper.Nanoseconds);
    }

    [Fact]
    public void VariableQueuesAndSeededOutliersDoNotNarrowTheCausalRegion()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 100, -50);
        var random = new Random(1901);
        Fill(client, 0, 54, i => i % 5 == 0 ? (5, 5) : (random.Next(8, 70), random.Next(8, 95)),
            skip: i => i is 11 or 31);

        var map = client.GetMap();
        Assert.Equal(52, map.Statistics.SampleCount);
        Assert.InRange(map.Statistics.FitSampleCount, 8, 12);
        Assert.True(map.Statistics.P95RttNanoseconds > 90_000_000);
        Assert.InRange(map.DriftPpm, -50.001m, -49.999m);
        for (long truth = 2_500_000_000; truth < 50_000_000_000; truth += 250_000_000)
        {
            Assert.Equal(ClockProjectionStatus.Success, map.TryProject(client.At(truth), out var p));
            Assert.InRange(truth, p.Lower.Nanoseconds, p.Upper.Nanoseconds);
        }
    }

    [Fact]
    public void HistoryRejectsReorderedPacketsAndMalformedRoundTrips()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 0);
        SyncSample sample = client.Exchange(0, 10, 10, 5);
        Assert.Equal(SyncSampleStatus.Accepted, client.Estimator.Add(sample));
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, client.Estimator.Add(sample));
        var next = client.Exchange(1, 5, 5);
        var impossible = next with { T3 = next.T3 with { Nanoseconds = next.T3.Nanoseconds + 20_000_000 } };
        Assert.Equal(SyncSampleStatus.InvalidTimestamps, client.Estimator.Add(impossible));
        Assert.Equal(SyncSampleStatus.Accepted, client.Estimator.Add(next));
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, client.Estimator.Add(sample));
    }

    [Fact]
    public void PauseExpiresLockAndNewHistoryResynchronizesAfterTenMinutes()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), -250, 150);
        Fill(client, 0, 45, _ => (10, 10));
        var before = client.GetMap();
        client.AdvanceTo(600);
        Assert.Equal(ClockSyncStatus.Stale, client.Estimator.GetMap(out var expired));
        Assert.Null(expired);
        Fill(client, 600, 611, _ => (10, 10));
        Assert.Equal(ClockSyncStatus.WarmingUp, client.Estimator.GetMap(out _));
        Fill(client, 611, 645, _ => (10, 10));
        var after = client.GetMap();
        Assert.True(after.Version > before.Version);
        Assert.Equal(ClockProjectionStatus.Unbracketed, after.TryProject(client.At(300_000_000_000), out _));
        long truth = 621_000_000_000;
        Assert.Equal(ClockProjectionStatus.Success, after.TryProject(client.At(truth), out var projection));
        Assert.InRange(projection.Estimate.Nanoseconds, truth - 2, truth + 2);
    }

    [Fact]
    public void AContradictoryExchangeInvalidatesTheModelAndRestartsWarmup()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 0);
        Fill(client, 0, 20, _ => (5, 5));
        var before = client.GetMap();
        client.ChangeMappingAt(20, 200_000_000, ppm: 20);
        Assert.Equal(SyncSampleStatus.Inconsistent, client.Estimator.Add(client.Exchange(20, 5, 5)));
        Assert.Equal(ClockSyncStatus.WarmingUp, client.Estimator.GetMap(out _));
        Fill(client, 21, 43, _ => (5, 5));
        Assert.InRange(client.GetMap().DriftPpm, 19.999m, 20.001m);
        Assert.Equal(ClockProjectionStatus.Success, before.TryProject(new(client.Epoch, 10_000_000_000), out _));
    }

    [Fact]
    public void ServerRestartAndMonotonicRegressionCannotReuseThePreviousLock()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 0);
        Fill(client, 0, 20, _ => (10, 10));
        var previousMap = client.GetMap();
        var oldResponse = client.Exchange(20, 10, 10);
        var newServer = new ServerClockEpoch(Guid.NewGuid());
        client.Restart(newServer);
        Assert.Equal(SyncSampleStatus.EpochMismatch, client.Estimator.Add(oldResponse));
        Assert.Equal(ClockSyncStatus.WarmingUp, client.Estimator.GetMap(out _));
        Fill(client, 21, 43, _ => (10, 10));
        var newMap = client.GetMap();
        Assert.Equal(ClockProjectionStatus.EpochMismatch, ClockDelay.TryMeasure(previousMap, client.At(5_000_000_000),
            newMap, client.At(30_000_000_000), out _));

        client.AdvanceTo(1);
        Assert.Equal(ClockSyncStatus.ClockRegression, client.Estimator.GetMap(out _));
    }

    [Fact]
    public void WarmupWindowAndClientEpochAreEnforced()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 0);
        Fill(client, 0, 85, _ => (5, 5));
        var map = client.GetMap();
        Assert.Equal(60, map.Statistics.SampleCount);
        Assert.Equal(ClockProjectionStatus.Unbracketed, map.TryProject(client.At(2_000_000_000), out _));
        Assert.Equal(ClockProjectionStatus.EpochMismatch,
            map.TryProject(new(new ClientClockEpoch(Guid.NewGuid()), client.At(50_000_000_000).Nanoseconds), out _));
        client.ChangeClientEpoch();
        Assert.Equal(ClockSyncStatus.EpochMismatch, client.Estimator.GetMap(out _));
    }

    [Fact]
    public void LargeEpochOriginsPreserveSmallDurationsAndDetectOverflow()
    {
        Assert.Throws<OverflowException>(() => TimeUnits.ToLocalTimestamp(
            new QpcTimestamp(new(Guid.NewGuid()), long.MaxValue), 1));
        Assert.Throws<OverflowException>(() => TimeUnits.ToServerTimestamp(new(Guid.NewGuid()), long.MaxValue, 1));
        var client = new SimulatedClient(new(Guid.NewGuid()), 5_000,
            serverOrigin: long.MaxValue - 50_000_000_000);
        Fill(client, 0, 45, _ => (5, 5));
        var map = client.GetMap();
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(client.At(20_000_001_025), out var projection));
        Assert.Equal(client.ServerOrigin + 20_000_001_025, projection.Estimate.Nanoseconds);
        Assert.Equal(ClockProjectionStatus.Overflow,
            map.TryUnproject(new ServerTimestamp(client.ServerEpoch, long.MinValue), out _));
    }

    internal static void Fill(SimulatedClient client, int start, int end, Func<int, (int Up, int Down)> network,
        Func<int, bool>? skip = null)
    {
        for (int i = start; i < end; i++)
        {
            if (skip?.Invoke(i) == true)
                continue;
            var (up, down) = network(i);
            Assert.Equal(SyncSampleStatus.Accepted, client.Estimator.Add(client.Exchange(i, up, down, i % 7)));
        }
    }

    internal sealed class SimulatedClient
    {
        private LocalTimestamp now;
        private decimal pivot;
        private decimal clientAtPivot;

        internal SimulatedClient(ServerClockEpoch serverEpoch, int offsetMs, int ppm = 0, long serverOrigin = 0,
            ClockSyncAssumptions? assumptions = null)
        {
            ServerOrigin = serverOrigin;
            ServerEpoch = serverEpoch;
            Rate = 1 + ppm / 1_000_000m;
            clientAtPivot = (decimal)serverOrigin - offsetMs * 1_000_000m;
            Estimator = new(Epoch, serverEpoch, () => now, assumptions ?? new());
        }

        internal SyncEstimator Estimator { get; }
        internal ClientClockEpoch Epoch { get; private set; } = new(Guid.NewGuid());
        internal ServerClockEpoch ServerEpoch { get; private set; }
        internal decimal Rate { get; private set; }
        internal long ServerOrigin { get; }
        internal Func<decimal, decimal>? ClockPerturbation { get; init; }

        internal LocalTimestamp At(decimal trueNanoseconds) =>
            new(Epoch, (long)Math.Round(clientAtPivot + (trueNanoseconds - pivot) / Rate +
                (ClockPerturbation?.Invoke(trueNanoseconds) ?? 0)));

        internal SyncSample Exchange(int second, int upMs, int downMs, int processingMs = 0)
        {
            long t1 = second * 1_000_000_000L;
            long t2 = t1 + upMs * 1_000_000L;
            long t3 = t2 + processingMs * 1_000_000L;
            now = At(t3 + downMs * 1_000_000L);
            return new((ulong)second, At(t1), new(ServerEpoch, ServerOrigin + t2),
                new(ServerEpoch, ServerOrigin + t3), now);
        }

        internal ClockMap GetMap()
        {
            Assert.Equal(ClockSyncStatus.Ready, Estimator.GetMap(out var map));
            return Assert.IsType<ClockMap>(map);
        }

        internal void AdvanceTo(int second) => now = At(second * 1_000_000_000L);

        internal void Restart(ServerClockEpoch epoch)
        {
            ServerEpoch = epoch;
            Estimator.Reset(Epoch, epoch);
        }

        internal void ChangeClientEpoch()
        {
            Epoch = new(Guid.NewGuid());
            now = now with { Epoch = Epoch };
        }

        internal void ChangeMappingAt(int second, long serverOffsetChange, int ppm)
        {
            decimal time = second * 1_000_000_000L;
            clientAtPivot = At(time).Nanoseconds - serverOffsetChange;
            pivot = time;
            Rate = 1 + ppm / 1_000_000m;
        }
    }
}
