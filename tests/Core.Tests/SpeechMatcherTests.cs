using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class SpeechMatcherTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyntheticGainResamplingAndSpeechLikeDistortion(bool distorted)
    {
        var (source, receiver) = SyntheticSpeech.Create(distorted);
        var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
        var match = SpeechMatcher.Match(Pcm16.Decode(Pcm16.Encode(reference.Samples)),
            SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate), TestContext.Current.CancellationToken);
        Assert.True(match.Found, match.ToString());
        double lagMs = (match.ReceiverStartSample - reference.StartSample) / 16d;
        Assert.InRange(lagMs, SyntheticSpeech.ShiftMs - 5, SyntheticSpeech.ShiftMs + 5);
    }

    [Theory]
    [InlineData(true, 17)]
    [InlineData(false, 55)]
    [InlineData(false, 101)]
    public void RefusesRepeatedOrUnrelatedPatterns(bool duplicate, int receiverSeed)
    {
        var (source, receiver) = SyntheticSpeech.Create(false, duplicate, receiverSeed);
        var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
        var match = SpeechMatcher.Match(reference.Samples, SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate),
            TestContext.Current.CancellationToken);
        Assert.False(match.Found, match.ToString());
        if (duplicate)
            Assert.Equal("Ambiguous", match.Status);
    }

    [Fact]
    public void RefusesSilenceAndMissingReceiver()
    {
        float[] silence = new float[SpeechMatcher.ReferenceSamples];
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("InsufficientSourceActivity", SpeechMatcher.Match(silence, new float[32000], token).Status);
        Assert.Equal("ReceiverTooShort", SpeechMatcher.Match(silence, [], token).Status);
        var (source, _) = SyntheticSpeech.Create(false);
        var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
        Assert.False(SpeechMatcher.Match(reference.Samples, new float[64000], token).Found);
    }

    [Fact]
    public void ReferenceCanExcludeUnbracketedEndOfRecording()
    {
        var source = new float[SpeechMatcher.SampleRate * 2];
        source[^2] = 0.8f;
        var freelySelected = SpeechMatcher.SelectReference(source);
        Assert.True(freelySelected.StartSample > SpeechMatcher.Hop);
        var anchored = SpeechMatcher.SelectReference(source, start => start <= SpeechMatcher.Hop);
        Assert.InRange(anchored.StartSample, 0, SpeechMatcher.Hop);
        Assert.Throws<InvalidDataException>(() => SpeechMatcher.SelectReference(source, _ => false));
    }

    [Fact]
    public void TimingInterpolatesNativeFramesAndRejectsInternalLoss()
    {
        var clock = new ClientClockEpoch(Guid.NewGuid());
        var stream = new AudioStreamEpoch(Guid.NewGuid());
        AudioPacket[] packets = Enumerable.Range(0, 21).Select(i =>
            new AudioPacket(i * 4800, 4800, (ulong)(9000 + i * 4800),
                (ulong)(35_000_000 + i * 1_000_000), AudioPacketFlags.None, false)).ToArray();
        var timing = new RecordingTiming(ProbeKind.Microphone, "test", "test", 48_000, 1, 0, clock, stream, packets);
        Assert.True(timing.TryLocate(1600, 24000, 21 * 4800, out var stamp));
        Assert.Equal(new LocalTimestamp(clock, 4_350_000_000), stamp);
        packets[3] = packets[3] with { PrecedingLoss = true };
        Assert.False(timing.TryLocate(1600, 24000, 21 * 4800, out _));
    }
}
