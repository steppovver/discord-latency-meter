using Xunit;
using static DelayMeasure.Core.Tests.ClockSyncTests;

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
