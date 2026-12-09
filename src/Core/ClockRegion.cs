using System.Numerics;

namespace DelayMeasure.Core;

internal readonly record struct ClockVertex(ClockFraction Rate, ClockFraction ServerAtOrigin)
{
    internal ClockFraction DriftPpm => (Rate - 1) * ClockMap.PpmScale;
}

/// <summary>Exact convex set of affine maps in relative rate and centred server nanoseconds.</summary>
internal sealed class ClockRegion(long clientOrigin, long serverOrigin, ClockVertex[] vertices)
{
    internal ClockVertex[] Vertices { get; } = vertices;

    internal static ClockFraction Rate(decimal ppm) => 1 + ClockFraction.FromDecimal(ppm) / ClockMap.PpmScale;

    internal static bool IsExchangeFeasible(SyncSample sample, ClockSyncAssumptions assumptions) =>
        (Rate(assumptions.MaximumDriftPpm) * ((BigInteger)sample.T4.Nanoseconds - sample.T1.Nanoseconds))
        .CompareTo((BigInteger)sample.T3.Nanoseconds - sample.T2.Nanoseconds - 2 * assumptions.ConstraintSlack) >= 0;

    internal static ClockRegion? Fit(IReadOnlyList<SyncSample> samples, ClockSyncAssumptions assumptions)
    {
        var first = samples[0];
        long c0 = first.T1.Nanoseconds;
        long s0 = first.T2.Nanoseconds;
        var minRate = Rate(-assumptions.MaximumDriftPpm);
        var maxRate = Rate(assumptions.MaximumDriftPpm);
        BigInteger slack = assumptions.ConstraintSlack;
        // The first send is at c0, and its receive is at or after c0.
        ClockFraction lower = (ClockFraction)((BigInteger)first.T3.Nanoseconds - s0) - slack -
            maxRate * ((BigInteger)first.T4.Nanoseconds - c0);
        int height = lower.CompareTo(slack);
        if (height > 0)
            return null;

        List<ClockVertex> polygon = [new(minRate, lower), new(maxRate, lower)];
        if (height < 0)
            polygon.AddRange([new(maxRate, slack), new(minRate, slack)]);
        foreach (var sample in samples)
        {
            BigInteger send = (BigInteger)sample.T1.Nanoseconds - c0;
            BigInteger receive = (BigInteger)sample.T4.Nanoseconds - c0;
            BigInteger upperBound = (BigInteger)sample.T2.Nanoseconds - s0 + slack;
            BigInteger lowerBound = (BigInteger)sample.T3.Nanoseconds - s0 - slack;
            polygon = Clip(polygon, v => v.ServerAtOrigin + v.Rate * send - upperBound);
            polygon = Clip(polygon, v => (ClockFraction)lowerBound - v.ServerAtOrigin - v.Rate * receive);
            if (polygon.Count == 0)
                return null;
        }
        return new(c0, s0, [.. polygon]);
    }

    internal ClockVertex SelectPoint(IReadOnlyList<SyncSample> samples, IReadOnlyList<SyncSample> selected,
        decimal preferredDrift, ClockSyncAssumptions assumptions)
    {
        var rate = Rate(preferredDrift).Clamp(Vertices.Min(v => v.Rate), Vertices.Max(v => v.Rate));
        var offsets = selected.Select(s => ClockFraction.FromDecimal(s.ServerMidpoint - serverOrigin) -
            rate * ClockFraction.FromDecimal(s.ClientMidpoint - clientOrigin)).Order().ToArray();
        var wanted = (offsets[(offsets.Length - 1) / 2] + offsets[offsets.Length / 2]) / 2;
        var slack = assumptions.ConstraintSlack;
        var lower = samples.Max(s => (ClockFraction)((BigInteger)s.T3.Nanoseconds - serverOrigin - slack) -
            rate * ((BigInteger)s.T4.Nanoseconds - clientOrigin));
        var upper = samples.Min(s => (ClockFraction)((BigInteger)s.T2.Nanoseconds - serverOrigin + slack) -
            rate * ((BigInteger)s.T1.Nanoseconds - clientOrigin));
        return new(rate, wanted.Clamp(lower, upper));
    }

    internal ClockFraction Project(ClockVertex v, ClockFraction clientNs) =>
        serverOrigin + v.ServerAtOrigin + v.Rate * (clientNs - clientOrigin);

    internal ClockFraction Unproject(ClockVertex v, ClockFraction serverNs) =>
        clientOrigin + (serverNs - serverOrigin - v.ServerAtOrigin) / v.Rate;

    private static List<ClockVertex> Clip(List<ClockVertex> polygon, Func<ClockVertex, ClockFraction> violation)
    {
        if (polygon.Count == 0)
            return polygon;
        var result = new List<ClockVertex>(polygon.Count + 1);
        ClockVertex previous = polygon[^1];
        var previousDistance = violation(previous);
        foreach (var current in polygon)
        {
            var distance = violation(current);
            if (previousDistance.Sign * distance.Sign < 0)
            {
                var fraction = previousDistance / (previousDistance - distance);
                var crossing = new ClockVertex(previous.Rate + fraction * (current.Rate - previous.Rate),
                    previous.ServerAtOrigin + fraction * (current.ServerAtOrigin - previous.ServerAtOrigin));
                // A segment has two directed edges but only one crossing.
                if (polygon.Count != 2 || result.Count == 0)
                    result.Add(crossing);
            }
            if (distance.Sign <= 0)
                result.Add(current);
            previous = current;
            previousDistance = distance;
        }
        return result;
    }
}
