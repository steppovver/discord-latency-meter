namespace DelayMeasure.Core;

public sealed record SpeechSelection(string Status, SpeechReference? Reference = null)
{
    public double PeakFullScale { get; init; }
    public double? NoiseFloorRms { get; init; }
    public int? AbsoluteActiveMs { get; init; }
    public int? ActiveMs { get; init; }
    public int? LongestActiveMs { get; init; }
    public int? SelectedActiveMs { get; init; }
    public int? SelectedLongestActiveMs { get; init; }
    public int? SelectedWeakestThirdMs { get; init; }
    public int? SelectedMinimumModulatedBands { get; init; }
}

public static partial class SpeechMatcher
{
    public const int MinimumAboveNoiseMs = 400;
    public const int MinimumContinuousMs = 80;
    public const int MinimumThirdMs = 75;
    public const int MinimumModulatedBands = MinimumBands;
    public const double NoisePowerRatio = 4;
    public const int HopMs = 1000 * Hop / SampleRate;
    private const int ModulationBlock = 50 / HopMs;

    /// <summary>Selects one clip from A only, with the original 16 kHz sample coordinates.</summary>
    public static SpeechSelection SelectSpeech(ReadOnlySpan<float> samples, Func<int, bool>? usableStart = null,
        CancellationToken token = default)
    {
        double peak = 0;
        foreach (float sample in samples)
            peak = Math.Max(peak, Math.Abs(sample));
        var result = new SpeechSelection("SourceTooShort") { PeakFullScale = peak };
        if (samples.Length < ReferenceSamples)
            return result;

        var spectrum = Spectrum(samples);
        var power = new double[spectrum.Length];
        var absolute = new bool[spectrum.Length];
        for (int i = 0; i < spectrum.Length; i++)
        {
            double sum = 0, squares = 0;
            foreach (float sample in samples.Slice(i * Hop, Window))
            {
                sum += sample;
                squares += (double)sample * sample;
            }
            power[i] = Math.Max(0, squares / Window - (sum / Window) * (sum / Window));
            absolute[i] = spectrum[i].Max() > ActivityFloor;
        }

        var orderedPower = power.Order().ToArray();
        double noiseFloor = orderedPower[orderedPower.Length / 5];
        var active = power.Select((value, i) => absolute[i] && value > NoisePowerRatio * noiseFloor).ToArray();
        var whole = Activity(active);
        result = result with { Status = "InsufficientSourceActivity", NoiseFloorRms = Math.Sqrt(noiseFloor),
            AbsoluteActiveMs = absolute.Count(value => value) * HopMs,
            ActiveMs = whole.Count * HopMs, LongestActiveMs = whole.Longest * HopMs };

        const int frameCount = 1 + (ReferenceSamples - Window) / Hop;
        int best = -1, bestWeakestThird = -1, bestCount = 0, bestLongest = 0, bestBands = 0;
        int furthestCheck = 0;
        for (int start = 0; start + frameCount <= spectrum.Length; start++)
        {
            token.ThrowIfCancellationRequested();
            var relative = active.AsSpan(start, frameCount);
            var activity = Activity(relative);
            int absoluteCount = 0;
            foreach (bool value in absolute.AsSpan(start, frameCount))
                absoluteCount += value ? 1 : 0;
            if (absoluteCount < MinimumActiveFrames || activity.Count * HopMs < MinimumAboveNoiseMs)
                continue;
            furthestCheck = Math.Max(furthestCheck, 1);
            if (activity.Longest * HopMs < MinimumContinuousMs)
                continue;
            furthestCheck = Math.Max(furthestCheck, 2);
            int weakestThird = frameCount, minimumBands = BandEdgesHz.Length - 1;
            for (int third = 0; third < SubwindowCount; third++)
            {
                int from = third * frameCount / SubwindowCount, to = (third + 1) * frameCount / SubwindowCount;
                weakestThird = Math.Min(weakestThird, Activity(relative[from..to]).Count);
                minimumBands = Math.Min(minimumBands, ModulatedBands(spectrum, start + from, start + to));
            }
            if (weakestThird * HopMs < MinimumThirdMs)
                continue;
            furthestCheck = Math.Max(furthestCheck, 3);
            if (minimumBands < MinimumModulatedBands)
                continue;
            furthestCheck = 4;
            // Favor coverage in the weakest third, then overall coverage. Ties keep the earlier clip.
            if (weakestThird < bestWeakestThird || (weakestThird == bestWeakestThird && activity.Count <= bestCount) ||
                (usableStart is not null && !usableStart(start * Hop)))
                continue;
            best = start * Hop;
            bestWeakestThird = weakestThird;
            bestCount = activity.Count;
            bestLongest = activity.Longest;
            bestBands = minimumBands;
        }

        if (best < 0)
            return result with { Status = furthestCheck switch
            {
                1 => "SourceActivityTooBrief",
                2 => "FragmentActivityTooSparse",
                3 => "InsufficientSpectralVariation",
                4 => "NoContinuousSourceTimestamps",
                _ => result.Status
            } };
        return result with { Status = "Selected", Reference = new(samples.Slice(best, ReferenceSamples).ToArray(), best),
            SelectedActiveMs = bestCount * HopMs, SelectedLongestActiveMs = bestLongest * HopMs,
            SelectedWeakestThirdMs = bestWeakestThird * HopMs, SelectedMinimumModulatedBands = bestBands };
    }

    private static (int Count, int Longest) Activity(ReadOnlySpan<bool> frames)
    {
        int count = 0, run = 0, longest = 0;
        foreach (bool active in frames)
        {
            if (active)
            {
                count++;
                longest = Math.Max(longest, ++run);
            }
            else
                run = 0;
        }
        return (count, longest);
    }

    private static int ModulatedBands(double[][] spectrum, int from, int to)
    {
        int valid = 0, count = to - from;
        for (int band = 0; band < BandEdgesHz.Length - 1; band++)
        {
            double sum = 0, squares = 0;
            for (int first = from; first < to; first += ModulationBlock)
            {
                int end = Math.Min(first + ModulationBlock, to);
                double block = 0;
                for (int i = first; i < end; i++)
                    block += spectrum[i][band];
                int length = end - first;
                sum += block;
                squares += block * block / length;
            }
            double mean = sum / count;
            if (mean >= MinimumBandMean && squares / count - mean * mean >= MinimumBandVariance)
                valid++;
        }
        return valid;
    }
}
