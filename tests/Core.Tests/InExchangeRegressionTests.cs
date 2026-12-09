using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class InExchangeRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AstraCounterexampleBlocksTheMapInEitherOrder(bool first)
    {
        var history = new ExchangeHistory();
        var regressed = history.SampleMs(0, 100, 99, 10);
        if (first)
            history.Now = regressed.T4;
        var detected = first ? history.Estimator.Add(regressed) : SyncSampleStatus.Accepted;
        for (int t = 1000; t <= 12000; t += 1000)
        {
            var sample = history.SampleMs(t, t, t, t);
            history.Now = sample.T4;
            Assert.Equal(first ? SyncSampleStatus.ClockRegression : SyncSampleStatus.Accepted,
                history.Estimator.Add(sample));
        }
        if (!first)
        {
            history.Ready();
            detected = history.Estimator.Add(regressed);
        }

        var status = history.Estimator.GetMap(out var map);
        Assert.True(detected == SyncSampleStatus.ClockRegression &&
            status == ClockSyncStatus.ClockRegression && map is null,
            $"Add = {detected}, GetMap = {status}");
    }

    [Fact]
    public void DelayedMonotonicExchangePreservesTheReadyMap()
    {
        var history = new ExchangeHistory();
        var delayed = history.SampleMs(0, 100, 101, 10);
        history.WarmUp();
        var map = history.Ready();
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(delayed));
        Assert.Same(map, history.Ready());
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 2, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public void ExpiredRegressionBlocksTheMapInEveryPermutation(int first, int second, int third)
    {
        var history = new ExchangeHistory();
        SyncSample[] samples =
        [
            history.SampleMs(1000, 1000, 1000, 1000),
            history.SampleMs(2000, 2100, 2099, 2010),
            history.SampleMs(3000, 3000, 3000, 3000),
        ];
        history.Now = new(history.Client, 63_000_000_000);
        bool blocked = false;
        foreach (int index in new[] { first, second, third })
        {
            var status = history.Estimator.Add(samples[index]);
            blocked |= index == 1;
            if (blocked)
                Assert.Equal(SyncSampleStatus.ClockRegression, status);
        }
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out var map));
        Assert.Null(map);
    }

    [Fact]
    public void InvalidOrRepeatedResponsesDoNotProveRegression()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        var map = history.Ready();
        var regressed = history.SampleMs(13000, 13100, 13099, 13010);

        Assert.Equal(SyncSampleStatus.EpochMismatch, history.Estimator.Add(regressed with
        {
            T3 = new(new(Guid.NewGuid()), regressed.T3.Nanoseconds),
        }));
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered,
            history.Estimator.Add(regressed with { Sequence = 12 }));
        Assert.Equal(SyncSampleStatus.InvalidTimestamps, history.Estimator.Add(regressed));
        Assert.Same(map, history.Ready());

        var corrected = new ServerTimestamp(history.Server, 13_005_000_000);
        history.Accept(regressed with { T2 = corrected, T3 = corrected });
        history.Ready();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClientSendRegressionIsDetectedInEitherOrder(bool firstSequenceFirst)
    {
        var history = new ExchangeHistory();
        var earlierSend = history.SampleMs(1000, 1000, 1000, 1000);
        var laterSend = history.SampleMs(999, 999, 999, 1000);
        history.Now = earlierSend.T4;
        history.Accept(firstSequenceFirst ? earlierSend : laterSend, queued: true);
        Assert.Equal(SyncSampleStatus.ClockRegression,
            history.Estimator.Add(firstSequenceFirst ? laterSend : earlierSend));
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out var map));
        Assert.Null(map);
    }

    [Fact]
    public void CurrentSequenceRegressionRequiresAnAllowedReset()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.Ready();
        var regressed = history.SampleMs(13000, 13100, 13099, 13010);
        history.Now = regressed.T4;
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(regressed));
        Assert.Equal(SyncSampleStatus.ClockRegression,
            history.Estimator.Add(history.SampleMs(13010, 13200, 13200, 13010)));
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(new(Guid.NewGuid()), history.Server));
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out var blocked));
        Assert.Null(blocked);

        var newServer = new ServerClockEpoch(Guid.NewGuid());
        history.Estimator.Reset(history.Client, newServer);
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        for (int t = 14000; t <= 25000; t += 1000)
        {
            var sample = history.SampleMs(t, t, t, t);
            history.Accept(sample with { T2 = new(newServer, sample.T2.Nanoseconds),
                T3 = new(newServer, sample.T3.Nanoseconds) });
        }
        Assert.Equal(newServer, history.Ready().ServerEpoch);
    }
}
