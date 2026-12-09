using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class ExpiredExchangeRegressionTests
{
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
