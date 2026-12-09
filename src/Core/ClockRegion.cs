namespace DelayMeasure.Core;

internal readonly record struct ClockVertex(decimal DriftPpm, decimal ServerAtOrigin);

/// <summary>Convex set of affine maps in centred nanoseconds and ppm coordinates.</summary>
internal sealed class ClockRegion(long clientOrigin, long serverOrigin, ClockVertex[] vertices)
{
    internal ClockVertex[] Vertices { get; } = vertices;

    internal static ClockRegion? Fit(IReadOnlyList<SyncSample> samples, ClockSyncAssumptions assumptions)
    {
        var first = samples[0];
        long c0 = first.T1.Nanoseconds;
        long s0 = first.T2.Nanoseconds;
        decimal drift = assumptions.MaximumDriftPpm;
        decimal slack = assumptions.ConstraintSlack;
        decimal c4 = (decimal)first.T4.Nanoseconds - c0;
        decimal lower = (decimal)first.T3.Nanoseconds - s0 - slack - Rate(drift) * c4;
        if (lower > slack)
            return null;

        List<ClockVertex> polygon = [new(-drift, lower), new(drift, lower), new(drift, slack), new(-drift, slack)];
        foreach (var sample in samples)
        {
            decimal send = (decimal)sample.T1.Nanoseconds - c0;
            decimal receive = (decimal)sample.T4.Nanoseconds - c0;
            decimal upperBound = (decimal)sample.T2.Nanoseconds - s0 + slack;
            decimal lowerBound = (decimal)sample.T3.Nanoseconds - s0 - slack;
            polygon = Clip(polygon, v => v.ServerAtOrigin + Rate(v.DriftPpm) * send - upperBound);
            polygon = Clip(polygon, v => lowerBound - v.ServerAtOrigin - Rate(v.DriftPpm) * receive);
            if (polygon.Count == 0)
                return null;
        }
        return new(c0, s0, [.. polygon]);
    }

    internal ClockVertex SelectPoint(IReadOnlyList<SyncSample> samples, decimal preferredDrift)
    {
        decimal drift = Math.Clamp(preferredDrift, Vertices.Min(v => v.DriftPpm), Vertices.Max(v => v.DriftPpm));
        decimal wanted = SyncEstimator.Median(samples.Select(
            s => s.ServerMidpoint - serverOrigin - Rate(drift) * (s.ClientMidpoint - clientOrigin)));
        decimal lower = decimal.MaxValue;
        decimal upper = decimal.MinValue;
        ClockVertex previous = Vertices[^1];
        foreach (var current in Vertices)
        {
            if (current.DriftPpm == drift)
                Include(current.ServerAtOrigin);
            if ((previous.DriftPpm < drift && current.DriftPpm > drift) ||
                (previous.DriftPpm > drift && current.DriftPpm < drift))
            {
                decimal fraction = (drift - previous.DriftPpm) / (current.DriftPpm - previous.DriftPpm);
                Include(previous.ServerAtOrigin + fraction * (current.ServerAtOrigin - previous.ServerAtOrigin));
            }
            previous = current;
        }
        return new(drift, Math.Clamp(wanted, lower, upper));

        void Include(decimal intercept)
        {
            lower = Math.Min(lower, intercept);
            upper = Math.Max(upper, intercept);
        }
    }

    internal decimal Project(ClockVertex v, decimal clientNs) => serverOrigin + v.ServerAtOrigin +
        Rate(v.DriftPpm) * (clientNs - clientOrigin);

    internal decimal Unproject(ClockVertex v, decimal serverNs) => clientOrigin +
        (serverNs - serverOrigin - v.ServerAtOrigin) / Rate(v.DriftPpm);

    internal static decimal Rate(decimal ppm) => 1 + ppm / ClockMap.PpmScale;

    private static List<ClockVertex> Clip(List<ClockVertex> polygon, Func<ClockVertex, decimal> violation)
    {
        if (polygon.Count == 0)
            return polygon;
        var result = new List<ClockVertex>(polygon.Count + 1);
        ClockVertex previous = polygon[^1];
        decimal previousDistance = violation(previous);
        foreach (var current in polygon)
        {
            decimal distance = violation(current);
            if ((previousDistance < 0 && distance > 0) || (previousDistance > 0 && distance < 0))
            {
                decimal fraction = previousDistance / (previousDistance - distance);
                result.Add(new(previous.DriftPpm + fraction * (current.DriftPpm - previous.DriftPpm),
                    previous.ServerAtOrigin + fraction * (current.ServerAtOrigin - previous.ServerAtOrigin)));
            }
            if (distance <= 0)
                result.Add(current);
            previous = current;
            previousDistance = distance;
        }
        return result;
    }
}
