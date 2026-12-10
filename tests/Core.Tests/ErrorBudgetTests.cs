using Xunit;
using static DelayMeasure.Core.Tests.ClockSyncTests;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class ErrorBudgetTests
{
    [Theory]
    [InlineData(5, 35, -15)]
    [InlineData(35, 5, 15)]
    public void ConstantAsymmetryCausesBiasEvenWithZeroStatisticalScatter(int up, int down, int biasMs)
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 100);
        Fill(client, 0, 40, _ => (up, down));
        var map = client.GetMap();
        const long truth = 20_000_000_000;
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(client.At(truth), out var p));
        Assert.Equal(truth + biasMs * 1_000_000L, p.Estimate.Nanoseconds);
        Assert.Equal(0m, map.Statistics.MidpointResidualMadNanoseconds);
        Assert.Equal(40_000_000m, map.Statistics.MedianRttNanoseconds);
        Assert.True(p.Upper.Nanoseconds - p.Lower.Nanoseconds >= 40_000_000);
        Assert.InRange(truth, p.Lower.Nanoseconds, p.Upper.Nanoseconds);
    }

    [Theory]
    [InlineData(false, 150)]
    [InlineData(true, 180)]
    public void IndependentClientsMeasure150MillisecondsAndPropagateBothUncertainties(bool asymmetric, int expectedMs)
    {
        var server = new ServerClockEpoch(Guid.NewGuid());
        var a = new SimulatedClient(server, 100, 20);
        var b = new SimulatedClient(server, -250, -50);
        Fill(a, 0, 45, _ => asymmetric ? (5, 35) : (10, 10));
        Fill(b, 0, 45, _ => asymmetric ? (35, 5) : (10, 10));
        const long tA = 24_000_000_000;
        const long tB = tA + 150_000_000;
        var aMap = a.GetMap();
        var bMap = b.GetMap();
        Assert.NotEqual(aMap.ClientEpoch, bMap.ClientEpoch);

        Assert.Equal(ClockProjectionStatus.Success, ClockDelay.TryMeasure(aMap, a.At(tA), bMap, b.At(tB), out var delay));
        Assert.InRange(delay.EstimateNanoseconds, expectedMs * 1_000_000 - 2, expectedMs * 1_000_000 + 2);
        Assert.InRange((Int128)150_000_000, delay.LowerNanoseconds, delay.UpperNanoseconds);
        Assert.True(delay.UpperNanoseconds - delay.LowerNanoseconds >= (asymmetric ? 80_000_000 : 40_000_000));
        Assert.Equal(ClockProjectionStatus.Success,
            ClockDelay.TryMeasure(bMap, b.At(tB), aMap, a.At(tA), out var reverse));
        Assert.Equal(-delay.EstimateNanoseconds, reverse.EstimateNanoseconds);
        Assert.Equal(-delay.UpperNanoseconds, reverse.LowerNanoseconds);

        Assert.Equal(ClockProjectionStatus.Success, aMap.TryProject(a.At(tA), out var aProjected));
        Assert.Equal(ClockProjectionStatus.Success, bMap.TryUnproject(aProjected, out var asSeenByB));
        Assert.Equal(b.Epoch, asSeenByB.Estimate.Epoch);
        Assert.InRange(b.At(tA).Nanoseconds, asSeenByB.Lower.Nanoseconds, asSeenByB.Upper.Nanoseconds);
        Assert.Equal(ClockProjectionStatus.Success,
            bMap.TryUnproject(new ServerTimestamp(server, tB), out var knownServerTime));
        Assert.InRange(b.At(tB).Nanoseconds, knownServerTime.Lower.Nanoseconds, knownServerTime.Upper.Nanoseconds);
    }

    [Fact]
    public void LargeCombinedIntervalRefusesPublicationAndLeavesPerClientDiagnostics()
    {
        var server = new ServerClockEpoch(Guid.NewGuid());
        var a = new SimulatedClient(server, 200);
        var b = new SimulatedClient(server, -200);
        Fill(a, 0, 40, _ => (20, 40));
        Fill(b, 0, 40, _ => (40, 20));
        var aMap = a.GetMap();
        var bMap = b.GetMap();
        Assert.Equal(ClockProjectionStatus.Success, aMap.TryProject(a.At(20_000_000_000), out _));
        Assert.Equal(ClockProjectionStatus.ClockUncertain,
            ClockDelay.TryMeasure(aMap, a.At(20_000_000_000), bMap, b.At(20_150_000_000), out var rejected));
        Assert.Equal(default, rejected);
    }

    [Theory]
    [InlineData(false, ClockProjectionStatus.ClockUncertain, ClockDelayRejection.CombinedWidthExceeded)]
    [InlineData(true, ClockProjectionStatus.Success, ClockDelayRejection.None)]
    public void SameMedianRttAndTwoReadyMapsCanGiveDifferentAlignmentResults(bool tighterExchanges,
        ClockProjectionStatus expected, ClockDelayRejection rejection)
    {
        var a = new ExchangeHistory();
        var b = new ExchangeHistory(a.Server);
        const long aOrigin = 60_000_000_000_000, bOrigin = 3_000_000_000_000;
        const long serverOrigin = 950_000_000_000, truth = 150_000_000;
        for (int i = 0; i <= 30; i++)
        {
            long t = i * 1_000_000_000L;
            bool tight = tighterExchanges && i == 19;
            a.Accept(aOrigin + t, serverOrigin + t + (tight ? 3_000_000 : 20_000_000),
                serverOrigin + t + (tight ? 3_000_000 : 20_000_000), aOrigin + t + (tight ? 8_000_000 : 52_400_000));
            b.Accept(bOrigin + t, serverOrigin + t + (tight ? 4_000_000 : 45_000_000),
                serverOrigin + t + (tight ? 4_000_000 : 45_000_000), bOrigin + t + (tight ? 9_000_000 : 66_800_000));
        }

        var aMap = a.Ready();
        var bMap = b.Ready();
        Assert.Equal(52_400_000m, aMap.Statistics.MedianRttNanoseconds);
        Assert.Equal(66_800_000m, bMap.Statistics.MedianRttNanoseconds);
        const long marker = 20_000_000_000;
        Assert.Equal(ClockProjectionStatus.Success, aMap.TryProject(new(a.Client, aOrigin + marker), out var pA));
        Assert.Equal(ClockProjectionStatus.Success, bMap.TryProject(new(b.Client, bOrigin + marker + truth), out var pB));
        Assert.InRange(serverOrigin + marker, pA.Lower.Nanoseconds, pA.Upper.Nanoseconds);
        Assert.InRange(serverOrigin + marker + truth, pB.Lower.Nanoseconds, pB.Upper.Nanoseconds);

        Assert.Equal(expected, ClockDelay.TryMeasure(pA, pB, out var delay, out var diagnostics));
        Assert.Equal(rejection, diagnostics.Rejection);
        Int128 widthA = (Int128)pA.Upper.Nanoseconds - pA.Lower.Nanoseconds;
        Int128 widthB = (Int128)pB.Upper.Nanoseconds - pB.Lower.Nanoseconds;
        Assert.Equal(widthA + widthB, diagnostics.CombinedWidthNanoseconds);
        if (tighterExchanges)
            Assert.InRange((Int128)truth, delay.LowerNanoseconds, delay.UpperNanoseconds);
        else
        {
            Assert.InRange(widthA, 52_400_000, 52_900_000);
            Assert.InRange(widthB, 66_800_000, 67_300_000);
            Assert.Equal(default, delay);
        }
    }

    [Theory]
    [InlineData(0, ClockProjectionStatus.Success, ClockDelayRejection.None)]
    [InlineData(1, ClockProjectionStatus.ClockUncertain, ClockDelayRejection.CombinedWidthExceeded)]
    public void AlignmentAcceptsExactlyTheWidthLimit(long extraNs, ClockProjectionStatus status, ClockDelayRejection reason)
    {
        var epoch = new ServerClockEpoch(Guid.NewGuid());
        // The server intervals are disjoint, which is ordinary for a positive delay.
        ServerTimeProjection a = new(new(epoch, 100_000_000), new(epoch, 80_000_000), new(epoch, 120_000_000));
        ServerTimeProjection b = new(new(epoch, 250_000_000), new(epoch, 220_000_000), new(epoch, 280_000_000 + extraNs));
        Assert.Equal(status, ClockDelay.TryMeasure(a, b, out _, out var diagnostics));
        Assert.Equal(new ClockDelayDiagnostics(reason, 100_000_000 + extraNs), diagnostics);
    }

    [Fact]
    public void MalformedBoundsAndMixedServerEpochsHaveDistinctDiagnostics()
    {
        var epoch = new ServerClockEpoch(Guid.NewGuid());
        var stamp = new ServerTimestamp(epoch, 100);
        var other = new ServerTimestamp(new(Guid.NewGuid()), 100);
        ServerTimeProjection a = new(stamp, stamp, stamp);
        Assert.Equal(ClockProjectionStatus.ClockUncertain,
            ClockDelay.TryMeasure(a, a with { Lower = new(epoch, 101) }, out _, out var invalid));
        Assert.Equal(new ClockDelayDiagnostics(ClockDelayRejection.InvalidProjectionBounds, null), invalid);
        Assert.Equal(ClockProjectionStatus.EpochMismatch,
            ClockDelay.TryMeasure(a, new(other, other, other), out _, out var mixed));
        Assert.Equal(new ClockDelayDiagnostics(ClockDelayRejection.ServerEpochMismatch, null), mixed);
    }

    [Fact]
    public void ReadyMapDistinguishesMissingBracketsFromDistantAnchors()
    {
        var client = new ExchangeHistory();
        client.AcceptMs(0, 1000, 1000, 15000);
        for (int t = 17000; t <= 28000; t += 1000)
            client.AcceptMs(t, t, t, t);
        var map = client.Ready();
        Assert.Equal(ClockProjectionStatus.Unbracketed, map.TryProject(new(client.Client, 7_000_000_000), out _, out var early));
        Assert.Equal(new ClockAnchorSupport(-500_000_000, 21_000_000_000, 500_000_000), early);
        Assert.Equal(ClockProjectionStatus.ClockUncertain, map.TryProject(new(client.Client, 12_000_000_000), out _, out var gap));
        Assert.Equal(new ClockAnchorSupport(4_500_000_000, 16_000_000_000, 4_500_000_000), gap);
        Assert.Equal(ClockProjectionStatus.EpochMismatch,
            map.TryProject(new(new(Guid.NewGuid()), 12_000_000_000), out _, out var foreign));
        Assert.Null(foreign);
    }

    [Fact]
    public void DeclaredNonAffineAllowanceWidensProjectionRatherThanChangingMeasurement()
    {
        var epoch = new ServerClockEpoch(Guid.NewGuid());
        var profile = new ClockSyncAssumptions { NonAffineNanoseconds = 1_000_000, StampAcquisitionNanoseconds = 500 };
        var a = new SimulatedClient(epoch, 0);
        var b = new SimulatedClient(epoch, 0, assumptions: profile);
        Fill(a, 0, 35, _ => (5, 5));
        Fill(b, 0, 35, _ => (5, 5));
        const long truth = 17_000_000_000;
        Assert.Equal(ClockProjectionStatus.Success, a.GetMap().TryProject(a.At(truth), out var ideal));
        Assert.Equal(ClockProjectionStatus.Success, b.GetMap().TryProject(b.At(truth) with
        {
            Nanoseconds = truth + 1_000_000,
        }, out var allowed));
        Assert.InRange(truth, allowed.Lower.Nanoseconds, allowed.Upper.Nanoseconds);
        Assert.True(allowed.Upper.Nanoseconds - allowed.Lower.Nanoseconds >
            ideal.Upper.Nanoseconds - ideal.Lower.Nanoseconds + 2_000_000);
    }

    [Fact]
    public void ConditionalIntervalCoversBoundedClockRateChangesDuringSampling()
    {
        var client = new SimulatedClient(new(Guid.NewGuid()), 100, 20,
            assumptions: new ClockSyncAssumptions { NonAffineNanoseconds = 800_100 })
        {
            // A continuous triangular deviation with slopes of +80 and -80 ppm.
            ClockPerturbation = time =>
            {
                decimal phase = time % 20_000_000_000m;
                return Math.Min(phase, 20_000_000_000m - phase) * 80 / 1_000_000;
            },
        };
        Fill(client, 0, 55, _ => (1, 1));
        var map = client.GetMap();
        for (long truth = 1_250_000_000; truth < 53_000_000_000; truth += 250_000_000)
        {
            Assert.Equal(ClockProjectionStatus.Success, map.TryProject(client.At(truth), out var projection));
            Assert.InRange(truth, projection.Lower.Nanoseconds, projection.Upper.Nanoseconds);
        }
    }
}
