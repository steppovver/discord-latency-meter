using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class SyncResetTests
{
    [Fact]
    public void SameEpochResetCannotHideAstraServerRegression()
    {
        var history = new ExchangeHistory();
        history.AcceptMs(0, 100, 100, 0);
        var reset = Record.Exception(() => history.Estimator.Reset(history.Client, history.Server));
        var regressed = history.SampleMs(1, 0, 0, 1);
        history.Now = regressed.T4;
        var first = history.Estimator.Add(regressed);
        for (int t = 1001; t <= 11001; t += 1000)
        {
            var sample = history.SampleMs(t, t - 1, t - 1, t);
            history.Now = sample.T4;
            history.Estimator.Add(sample);
        }

        var status = history.Estimator.GetMap(out var map);
        Assert.True(reset is ArgumentException && first == SyncSampleStatus.ClockRegression &&
            status == ClockSyncStatus.ClockRegression && map is null,
            $"Reset = {reset?.GetType().Name ?? "allowed"}, Add = {first}, GetMap = {status}");
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out _));
    }

    [Fact]
    public void SameEpochResetLeavesReadyMapAndDuplicateHistoryIntact()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        var map = history.Ready();
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        Assert.Same(map, history.Ready());
        var duplicate = history.SampleMs(0, 5, 5, 10) with { Sequence = 0 };
        Assert.Equal(SyncSampleStatus.DuplicateOrReordered, history.Estimator.Add(duplicate));
        Assert.Same(map, history.Ready());
    }

    [Fact]
    public void ClientRestartPreservesEarlierServerWitnessAndCannotClearRegression()
    {
        var history = new ExchangeHistory();
        history.AcceptMs(0, 100, 100, 0);
        var client = new ClientClockEpoch(Guid.NewGuid());
        history.Now = new(client, 0);
        history.Estimator.Reset(client, history.Server);
        history.Now = new(client, 1_000_000);
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(new(0, history.Now,
            new(history.Server, 0), new(history.Server, 0), history.Now)));
        var anotherClient = new ClientClockEpoch(Guid.NewGuid());
        var beforeReset = history.Now;
        history.Now = new(anotherClient, 0);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(anotherClient, history.Server));
        history.Now = beforeReset;
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out var blocked));
        Assert.Null(blocked);

        var server = new ServerClockEpoch(Guid.NewGuid());
        history.Estimator.Reset(client, server);
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        WarmUp(history, client, server);
        Assert.Equal(server, history.Ready().ServerEpoch);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(client, history.Server));
        Assert.Equal(server, history.Ready().ServerEpoch);
    }

    [Fact]
    public void ClientRestartWithVerifiedBoundaryAllowsNewSequenceAndWarmup()
    {
        var history = new ExchangeHistory();
        history.AcceptMs(1000, 2000, 2000, 1000);
        var client = new ClientClockEpoch(Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(client, history.Server));

        history.Now = new(client, 1_000_000);
        history.Estimator.Reset(client, history.Server);
        Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
        WarmUp(history, client, history.Server);
        Assert.Equal(client, history.Ready().ClientEpoch);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1_000_000L)]
    public void RequestAtOrBeforeClientResetCannotEstablishCausalOrder(long send)
    {
        var history = new ExchangeHistory();
        history.AcceptMs(0, 100, 100, 0);
        var client = new ClientClockEpoch(Guid.NewGuid());
        history.Now = new(client, 1_000_000);
        history.Estimator.Reset(client, history.Server);
        var sample = new SyncSample(0, new(client, send), new(history.Server, 0), new(history.Server, 0),
            history.Now);
        Assert.Equal(SyncSampleStatus.CausalOrderUnknown, history.Estimator.Add(sample));
        Assert.Equal(ClockSyncStatus.CausalOrderUnknown, history.Estimator.GetMap(out var map));
        Assert.Null(map);
        var anotherClient = new ClientClockEpoch(Guid.NewGuid());
        history.Now = new(anotherClient, 0);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(anotherClient, history.Server));
    }

    [Fact]
    public void ResynchronizationAfterStaleMapPreservesServerWitness()
    {
        var history = new ExchangeHistory();
        history.WarmUp();
        history.AcceptMs(14000, 14005, 14005, 14010);
        var map = history.Ready();
        history.AcceptMs(15000, 15005, 15005, 15010);
        Assert.NotSame(map, history.Ready());

        history.Now = new(history.Client, 80_000_000_000);
        Assert.Equal(ClockSyncStatus.Stale, history.Estimator.GetMap(out _));
        var sample = history.SampleMs(80000, 15004, 15004, 80000);
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(sample));
        Assert.Equal(ClockSyncStatus.ClockRegression, history.Estimator.GetMap(out _));
    }

    private static void WarmUp(ExchangeHistory history, ClientClockEpoch client, ServerClockEpoch server)
    {
        for (int i = 0; i < 12; i++)
        {
            history.Now = new(client, 2_000_000 + i * 1_000_000_000L);
            var stamp = new ServerTimestamp(server, 2_002_000_000 + i * 1_000_000_000L);
            history.Accept(new((ulong)i, history.Now, stamp, stamp, history.Now));
        }
    }
}
