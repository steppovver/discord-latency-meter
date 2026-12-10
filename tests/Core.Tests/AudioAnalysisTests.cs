using DelayMeasure.Client;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class AudioAnalysisTests
{
    [Theory]
    [InlineData("copy", 600, 600, "StableWaveform")]
    [InlineData("envelope only", 600, 600, "LogBandDisagreesWithStableWaveform")]
    [InlineData("missing frames", 600, 580, "WaveformLagStepSupported")]
    [InlineData("repeated frames", 600, 620, "WaveformLagStepSupported")]
    public void SeparatesWaveformTimingFromEnvelopeOffsets(string mode, int firstMs, int lastMs, string finding)
    {
        var (reference, receiver) = AlignmentDiagnosticsTests.Create(mode);
        var report = Analyze(reference, receiver);
        double cropAdjustment = (report.ReferenceStartSample16kHz!.Value - 1_600) / 16d;
        string probes = string.Join(", ", report.Thirds.Select(t => t.Waveform));
        Assert.True(report.Finding == finding, $"{report.Finding}: {probes}");
        Assert.InRange(report.Thirds[0].Waveform.OffsetMs!.Value, firstMs + cropAdjustment - 0.25, firstMs + cropAdjustment + 0.25);
        Assert.InRange(report.Thirds[^1].Waveform.OffsetMs!.Value, lastMs + cropAdjustment - 0.25, lastMs + cropAdjustment + 0.25);
        if (mode == "envelope only")
        {
            Assert.Equal(35, report.LogBandSpreadMs);
            Assert.Equal(585 + cropAdjustment, report.Thirds[0].LogBand!.Best.OffsetMs);
            Assert.Equal(620 + cropAdjustment, report.Thirds[^1].LogBand!.Best.OffsetMs);
        }
        if (firstMs != lastMs)
            Assert.InRange(report.StepMs!.Value, lastMs - firstMs - 0.25, lastMs - firstMs + 0.25);
    }

    [Fact]
    public void RefusesWaveformLagsForRepeatedAndUnrelatedSignals()
    {
        var (reference, receiver) = AlignmentDiagnosticsTests.Create("copy");
        Array.Resize(ref receiver, 80_000);
        reference.CopyTo(receiver, 40_000);
        foreach (var b in new[] { receiver, Unrelated(receiver.Length) })
        {
            var report = Analyze(reference, b);
            Assert.Equal("WaveformInconclusive", report.Finding);
            Assert.Null(report.WaveformGlobal?.OffsetMs);
            Assert.All(report.Thirds, t =>
            {
                Assert.Null(t.Waveform.First.OffsetMs);
                Assert.Null(t.Waveform.Second.OffsetMs);
            });
        }

        static float[] Unrelated(int length)
        {
            var random = new Random(123);
            return Enumerable.Range(0, length).Select(_ => (float)(random.NextDouble() - .5)).ToArray();
        }
    }

    [Fact]
    public void CaptureGapTakesPrecedenceOverAWaveformStep()
    {
        var (reference, receiver) = AlignmentDiagnosticsTests.Create("missing frames");
        var report = Analyze(reference, receiver, captureGap: true);
        Assert.Equal("CaptureOrReferenceIssue", report.Finding);
        Assert.False(report.ContinuousB);
    }

    [Fact]
    public void NativeChannelWavAndSidecarRoundTripWithoutTrimmingOrClipping()
    {
        var directory = Directory.CreateTempSubdirectory("dlm-audio-");
        try
        {
            float[] mono = [0f, .12345678f, -1.02f, 0f];
            var stream = Recording(ProbeKind.Microphone, mono.Length);
            var stereo = stream with { SourceChannels = 2, SelectedChannel = 1 };
            var recording = new AudioRecording(mono, stereo)
                { InterleavedChannels = [0f, mono[0], .7f, mono[1], -.4f, mono[2], 0f, mono[3]] };
            var run = Guid.NewGuid();
            var trial = Guid.NewGuid();
            string path = DiagnosticAudio.Save(directory.FullName, run, trial, "a", recording);
            var loaded = DiagnosticAudio.Read(path);
            Assert.Equal(mono, loaded.Samples);
            Assert.Equal(2, loaded.Channels);
            Assert.Equal(4, loaded.Metadata?.FrameCount);
            Assert.Equal(trial, loaded.Metadata?.TrialId);
            Assert.Equal(stream.Packets[0].Qpc100Ns, loaded.Metadata?.FirstValidQpc100Ns);
            Assert.Equal(stream.Packets, loaded.Metadata?.Timing.Packets);
            Assert.Throws<IOException>(() => DiagnosticAudio.Save(directory.FullName, run, trial, "a", recording));
            using (var file = new FileStream(path, FileMode.Append))
                file.WriteByte(0);
            Assert.Throws<InvalidDataException>(() => DiagnosticAudio.Read(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static OfflineAudioAnalysis Analyze(float[] reference, float[] receiver, bool captureGap = false)
    {
        var source = new float[32_000];
        reference.CopyTo(source, 1_600);
        Guid run = Guid.NewGuid(), trial = Guid.NewGuid();
        var a = Recording(ProbeKind.Microphone, source.Length);
        var b = Recording(ProbeKind.Loopback, receiver.Length);
        var selection = SpeechMatcher.SelectSpeech(source).Reference!;
        if (captureGap)
            b.Packets[110] = b.Packets[110] with { PrecedingLoss = true };
        return AudioAnalysis.Analyze(Input(source, a, "a"), Input(receiver, b, "b"),
            TestContext.Current.CancellationToken);

        DiagnosticInput Input(float[] samples, RecordingTiming timing, string role) =>
            new(samples, 16_000, 1, new(2, run, trial, role, samples.Length, null, "synthetic", null, timing,
                role == "a" ? "Selected" : null, role == "a" ? new(selection.StartSample,
                    selection.StartSample + selection.Samples.Length, selection.CenterSample) : null), "synthetic");
    }

    private static RecordingTiming Recording(ProbeKind role, int count) =>
        new(role, "synthetic", "synthetic", 16_000, 1, 0, new(Guid.NewGuid()), new(Guid.NewGuid()),
            Enumerable.Range(0, (count + 159) / 160).Select(i => new AudioPacket(i * 160,
                Math.Min(count - i * 160, 160), (ulong)(i * 160), (ulong)(1_000_000 + i * 100_000),
                AudioPacketFlags.None, false)).ToArray());
}
