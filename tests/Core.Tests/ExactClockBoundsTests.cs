using System.Numerics;
using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class ExactClockBoundsTests
{
    private const long Second = 1_000_000_000;

    public static IEnumerable<TheoryDataRow<int, int, int>> Histories()
    {
        for (int origin = 0; origin < 3; origin++)
        foreach (int ppm in new[] { -500, -1, 150, 500 })
        for (int route = 0; route < 4; route++)
            yield return new(origin, ppm, route);
    }

    [Theory]
    [MemberData(nameof(Histories))]
    public void DirectAndInverseBoundsEqualTheIndependentExactExtrema(int origin, int ppm, int route)
    {
        (long clientOrigin, long serverOrigin) = origin switch
        {
            0 => (0, -5_000_000_000_000L),
            1 => (long.MinValue + Second, long.MaxValue - 30 * Second),
            _ => (long.MaxValue - 30 * Second, long.MinValue + Second),
        };
        (long up, long down) = route switch
        {
            0 => (0, 0), 1 => (41_000_000, 0), 2 => (0, 41_000_000), _ => (7_000_000, 34_000_000),
        };
        long ServerAt(long elapsed) => serverOrigin + elapsed + elapsed * ppm / 1_000_000;
        var history = new ExchangeHistory();
        var samples = new List<SyncSample>();
        for (int i = 0; i <= 20; i++)
        {
            long t = i * Second;
            long processing = i % 3 * 1_000_000;
            var sample = history.Sample(clientOrigin + t, ServerAt(t + up), ServerAt(t + up + processing),
                clientOrigin + t + up + processing + down);
            samples.Add(sample);
            history.Accept(sample);
        }

        var map = history.Ready();
        var exact = FindVertices(samples);
        Assert.NotEmpty(exact);
        Assert.InRange((decimal)ppm, map.MinimumDriftPpm, map.MaximumDriftPpm);
        for (int i = 1; i < 20; i++)
        {
            long elapsed = i * Second + 100_000_000;
            long local = clientOrigin + elapsed;
            long server = ServerAt(elapsed);
            CheckDirect(map, exact, local, server);
            CheckInverse(map, exact, server, local);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void NearlyParallelConstraintsDistinguishEmptyPointAndThinRegion(int delta)
    {
        var history = new ExchangeHistory();
        var samples = new List<SyncSample>();
        const long start = -6 * Second;
        const long end = 6 * Second;
        // The zero-duration exchanges are at opposite edges of epsilon. At delta=0
        // the first and last strips touch at +500 ppm with zero feasible area.
        Append(start, start - 2);
        for (long t = start + Second; t < end; t += Second)
            Append(t, t + (t - start) / 2000);
        var last = history.Sample(end, end + (end - start) / 2000 + 2 + delta,
            end + (end - start) / 2000 + 2 + delta, end);
        samples.Add(last);
        history.Now = last.T4;
        var exact = FindVertices(samples);
        if (delta > 0)
        {
            Assert.Empty(exact);
            Assert.Equal(SyncSampleStatus.Inconsistent, history.Estimator.Add(last));
            Assert.Equal(ClockSyncStatus.WarmingUp, history.Estimator.GetMap(out _));
            return;
        }

        Assert.NotEmpty(exact);
        Assert.Equal(SyncSampleStatus.Accepted, history.Estimator.Add(last));
        var map = history.Ready();
        if (delta == 0)
        {
            Assert.Equal(500m, map.MinimumDriftPpm);
            Assert.Equal(500m, map.MaximumDriftPpm);
        }
        else
        {
            Assert.True(map.MinimumDriftPpm < 500m);
            Assert.Equal(500m, map.MaximumDriftPpm);
        }
        const long local = -3_123_456_789;
        CheckDirect(map, exact, local);
        CheckInverse(map, exact, local + 1_000_000);

        void Append(long t, long s)
        {
            var sample = history.Sample(t, s, s, t);
            samples.Add(sample);
            history.Accept(sample);
        }
    }

    [Fact]
    public void SubDecimalRelativeRateAndUnrepresentableProjections()
    {
        var narrow = new ExchangeHistory(assumptions: new() { MaximumDriftPpm = 0.0000000000000000000000000001m });
        for (long t = -6 * Second; t <= 6 * Second; t += Second)
            narrow.Accept(t, t, t, t);
        var narrowMap = narrow.Ready();
        Assert.Equal(-narrowMap.Assumptions.MaximumDriftPpm, narrowMap.MinimumDriftPpm);
        Assert.Equal(narrowMap.Assumptions.MaximumDriftPpm, narrowMap.MaximumDriftPpm);
        Assert.Equal(ClockProjectionStatus.Success, narrowMap.TryProject(new(narrow.Client, 0), out var zero));
        Assert.Equal(-2, zero.Lower.Nanoseconds);
        Assert.Equal(2, zero.Upper.Nanoseconds);

        // Exact arithmetic survives the profile's slack sum and the inverse with
        // denominator close to zero. Both output intervals exceed signed nanoseconds.
        var wide = new ExchangeHistory(assumptions: new()
        {
            MaximumDriftPpm = 999999.9999999999999999999999m,
            StampAcquisitionNanoseconds = long.MaxValue,
            NonAffineNanoseconds = long.MaxValue,
        });
        for (long t = 0; t <= 12 * Second; t += Second)
            wide.Accept(t, t, t, t);
        var wideMap = wide.Ready();
        Assert.Equal(ClockProjectionStatus.Overflow, wideMap.TryProject(new(wide.Client, Second), out var direct));
        Assert.Equal(default, direct);
        Assert.Equal(ClockProjectionStatus.Overflow,
            wideMap.TryUnproject(new ServerTimestamp(wide.Server, Second), out var inverse));
        Assert.Equal(default, inverse);
    }

    private static void CheckDirect(ClockMap map, List<Vertex> vertices, long local, long? truth = null)
    {
        Assert.Equal(ClockProjectionStatus.Success, map.TryProject(new(map.ClientEpoch, local), out var actual));
        var expected = vertices.Select(v => (Numerator: v.A * local + v.B, Divisor: v.D));
        Assert.Equal(expected.Min(v => Floor(v.Numerator, v.Divisor)), actual.Lower.Nanoseconds);
        Assert.Equal(expected.Max(v => -Floor(-v.Numerator, v.Divisor)), actual.Upper.Nanoseconds);
        Assert.InRange(actual.Estimate.Nanoseconds, actual.Lower.Nanoseconds, actual.Upper.Nanoseconds);
        if (truth.HasValue)
            Assert.InRange(truth.Value, actual.Lower.Nanoseconds, actual.Upper.Nanoseconds);
    }

    private static void CheckInverse(ClockMap map, List<Vertex> vertices, long server, long? truth = null)
    {
        const int before = 19;
        const int after = 43;
        ServerTimeProjection input = new(new(map.ServerEpoch, server), new(map.ServerEpoch, server - before),
            new(map.ServerEpoch, server + after));
        Assert.Equal(ClockProjectionStatus.Success, map.TryUnproject(input, out var actual));
        Assert.Equal(vertices.Min(v => Floor((server - before) * v.D - v.B, v.A)), actual.Lower.Nanoseconds);
        Assert.Equal(vertices.Max(v => -Floor(v.B - (server + after) * v.D, v.A)), actual.Upper.Nanoseconds);
        Assert.InRange(actual.Estimate.Nanoseconds, actual.Lower.Nanoseconds, actual.Upper.Nanoseconds);
        if (truth.HasValue)
            Assert.InRange(truth.Value, actual.Lower.Nanoseconds, actual.Upper.Nanoseconds);
    }

    // Independent audit oracle: enumerate intersections of absolute-coordinate
    // boundary lines via Cramer's rule, then test every inequality. No clipping.
    private static List<Vertex> FindVertices(List<SyncSample> samples)
    {
        List<HalfPlane> planes = [new(2000, 0, 2001), new(-2000, 0, -1999)];
        foreach (var sample in samples)
        {
            planes.Add(new(sample.T1.Nanoseconds, 1, (BigInteger)sample.T2.Nanoseconds + 2));
            planes.Add(new(-(BigInteger)sample.T4.Nanoseconds, -1, 2 - (BigInteger)sample.T3.Nanoseconds));
        }
        var vertices = new List<Vertex>();
        for (int i = 0; i < planes.Count; i++)
        for (int j = i + 1; j < planes.Count; j++)
        {
            var (a, b, c) = planes[i];
            var (u, v, w) = planes[j];
            BigInteger det = a * v - b * u;
            if (det.IsZero)
                continue;
            BigInteger rate = (c * v - b * w) * det.Sign;
            BigInteger intercept = (a * w - c * u) * det.Sign;
            BigInteger divisor = BigInteger.Abs(det);
            if (planes.All(p => p.A * rate + p.B * intercept <= p.C * divisor))
                vertices.Add(new(rate, intercept, divisor));
        }
        return vertices;
    }

    private static long Floor(BigInteger numerator, BigInteger denominator)
    {
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        return (long)(remainder.Sign < 0 ? quotient - 1 : quotient);
    }

    private readonly record struct HalfPlane(BigInteger A, BigInteger B, BigInteger C);
    private readonly record struct Vertex(BigInteger A, BigInteger B, BigInteger D);
}
