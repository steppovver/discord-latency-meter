using DelayMeasure.Protocol;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class SpeechSelectionTests
{
    private const int Rate = SpeechMatcher.SampleRate;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1700, 0)]
    [InlineData(2500, 0)]
    [InlineData(600, 1350)]
    public void FindsAnInteriorClipInFiveSeconds(int startMs, int extraMs)
    {
        var source = Phrase(startMs, extraMs);
        var selection = SpeechMatcher.SelectSpeech(source, token: Token);
        var clip = Assert.IsType<SpeechReference>(selection.Reference);
        Assert.Equal("Selected", selection.Status);
        Assert.InRange(clip.StartSample, Samples(startMs), Samples(startMs + 2000 + extraMs - 1500));
        Assert.Equal(SpeechMatcher.ReferenceSamples, clip.Samples.Length);
        Assert.True(selection.SelectedWeakestThirdMs >= SpeechMatcher.MinimumThirdMs);
        Assert.Equal(clip.StartSample, SpeechMatcher.SelectSpeech(source, token: Token).Reference!.StartSample);
    }

    [Fact]
    public void FindsAClipWithALongInternalPause()
    {
        var source = Phrase(150, 0);
        var second = Phrase(2900, 0, 65);
        for (int i = 0; i < source.Length; i++)
            source[i] += second[i];
        var selection = SpeechMatcher.SelectSpeech(source, token: Token);
        var clip = Assert.IsType<SpeechReference>(selection.Reference);
        Assert.True(clip.StartSample + clip.Samples.Length <= Samples(2150) || clip.StartSample >= Samples(2900));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RejectsSilenceClickAndSteadyBackground(int kind)
    {
        var source = new float[5 * Rate];
        if (kind == 1)
            source[2 * Rate] = 0.95f;
        if (kind == 2)
        {
            var random = new Random(79);
            for (int i = 0; i < source.Length; i++)
                source[i] = 0.2f * (2 * random.NextSingle() - 1);
        }
        var selection = SpeechMatcher.SelectSpeech(source, token: Token);
        Assert.Null(selection.Reference);
        Assert.Equal("InsufficientSourceActivity", selection.Status);
    }

    [Fact]
    public void RejectsAGatedStationaryMultibandSound()
    {
        var source = new float[5 * Rate];
        int[] bands = [312, 470, 704, 1024, 1575, 2260, 3305, 4815];
        for (int i = Rate; i < 4 * Rate; i++)
            source[i] = (float)bands.Sum(frequency => 0.04 * Math.Sin(2 * Math.PI * frequency * i / Rate));
        Assert.Equal("InsufficientSpectralVariation", SpeechMatcher.SelectSpeech(source, token: Token).Status);
    }

    [Fact]
    public void FindsLateDistortedCopyAndRejectsLateDuplicateOrUnrelatedSignal()
    {
        const int start = 2300, offset = 9500;
        var source = Phrase(start, 0);
        var clip = Assert.IsType<SpeechReference>(SpeechMatcher.SelectSpeech(source, token: Token).Reference);
        var receiver = new float[TrialTiming.ReceiverSeconds * Rate];
        var distorted = Segment(17, true);
        Array.Clear(distorted, 0, Samples(105));
        for (int i = clip.StartSample - Samples(start); i < clip.StartSample - Samples(start) + Samples(110); i++)
            distorted[i] *= 0.75f;
        distorted.CopyTo(receiver, Samples(start + offset));
        var match = SpeechMatcher.Match(Pcm16.Decode(Pcm16.Encode(clip.Samples)), receiver, Token);
        Assert.True(match.Found, $"{match.Status} at source {clip.StartSample / 16} ms: {match.Score}, {match.Margin}, " +
            $"local {string.Join(", ", match.SubwindowScores ?? [])}, spread {match.SubwindowSpreadMs}");
        Assert.InRange(match.ReceiverStartSample - clip.StartSample, Samples(offset - 5), Samples(offset + 5));

        distorted.CopyTo(receiver, Samples(3200));
        Assert.Equal("Ambiguous", SpeechMatcher.Match(clip.Samples, receiver, Token).Status);
        Array.Clear(receiver);
        Segment(101, true).CopyTo(receiver, Samples(start + offset));
        Assert.False(SpeechMatcher.Match(clip.Samples, receiver, Token).Found);
    }

    [Fact]
    public void ReportsEverySubwindowWhenOneIsWeak()
    {
        var source = Phrase(830, 0);
        var clip = Assert.IsType<SpeechReference>(SpeechMatcher.SelectSpeech(source, token: Token).Reference);
        int offset = Samples(735);
        var receiver = new float[6 * Rate];
        source.CopyTo(receiver, offset);
        int first = clip.StartSample + offset;
        var noise = new Random(11);
        for (int i = first; i < first + Samples(500); i++)
            receiver[i] = 0.015f * (2 * noise.NextSingle() - 1);
        var match = SpeechMatcher.Match(clip.Samples, receiver, Token);
        Assert.True(match.Status == "WeakSubwindow",
            $"{match.Status}: {match.Score}, {match.Margin}, local {string.Join(", ", match.SubwindowScores ?? [])}");
        var scores = Assert.IsType<double[]>(match.SubwindowScores);
        Assert.Equal(3, scores.Length);
        Assert.True(scores[0] < SpeechMatcher.MinimumScore);
        Assert.All(scores[1..], score => Assert.True(score >= SpeechMatcher.MinimumScore));
    }

    [Fact]
    public void CropPreservesAbsoluteQpcAt48KhzAndDoesNotExtrapolateAtEnd()
    {
        const int nativeRate = 48_000, nativeHop = 240, packetCount = 1000;
        var clock = new ClientClockEpoch(Guid.NewGuid());
        var stream = new AudioStreamEpoch(Guid.NewGuid());
        const long originNs = 2_500_000_000_000;
        var packets = Enumerable.Range(0, packetCount).Select(i => new AudioPacket(i * nativeHop, nativeHop,
            (ulong)(9001 + i * nativeHop), (ulong)((originNs + i * 5_000_000L) / 100), AudioPacketFlags.None, false)).ToArray();
        var timing = new RecordingTiming(ProbeKind.Microphone, "test", "test", nativeRate, 1, 0, clock, stream, packets);
        LocalTimestamp selectedTime = default;
        var source = Phrase(2000, 0);
        var selection = SpeechMatcher.SelectSpeech(source, start =>
        {
            if (!timing.TryLocate(start, SpeechMatcher.ReferenceSamples, packetCount * nativeHop, out var time))
                return false;
            selectedTime = time;
            return true;
        }, Token);
        var clip = Assert.IsType<SpeechReference>(selection.Reference);
        Assert.True(clip.StartSample > 2 * Rate);
        Assert.Equal(new LocalTimestamp(clock, originNs + clip.CenterSample * 62_500L), selectedTime);
        int nativeCrop = clip.StartSample * 3;
        var croppedPackets = packets.Skip(nativeCrop / nativeHop)
            .Select(packet => packet with { FileFrame = packet.FileFrame - nativeCrop }).ToArray();
        var cropped = timing with { Packets = croppedPackets };
        Assert.True(cropped.TryLocate(0, clip.Samples.Length, packetCount * nativeHop - nativeCrop, out var afterCrop));
        Assert.Equal(selectedTime, afterCrop);
        Assert.True(timing.TryLocate(0, clip.Samples.Length, packetCount * nativeHop, out _));
        Assert.False(timing.TryLocate(source.Length - clip.Samples.Length, clip.Samples.Length, packetCount * nativeHop, out _));
        Assert.Equal("NoContinuousSourceTimestamps", SpeechMatcher.SelectSpeech(source, _ => false, Token).Status);
    }

    [Fact]
    public void AcceptsTheLastCompleteGridWindowAndRejectsAShortBuffer()
    {
        var source = Phrase(3000, 0);
        int last = source.Length - SpeechMatcher.ReferenceSamples;
        var selected = SpeechMatcher.SelectSpeech(source, start => start == last, Token);
        Assert.Equal(last, Assert.IsType<SpeechReference>(selected.Reference).StartSample);
        Assert.Equal("SourceTooShort", SpeechMatcher.SelectSpeech(new float[SpeechMatcher.ReferenceSamples - 1], token: Token).Status);
    }

    private static int Samples(int ms) => ms * Rate / 1000;

    private static float[] Phrase(int startMs, int extraMs, int seed = 17)
    {
        var source = new float[5 * Rate];
        var first = Segment(seed);
        first.AsSpan(0, Math.Min(first.Length, source.Length - Samples(startMs))).CopyTo(source.AsSpan(Samples(startMs)));
        if (extraMs != 0)
            Segment(37).AsSpan(0, Samples(extraMs)).CopyTo(source.AsSpan(Samples(startMs + 2000)));
        return source;
    }

    private static float[] Segment(int seed, bool distorted = false)
    {
        var (_, receiver) = SyntheticSpeech.Create(distorted, receiverSeed: seed);
        return SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate)
            .AsSpan(Samples(SyntheticSpeech.ShiftMs), 2 * Rate).ToArray();
    }
}
