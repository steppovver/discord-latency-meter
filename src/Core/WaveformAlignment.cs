using System.Numerics;

namespace DelayMeasure.Core;

public sealed record WaveformPeak(string Status, int ReferenceStartSample, int ReferenceLengthSamples,
    int? OffsetSample, double? Score = null, double? SecondScore = null, double? Separation = null,
    double? RadiusMs = null)
{
    public double? OffsetMs => 1000d * OffsetSample / SpeechMatcher.SampleRate;
}

public sealed record WaveformThird(WaveformPeak First, WaveformPeak Second, WaveformPeak? Joint)
{
    public double? OffsetMs => First.OffsetMs is { } a && Second.OffsetMs is { } b
        ? Math.Abs(a - b) <= 2 ? (a + b) / 2 : null : Joint?.OffsetMs;
}

public sealed record WaveformAlignment(WaveformPeak Global, WaveformThird[] Thirds);

/// <summary>Full-range time-domain ZNCC, computed with FFT convolution. Diagnostics only.</summary>
public static class WaveformMatcher
{
    private const int ProbeSamples = SpeechMatcher.SampleRate * 160 / 1000;
    private const int ExclusionSamples = SpeechMatcher.SampleRate / 1000;
    private const double MinimumRms = 0.0003;
    private const double MinimumScore = 0.70;
    private const double MinimumSeparation = 0.12;
    private const double PeakDrop = 0.05;

    public static WaveformAlignment Analyze(float[] reference, float[] receiver, CancellationToken token = default)
    {
        if (reference.Length != SpeechMatcher.ReferenceSamples ||
            receiver.Length > SpeechMatcher.SampleRate * SpeechMatcher.MaximumRecordingSeconds)
            throw new ArgumentException("Expected 1.5 s of reference and up to 16 s of receiver audio at 16 kHz.");

        var a = PreEmphasize(reference);
        var b = PreEmphasize(receiver);
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)(a.Length + b.Length));
        var transformB = new Complex[size];
        var sums = new double[b.Length + 1];
        var energies = new double[b.Length + 1];
        for (int i = 0; i < b.Length; i++)
        {
            transformB[i] = b[i];
            sums[i + 1] = sums[i] + b[i];
            energies[i + 1] = energies[i] + b[i] * b[i];
        }
        SpeechMatcher.Transform(transformB);
        var work = new Complex[size];
        var (global, _) = Search(0, a.Length);
        var thirds = new WaveformThird[3];
        for (int i = 0; i < thirds.Length; i++)
        {
            var (first, one) = Probe(2 * i);
            var (second, two) = Probe(2 * i + 1);
            WaveformPeak? joint = first.OffsetSample.HasValue && second.OffsetSample.HasValue || one is null || two is null
                ? null : Corroborate(first, second, one, two);
            thirds[i] = new(first, second, joint);
        }
        return new(global, thirds);

        (WaveformPeak Peak, double[]? Scores) Probe(int sixth)
        {
            int begin = sixth * a.Length / 6, end = (sixth + 1) * a.Length / 6;
            int best = begin;
            double maximum = -1;
            for (int i = begin; i + ProbeSamples <= end; i += SpeechMatcher.Hop)
            {
                var span = a.AsSpan(i, ProbeSamples);
                double mean = Mean(span);
                double power = Power(span, mean);
                if (power > maximum)
                {
                    maximum = power;
                    best = i;
                }
            }
            return Search(best, ProbeSamples);
        }

        (WaveformPeak Peak, double[]? Scores) Search(int from, int count)
        {
            token.ThrowIfCancellationRequested();
            if (b.Length < count + 2)
                return (new("ReceiverTooShort", from, count, null), null);
            var source = a.AsSpan(from, count);
            double mean = Mean(source), power = Power(source, mean);
            double floor = count * MinimumRms * MinimumRms;
            if (power < floor)
                return (new("WeakSource", from, count, null), null);
            Array.Clear(work);
            for (int i = 0; i < count; i++)
                work[i] = source[count - 1 - i] - mean;
            SpeechMatcher.Transform(work);
            for (int i = 0; i < size; i++)
                work[i] = Complex.Conjugate(work[i] * transformB[i]);
            SpeechMatcher.Transform(work);

            var scores = new double[b.Length - count + 1];
            for (int i = 0; i < scores.Length; i++)
            {
                double sum = sums[i + count] - sums[i];
                double energy = energies[i + count] - energies[i] - sum * sum / count;
                scores[i] = energy < floor ? -1 : Math.Clamp(
                    work[i + count - 1].Real / (size * Math.Sqrt(power * energy)), -1, 1);
            }
            return (Describe(scores, from, count), scores);
        }

        static WaveformPeak Corroborate(WaveformPeak first, WaveformPeak second, double[] one, double[] two)
        {
            int gap = second.ReferenceStartSample - first.ReferenceStartSample;
            int count = second.ReferenceLengthSamples + gap;
            if (two.Length <= gap + 2)
                return new("ReceiverTooShort", first.ReferenceStartSample, count, null);
            var combined = new double[two.Length - gap];
            for (int i = 0; i < combined.Length; i++)
                combined[i] = (one[i] + two[i + gap]) / 2;
            var joint = Describe(combined, first.ReferenceStartSample, count);
            if (joint.OffsetSample is not { } offset)
                return joint;
            int position = offset + first.ReferenceStartSample;
            bool Agrees(WaveformPeak probe, double score) => score >= MinimumScore &&
                score >= probe.Score - PeakDrop &&
                (probe.OffsetSample is not { } supported || Math.Abs(supported - offset) <= 2 * ExclusionSamples);
            return Agrees(first, one[position]) && Agrees(second, two[position + gap])
                ? joint : joint with { Status = "ProbesDisagree", OffsetSample = null };
        }

        static WaveformPeak Describe(double[] scores, int from, int count)
        {
            double score = scores.Max();
            if (score == -1)
                return new("WeakReceiver", from, count, null);
            int peak = Array.IndexOf(scores, score);
            double second = -1;
            for (int i = 0; i < scores.Length; i++)
                if (Math.Abs(i - peak) > ExclusionSamples)
                    second = Math.Max(second, scores[i]);
            double separation = score - second;
            int left = peak, right = peak;
            while (left > 0 && scores[left - 1] >= score - PeakDrop)
                left--;
            while (right + 1 < scores.Length && scores[right + 1] >= score - PeakDrop)
                right++;
            int radius = Math.Max(peak - left, right - peak);
            string status = score < MinimumScore ? "WeakPeak"
                : left == 0 || right == scores.Length - 1 ? "BoundaryPeak"
                : separation < MinimumSeparation ? "AmbiguousPeak"
                : radius >= ExclusionSamples ? "BroadPeak"
                : "Supported";
            return new(status, from, count, status == "Supported" ? peak - from : null, score,
                second == -1 ? null : second, second == -1 ? null : separation, 1000d * radius / SpeechMatcher.SampleRate);
        }
    }

    private static double[] PreEmphasize(float[] samples)
    {
        var output = new double[samples.Length];
        for (int i = 1; i < samples.Length; i++)
            output[i] = (double)samples[i] - 0.25 * samples[i - 1];
        return output;
    }

    private static double Mean(ReadOnlySpan<double> samples)
    {
        double sum = 0;
        foreach (double value in samples)
            sum += value;
        return sum / samples.Length;
    }

    private static double Power(ReadOnlySpan<double> samples, double mean)
    {
        double sum = 0;
        foreach (double sample in samples)
            sum += (sample - mean) * (sample - mean);
        return sum;
    }
}
