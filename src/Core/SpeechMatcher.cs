using System.Numerics;

namespace DelayMeasure.Core;

public sealed record SpeechReference(float[] Samples, int StartSample)
{
    public int CenterSample => StartSample + Samples.Length / 2;
}

public sealed record SpeechMatch(string Status, double Score = 0, double Margin = 0,
    int ReceiverStartSample = 0, double ObservedSpreadMs = 0)
{
    public bool Found => Status == "Matched";
    public double? SourceActiveMs { get; init; }
    public double[]? SubwindowScores { get; init; }
    public double? SubwindowSpreadMs { get; init; }
    public double? PeakRadiusMs { get; init; }
    public bool PeakTouchesBoundary { get; init; }
}

/// <summary>Experimental speech matching on a common 16 kHz grid. Scores are similarities.</summary>
public static partial class SpeechMatcher
{
    public const int SampleRate = 16_000;
    public const int ReferenceSamples = 24_000;
    public const int Hop = 80;
    public const int MaximumRecordingSeconds = 16;
    public const int MinimumSourceActiveMs = 600;
    public const double MinimumScore = 0.65;
    public const double MinimumMargin = 0.12;
    public const int MaximumSpreadMs = 15;
    public const int PeakExclusionMs = 40;
    public const double PeakDrop = 0.05;
    private const int SubwindowCount = 3;
    private const int MinimumActiveFrames = MinimumSourceActiveMs * SampleRate / (1000 * Hop);
    private const double MinimumBandMean = -16;
    private const double MinimumBandVariance = 0.25;
    private const int MinimumBands = 3;
    private static readonly double ActivityFloor = Math.Log(1e-5);
    private const int Window = 320;
    private const int FftLength = 512;
    private static readonly int[] BandEdgesHz = [250, 370, 550, 820, 1220, 1820, 2700, 4030, 6000];
    private static readonly double[] Hann = Enumerable.Range(0, Window)
        .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Window - 1))).ToArray();

    // Centered low-pass sinc: output index i refers to native frame i * nativeRate / 16000.
    // Outside the recording the kernel sees zero; no samples are inserted inside the clip.
    public static float[] Resample(float[] samples, int nativeRate)
    {
        if (nativeRate is < 8000 or > 384000 || samples.Length > nativeRate * MaximumRecordingSeconds)
            throw new ArgumentException($"Expected 8-384 kHz PCM up to {MaximumRecordingSeconds} seconds long.");
        if (samples.Any(sample => !float.IsFinite(sample)))
            throw new ArgumentException("PCM contains non-finite samples.");
        if (nativeRate == SampleRate)
            return samples;

        var result = new float[(int)((long)samples.Length * SampleRate / nativeRate)];
        double cutoff = 0.44 * Math.Min(1, (double)SampleRate / nativeRate);
        int radius = (int)Math.Ceiling(8 / cutoff);
        for (int i = 0; i < result.Length; i++)
        {
            double position = (double)i * nativeRate / SampleRate;
            int center = (int)position;
            double sum = 0, weights = 0;
            for (int j = center - radius + 1; j <= center + radius; j++)
            {
                double offset = position - j;
                if (Math.Abs(offset) >= radius)
                    continue;
                double x = 2 * Math.PI * cutoff * offset;
                double weight = (x == 0 ? 2 * cutoff : Math.Sin(x) / (Math.PI * offset)) *
                    (0.5 + 0.5 * Math.Cos(Math.PI * offset / radius));
                weights += weight;
                if ((uint)j < (uint)samples.Length)
                    sum += weight * samples[j];
            }
            result[i] = (float)(sum / weights);
        }
        return result;
    }

    public static SpeechReference SelectReference(float[] samples, Func<int, bool>? usableStart = null)
    {
        if (samples.Length < ReferenceSamples)
            throw new ArgumentException("Source needs at least 1.5 seconds of captured PCM.");

        // Greatest AC energy on the DSP grid. Keep the samples between syllables.
        var energy = new double[samples.Length / Hop + 1];
        for (int i = 1; i < energy.Length; i++)
        {
            double sum = 0;
            for (int j = (i - 1) * Hop + 1; j < i * Hop; j++)
            {
                double difference = samples[j] - samples[j - 1];
                sum += difference * difference;
            }
            energy[i] = energy[i - 1] + sum;
        }
        int width = ReferenceSamples / Hop, best = -1;
        double bestEnergy = double.NegativeInfinity;
        for (int i = 0; i + width < energy.Length; i++)
        {
            double candidate = energy[i + width] - energy[i];
            if (candidate > bestEnergy && (usableStart is null || usableStart(i * Hop)))
            {
                best = i;
                bestEnergy = candidate;
            }
        }
        if (best < 0)
            throw new InvalidDataException("No 1.5-second window on A has continuous WASAPI timestamps.");
        return new(samples.AsSpan(best * Hop, ReferenceSamples).ToArray(), best * Hop);
    }

    public static SpeechMatch Match(float[] reference, float[] receiver) => Match(reference, receiver, CancellationToken.None);

    public static SpeechMatch Match(float[] reference, float[] receiver, CancellationToken token)
    {
        if (reference.Length != ReferenceSamples || receiver.Length > MaximumRecordingSeconds * SampleRate)
            throw new ArgumentException($"Expected a 1.5-second reference and up to {MaximumRecordingSeconds} seconds of receiver PCM at 16 kHz.");
        if (receiver.Length < reference.Length + 2 * Hop)
            return new("ReceiverTooShort");

        var x = Spectrum(reference);
        int activeFrames = x.Count(frame => frame.Max() > ActivityFloor);
        var result = new SpeechMatch("InsufficientSourceActivity") { SourceActiveMs = 5 * activeFrames };
        if (activeFrames < MinimumActiveFrames)
            return result;

        var y = Spectrum(receiver);
        int last = y.Length - x.Length;
        var scores = new double[last + 1];
        for (int i = 0; i <= last; i++)
        {
            token.ThrowIfCancellationRequested();
            scores[i] = Compare(x, y, 0, x.Length, i);
        }

        int peak = Array.IndexOf(scores, scores.Max());
        double score = scores[peak];
        const int exclusion = PeakExclusionMs * SampleRate / (1000 * Hop);
        double competitor = scores.Where((_, i) => Math.Abs(i - peak) > exclusion).DefaultIfEmpty(-1).Max();
        double margin = score - competitor;
        result = result with { Score = score, Margin = margin };
        if (score < MinimumScore)
            return result with { Status = "WeakMatch" };
        if (peak == 0 || peak == last)
            return result with { Status = "BoundaryPeak", PeakTouchesBoundary = true };
        if (margin < MinimumMargin)
            return result with { Status = "Ambiguous" };

        // Independent local alignment of three disjoint subwindows.
        var subwindowPeaks = new int[SubwindowCount];
        var subwindowScores = new double[SubwindowCount];
        for (int i = 0; i < subwindowPeaks.Length; i++)
        {
            int from = i * x.Length / 3;
            int to = (i + 1) * x.Length / 3;
            int first = Math.Max(0, peak - 4), end = Math.Min(last, peak + 4);
            double best = double.NegativeInfinity;
            for (int j = first; j <= end; j++)
            {
                double local = Compare(x, y, from, to, j);
                if (local > best)
                {
                    best = local;
                    subwindowPeaks[i] = j;
                }
            }
            subwindowScores[i] = best;
        }
        result = result with { SubwindowScores = subwindowScores };
        if (subwindowScores.Any(local => local < MinimumScore))
            return result with { Status = "WeakSubwindow" };
        int spread = subwindowPeaks.Append(peak).Max() - subwindowPeaks.Append(peak).Min();
        result = result with { SubwindowSpreadMs = 5 * spread };
        if (result.SubwindowSpreadMs > MaximumSpreadMs)
            return result with { Status = "NonStationary" };

        int left = peak, right = peak;
        while (left > 0 && scores[left - 1] >= score - PeakDrop)
            left--;
        while (right < last && scores[right + 1] >= score - PeakDrop)
            right++;
        int radius = Math.Max(peak - left, right - peak);
        result = result with { PeakRadiusMs = 5 * radius, PeakTouchesBoundary = left == 0 || right == last };
        if (result.PeakTouchesBoundary || radius > exclusion)
            return result with { Status = "BroadPeak" };
        return result with { Status = "Matched", ReceiverStartSample = peak * Hop,
            ObservedSpreadMs = 5 * Math.Max(0.5, Math.Max(spread, radius)) };
    }

    private static double[][] Spectrum(ReadOnlySpan<float> signal)
    {
        var result = new double[1 + (signal.Length - Window) / Hop][];
        var fft = new Complex[FftLength];
        for (int i = 0; i < result.Length; i++)
        {
            Array.Clear(fft);
            for (int j = 0; j < Window; j++)
                fft[j] = signal[i * Hop + j] * Hann[j];
            Transform(fft);
            var bands = new double[BandEdgesHz.Length - 1];
            for (int b = 0; b < bands.Length; b++)
            {
                double power = 0;
                for (int k = (BandEdgesHz[b] * FftLength + SampleRate - 1) / SampleRate;
                    k * SampleRate < BandEdgesHz[b + 1] * FftLength; k++)
                    power += fft[k].Real * fft[k].Real + fft[k].Imaginary * fft[k].Imaginary;
                bands[b] = Math.Log(1e-10 + power / (Window * Window));
            }
            result[i] = bands;
        }
        return result;
    }

    private static double Compare(double[][] x, double[][] y, int from, int to, int shift)
    {
        double score = 0;
        int valid = 0, count = to - from;
        for (int b = 0; b < BandEdgesHz.Length - 1; b++)
        {
            double sx = 0, sy = 0, xx = 0, yy = 0, xy = 0;
            for (int i = from; i < to; i++)
            {
                double a = x[i][b], c = y[i + shift][b];
                sx += a;
                sy += c;
                xx += a * a;
                yy += c * c;
                xy += a * c;
            }
            if (sx / count < MinimumBandMean)
                continue;
            double vx = xx - sx * sx / count, vy = yy - sy * sy / count;
            if (vx < count * MinimumBandVariance)
                continue;
            valid++;
            if (vy >= count * MinimumBandVariance)
                score += (xy - sx * sy / count) / Math.Sqrt(vx * vy);
        }
        return valid >= MinimumBands ? score / valid : 0;
    }

    private static void Transform(Complex[] data)
    {
        for (int i = 1, j = 0; i < data.Length; i++)
        {
            int bit = data.Length >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
                (data[i], data[j]) = (data[j], data[i]);
        }

        for (int length = 2; length <= data.Length; length *= 2)
        {
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / length);
            for (int i = 0; i < data.Length; i += length)
            {
                var rotation = Complex.One;
                for (int j = 0; j < length / 2; j++)
                {
                    Complex a = data[i + j], b = data[i + j + length / 2] * rotation;
                    data[i + j] = a + b;
                    data[i + j + length / 2] = a - b;
                    rotation *= step;
                }
            }
        }
    }
}
