using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class ExpiredExchangeRegressionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ReorderedExchangeStillProvesServerRegression(bool reorderReceipt, bool witnessArrivesLast)
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        var witness = history.SampleMs(0, 61000, 61000, 61000) with { Sequence = 1 };
        var intervening = reorderReceipt
            ? history.SampleMs(61100, 61500, 61500, 62000) with { Sequence = 2 }
            : history.SampleMs(61500, 61500, 61500, 61800) with { Sequence = 3 };
        var regressed = reorderReceipt
            ? history.SampleMs(61200, 60900, 60900, 61800) with { Sequence = 3 }
            : history.SampleMs(61200, 60900, 60900, 62000) with { Sequence = 2 };
        if (!witnessArrivesLast)
            Assert.Equal(SyncSampleStatus.OutsideWindow, history.Estimator.Add(witness));
        Assert.Equal(SyncSampleStatus.Accepted, history.Estimator.Add(intervening));
        var detected = history.Estimator.Add(regressed);
        if (witnessArrivesLast)
            detected = history.Estimator.Add(witness);

        for (int t = 63000; t <= 74000; t += 1000)
        {
            var sample = history.SampleMs(t, t, t, t);
            history.Now = sample.T4;
            history.Estimator.Add(sample);
        }
        var mapStatus = history.Estimator.GetMap(out var map);
        Assert.True(detected == SyncSampleStatus.ClockRegression &&
            mapStatus == ClockSyncStatus.ClockRegression && map is null,
            $"Add = {detected}, GetMap = {mapStatus}");

        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        var newServer = new ServerClockEpoch(Guid.NewGuid());
        history.Estimator.Reset(history.Client, newServer);
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        for (int t = 75000; t <= 86000; t += 1000)
        {
            long clientTime = t * 1_000_000L;
            long serverTime = (t - 74000) * 1_000_000L;
            history.Accept(new((ulong)(t / 1000 - 74), new(history.Client, clientTime),
                new(newServer, serverTime), new(newServer, serverTime), new(history.Client, clientTime)));
        }
        Assert.Equal(newServer, history.Ready().ServerEpoch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameReorderingWithMonotonicServerTimestampsKeepsWorking(bool reorderReceipt)
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        var witness = history.SampleMs(0, 61000, 61000, 61000) with { Sequence = 1 };
        var intervening = reorderReceipt
            ? history.SampleMs(61100, 61500, 61500, 62000) with { Sequence = 2 }
            : history.SampleMs(61500, 61500, 61500, 61800) with { Sequence = 3 };
        var queued = reorderReceipt
            ? history.SampleMs(61200, 61600, 61600, 61800) with { Sequence = 3 }
            : history.SampleMs(61200, 61300, 61300, 62000) with { Sequence = 2 };
        Assert.Equal(SyncSampleStatus.OutsideWindow, history.Estimator.Add(witness));
        history.Accept(intervening, queued: true);
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(queued));
        for (int t = 63000; t <= 73000; t += 1000)
            history.Accept(history.SampleMs(t, t, t, t) with { Sequence = (ulong)(t / 1000) });
        Assert.Equal(12, history.Ready().Statistics.SampleCount);
    }

    [Theory]
    [InlineData(61999)]
    [InlineData(62000)]
    public void OverlapOrTouchingClientTimestampsDoNotProveServerRegression(int sendMs)
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 63_000_000_000);
        var witness = history.SampleMs(0, 62600, 62600, 62000);
        var queued = history.SampleMs(sendMs, 62500, 62500, 63000);
        history.Accept(queued, queued: true);
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(witness));
        for (int t = 64000; t <= 74000; t += 1000)
            history.AcceptMs(t, t, t, t);
        Assert.Equal(12, history.Ready().Statistics.SampleCount);
    }

    [Fact]
    public void ReorderedExchangeCanWitnessRegressionInALaterAdd()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        var witness = history.SampleMs(0, 61000, 61000, 61000);
        history.Accept(history.SampleMs(60000, 60000, 60000, 62000), queued: true);
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(witness));
        Assert.Equal(SyncSampleStatus.ClockRegression,
            history.Estimator.Add(history.SampleMs(61200, 60900, 60900, 62000)));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("impossible round trip")]
    [InlineData("mixed epochs")]
    public void UnconfirmedExchangeCannotProveServerRegression(string reason)
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        var witness = history.SampleMs(0, 61000, 61000, 61000);
        Assert.Equal(SyncSampleStatus.OutsideWindow, history.Estimator.Add(witness));
        var sample = history.SampleMs(61200, 60900, 60900, 62000);
        var (unconfirmed, expected) = reason switch
        {
            "duplicate" => (sample with { Sequence = witness.Sequence }, SyncSampleStatus.DuplicateOrReordered),
            "impossible round trip" => (sample with { T3 = new(history.Server, 62_000_000_000) },
                SyncSampleStatus.InvalidTimestamps),
            _ => (sample with { T3 = new(new(Guid.NewGuid()), sample.T3.Nanoseconds) },
                SyncSampleStatus.EpochMismatch),
        };
        Assert.Equal(expected, history.Estimator.Add(unconfirmed));
        for (int t = 63000; t <= 74000; t += 1000)
            history.AcceptMs(t, t, t, t);
        Assert.Equal(12, history.Ready().Statistics.SampleCount);
    }

    [Fact]
    public void FullCausalHistoryBlocksReadinessWithoutEvictingEvidence()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        for (int i = 0; i < 4096 - 12; i++)
        {
            Assert.Equal(SyncSampleStatus.OutsideWindow,
                history.Estimator.Add(history.SampleMs(0, 61000, 61000, 61000)));
        }
        for (int t = 63000; t <= 74000; t += 1000)
            history.AcceptMs(t, t, t, t);
        history.Ready();
        var next = history.SampleMs(75000, 75000, 75000, 75000);
        history.Now = next.T4;
        Assert.Equal(SyncSampleStatus.CausalHistoryFull, history.Estimator.Add(next));
        Assert.Equal(ClockSyncStatus.CausalHistoryFull, history.Estimator.GetMap(out var map));
        Assert.Null(map);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        var newClient = new ClientClockEpoch(Guid.NewGuid());
        history.Now = new(newClient, 0);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(newClient, history.Server));
        history.Now = next.T4;
        history.Estimator.Reset(history.Client, new(Guid.NewGuid()));
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
    }

    [Fact]
    public void ExpiredConfirmedExchangeStillWitnessesServerRegression()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 61_000_000_000);
        Assert.Equal(SyncSampleStatus.OutsideWindow,
            history.Estimator.Add(history.SampleMs(0, 100000, 100000, 0)));

        var first = history.Estimator.Add(history.SampleMs(61000, 61000, 61000, 61000));
        for (int t = 62000; t <= 72000; t += 1000)
        {
            var sample = history.SampleMs(t, t, t, t);
            history.Now = sample.T4;
            history.Estimator.Add(sample);
        }
        var status = history.Estimator.GetMap(out var map);
        Assert.True(first == SyncSampleStatus.ClockRegression &&
            status == ClockSyncStatus.ClockRegression && map is null,
            $"First fresh exchange = {first}, final map status = {status}");
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(new(Guid.NewGuid()), history.Server));
        history.Estimator.Reset(history.Client, new(Guid.NewGuid()));
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
    }

    [Fact]
    public void ExpiredOverlapCanReorderServerEventsWithoutEnteringTheFit()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 62_000_000_000);
        Assert.Equal(SyncSampleStatus.OutsideWindow,
            history.Estimator.Add(history.SampleMs(0, 61000, 61001, 62000)));

        history.AcceptMs(60000, 60001, 60002, 62001);
        for (int t = 63000; t <= 73000; t += 1000)
            history.AcceptMs(t, t, t, t);

        Assert.Equal(12, history.Ready().Statistics.SampleCount);
    }

    [Fact]
    public void EarlierCompletedExchangeStillProvesRegressionDuringAnOverlap()
    {
        var history = new ExchangeHistory();
        history.Now = new(history.Client, 61_000_000_000);
        Assert.Equal(SyncSampleStatus.OutsideWindow,
            history.Estimator.Add(history.SampleMs(0, 61000, 61000, 61000)));
        history.AcceptMs(60000, 60500, 60500, 63000);

        var regressed = history.SampleMs(62000, 60900, 60900, 64000);
        history.Now = regressed.T4;
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(regressed));
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out var map));
        Assert.Null(map);
    }

    [Fact]
    public void LateOlderResponseDoesNotRegressTheServerClock()
    {
        var history = new ExchangeHistory();
        var late = history.SampleMs(0, 100, 100, 62001);
        history.Now = late.T4;
        Assert.Equal(SyncSampleStatus.OutsideWindow,
            history.Estimator.Add(history.SampleMs(1000, 61000, 61000, 62000)));
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(late));

        for (int t = 63000; t <= 74000; t += 1000)
            history.AcceptMs(t, t, t, t);

        Assert.Equal(12, history.Ready().Statistics.SampleCount);
    }

    [Fact]
    public void ReorderedReceiptsOfOverlappingRequestsKeepTheLock()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.AcceptMs(13000, 13010, 13010, 14000);
        var map = history.Ready();

        var queued = history.SampleMs(13100, 13110, 13110, 13200);
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(queued));
        Assert.Same(map, history.Ready());
    }
}
