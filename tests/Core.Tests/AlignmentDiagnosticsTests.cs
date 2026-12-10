using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class AlignmentDiagnosticsTests
{
    private const int BaseOffsetMs = 600;
    private const int ThirdMs = 500;
    private static readonly int[] Frequencies = [313, 453, 667, 941, 1451, 2137, 3191, 4673];
    private static readonly int[] ProbeCentersMs = [195, 735, 1285];

    [Theory]
    [InlineData("copy", 600, 600, 600, 600, "Matched")]
    [InlineData("gain", 600, 600, 600, 600, "Matched")]
    [InlineData("band-limit and quantize", 600, 600, 600, 600, "Matched")]
    [InlineData("fractional hop", 737, 737, 737, 737, "Matched")]
    [InlineData("pauses", 600, 600, 600, 600, "Matched")]
    [InlineData("small local offsets", 600, 595, 600, 605, "Matched")]
    [InlineData("missing frames", 600, 600, 580, 580, "NonStationary")]
    [InlineData("repeated frames", 600, 600, 620, 620, "NonStationary")]
    [InlineData("stretch", 600, 605, 618, 632, "NonStationary")]
    [InlineData("envelope only", 600, 600, 600, 600, "NonStationary")]
    public void ComparesFeatureOffsetsWithIndependentWaveformAlignment(string mode, int originMs,
        int firstMs, int middleMs, int lastMs, string status)
    {
        var (reference, receiver) = Create(mode, originMs);
        int[] waveformOffsets = ProbeCentersMs.Select(center =>
            LocateWaveform(reference, receiver, center, mode == "stretch" ? 1.025 : 1)).ToArray();
        int[] expected = [firstMs, middleMs, lastMs];
        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(waveformOffsets[i], Samples(expected[i]) - 8, Samples(expected[i]) + 8);

        var match = SpeechMatcher.Match(reference, receiver, TestContext.Current.CancellationToken);
        var alignment = Assert.IsType<SpeechAlignment>(match.Alignment);
        var thirds = Assert.IsType<SubwindowAlignment[]>(alignment.Subwindows);
        string diagnostics = $"{mode}: {match.Status}, score {match.Score:F3}, margin {match.Margin:F3}, " +
            $"global {alignment.GlobalOffsetMs}, locals " +
            string.Join(", ", thirds.Select(w => $"{w.Best.OffsetMs} ({w.Best.Score:F3})"));
        Assert.True(status == match.Status, diagnostics);
        Assert.Equal(3, thirds.Length);
        Assert.True(match.Margin >= SpeechMatcher.MinimumMargin);
        Assert.Equal(thirds.Select(t => t.Best.Score).ToArray(), match.SubwindowScores);
        int[] estimates = thirds.Select(t => t.Best.OffsetMs).Append(alignment.GlobalOffsetMs).ToArray();
        Assert.Equal(estimates.Max() - estimates.Min(), match.SubwindowSpreadMs);
        for (int i = 0; i < thirds.Length; i++)
        {
            var window = thirds[i];
            Assert.Equal(window.Best.OffsetMs - alignment.GlobalOffsetMs, window.DeltaFromGlobalMs);
            Assert.InRange(window.ReferenceCenterMs, i * ThirdMs + 240, i * ThirdMs + 260);
            Assert.Equal(5, window.SearchStepMs);
            int bestIndex = (window.Best.OffsetMs - window.SearchStartOffsetMs) / window.SearchStepMs;
            Assert.Equal(window.SearchScores.Max(), window.SearchScores[bestIndex]);
            if (window.SecondPeak is { } second)
                Assert.Equal(window.Best.Score - second.Score, window.PeakSeparation);
            if (mode != "envelope only")
                Assert.InRange(window.Best.OffsetMs, expected[i] - 6, expected[i] + 6);
        }

        if (match.Found)
            Assert.InRange(match.ReceiverStartSample - waveformOffsets[1], -Samples(5), Samples(5));
        if (mode == "envelope only")
        {
            Assert.All(waveformOffsets, offset => Assert.Equal(Samples(originMs), offset));
            Assert.All(thirds, w => Assert.True(w.Best.Score > 0.94));
            Assert.Equal(600, alignment.GlobalOffsetMs);
            Assert.Equal(new[] { 585, 600, 620 }, thirds.Select(w => w.Best.OffsetMs));
            Assert.True(thirds[^1].BestAtSearchEdge);
            Assert.Equal(35, match.SubwindowSpreadMs);
        }
    }

    [Fact]
    public void ReportsDistinctNearbyPeaksEvenWhenTheBestScoreIsPerfect()
    {
        var (reference, receiver) = Create("copy");
        for (int i = 0; i < reference.Length; i++)
        {
            double phase = 2 * Math.PI * i / Samples(15);
            reference[i] = (float)(Signal(i / 16d, envelopeFloor: 0.02) * Math.Exp(4 * (Math.Cos(phase) - 1)));
            receiver[Samples(BaseOffsetMs) + i] = reference[i];
        }

        var match = SpeechMatcher.Match(reference, receiver, TestContext.Current.CancellationToken);
        Assert.True(match.Found, match.Status);
        var thirds = Assert.IsType<SubwindowAlignment[]>(match.Alignment?.Subwindows);
        Assert.All(thirds, window =>
        {
            Assert.Equal(BaseOffsetMs, window.Best.OffsetMs);
            Assert.False(window.BestAtSearchEdge);
            var second = Assert.IsType<AlignmentCandidate>(window.SecondPeak);
            Assert.Equal(15, Math.Abs(second.OffsetMs - window.Best.OffsetMs));
            Assert.InRange(window.PeakSeparation!.Value, 0.10, 0.20);
            int index = (second.OffsetMs - window.SearchStartOffsetMs) / window.SearchStepMs;
            Assert.Equal(second.Score, window.SearchScores[index]);
            Assert.True(second.Score > window.SearchScores[index - 1]);
            Assert.True(second.Score > window.SearchScores[index + 1]);
        });
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public void RepeatedOrSpectrallySimilarPhraseHasCompetingGlobalAlignment(bool differentCarrier, int copies)
    {
        var (reference, receiver) = Create("copy", BaseOffsetMs);
        Array.Resize(ref receiver, Samples(6200));
        for (int i = 1; i < copies; i++)
        {
            int start = Samples(BaseOffsetMs + i * 1700);
            for (int j = 0; j < reference.Length; j++)
                receiver[start + j] = differentCarrier
                    ? (float)Signal(j / 16d, pauses: false, otherCarrier: true)
                    : reference[j];
        }

        Assert.Equal(Samples(BaseOffsetMs), LocateWaveform(reference, receiver, ProbeCentersMs[0]));
        var match = SpeechMatcher.Match(reference, receiver, TestContext.Current.CancellationToken);
        Assert.Equal("Ambiguous", match.Status);
        Assert.Null(Assert.IsType<SpeechAlignment>(match.Alignment).Subwindows);
    }

    internal static (float[] Reference, float[] Receiver) Create(string mode, int originMs = BaseOffsetMs)
    {
        bool pauses = mode == "pauses";
        var reference = Enumerable.Range(0, SpeechMatcher.ReferenceSamples)
            .Select(i => (float)Signal(i / 16d, pauses)).ToArray();
        var receiver = new float[Samples(2700)];
        int origin = Samples(originMs);
        switch (mode)
        {
            case "band-limit and quantize":
                // Frame quantization and a speech-band spectral tilt without codec state or packet loss.
                for (int i = 0; i < reference.Length; i++)
                {
                    double time = i / 16d;
                    double level = i / Samples(20) % 2 == 0 ? 0.8 : 1.05;
                    receiver[origin + i] = (float)(Math.Round(512 * level * Signal(time, bandLimited: true)) / 512);
                }
                break;
            case "small local offsets":
                for (int third = 0; third < 3; third++)
                    Array.Copy(reference, Samples(third * ThirdMs), receiver, origin + Samples(third * ThirdMs + 5 * (third - 1)), Samples(ThirdMs));
                break;
            case "missing frames":
                Array.Copy(reference, 0, receiver, origin, Samples(490));
                Array.Copy(reference, Samples(510), receiver, origin + Samples(490), reference.Length - Samples(510));
                break;
            case "repeated frames":
                Array.Copy(reference, 0, receiver, origin, Samples(510));
                Array.Copy(reference, Samples(490), receiver, origin + Samples(510), reference.Length - Samples(490));
                break;
            case "stretch":
                for (int j = 0; j < (reference.Length - 1) * 1.025; j++)
                {
                    double source = j / 1.025;
                    int left = (int)source;
                    receiver[origin + j] = (float)(reference[left] + (source - left) * (reference[left + 1] - reference[left]));
                }
                break;
            case "envelope only":
                for (int i = 0; i < reference.Length; i++)
                {
                    double time = i / 16d;
                    int third = i / Samples(ThirdMs);
                    int shift = third == 0 ? -15 : third == 2 ? 20 : 0;
                    receiver[origin + i] = (float)Signal(time, envelopeShiftMs: shift);
                }
                break;
            default:
                for (int i = 0; i < reference.Length; i++)
                    receiver[origin + i] = mode == "gain" ? 0.35f * reference[i] : reference[i];
                break;
        }
        return (reference, receiver);
    }

    // Sample-domain cosine similarity of a short probe across the whole receiver.
    // The oracle uses neither bands nor feature offsets, and knows only the probe's A coordinate.
    private static int LocateWaveform(float[] reference, float[] receiver, int centerMs, double scale = 1)
    {
        int count = Samples(80), start = Samples(centerMs) - count / 2;
        var probe = new double[count];
        for (int j = 0; j < count; j++)
        {
            double position = Samples(centerMs) + (j - count / 2) / scale;
            int left = (int)position;
            probe[j] = reference[left] + (position - left) * (reference[left + 1] - reference[left]);
        }
        double energy = probe.Sum(x => x * x);
        int best = 0;
        double maximum = double.NegativeInfinity;
        for (int offset = 0; offset + count <= receiver.Length; offset++)
        {
            double cross = 0, receiverEnergy = 0;
            for (int j = 0; j < count; j++)
            {
                double value = receiver[offset + j];
                cross += probe[j] * value;
                receiverEnergy += value * value;
            }
            if (receiverEnergy == 0)
                continue;
            double score = cross / Math.Sqrt(energy * receiverEnergy);
            if (score > maximum + 1e-12)
            {
                maximum = score;
                best = offset;
            }
        }
        Assert.True(maximum > 0.7, $"Waveform oracle score {maximum:F3} at {best - start} samples");
        return best - start;
    }

    private static double Signal(double timeMs, bool pauses = false, bool bandLimited = false,
        bool otherCarrier = false, int envelopeShiftMs = 0, double envelopeFloor = 0)
    {
        int third = (int)(timeMs / ThirdMs);
        double local = timeMs - third * ThirdMs - envelopeShiftMs;
        double time = timeMs / 1000;
        double value = 0;
        for (int b = 0; b < Frequencies.Length; b++)
        {
            double frequency = Frequencies[b] * (otherCarrier ? 1.07 : 1);
            double phase = 2 * Math.PI * (frequency * time + (7 + b) * time * time);
            double carrier = Math.Sin(phase + 2.5 * Math.Sin(2 * Math.PI * (3 + 0.41 * b) * time + b));
            double first = Pulse(local, 95 + (b * 17 + third * 23) % 127, 26 + b % 3 * 7);
            double second = Pulse(local, 270 + (b * 27 + third * 31) % 118, 24 + b % 4 * 5);
            double envelope = envelopeFloor + 0.10 * (first + (0.50 + 0.05 * b) * second);
            if (pauses && (local is > 240 and < 285 || third == 1 && local > 395))
                envelope = 0;
            value += envelope * carrier * (bandLimited && b >= 5 ? 0.45 : 1);
        }
        return value;
    }

    private static double Pulse(double time, double center, double width) =>
        Math.Exp(-Math.Pow((time - center) / width, 2));

    private static int Samples(int ms) => ms * 16;
}
