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
    }
}
