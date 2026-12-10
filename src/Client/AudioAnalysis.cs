using System.Security.Cryptography;
using System.Text.Json;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed record AnalysisInput(int RateHz, int Frames, int Channels, int SelectedChannel, string Sha256,
    ulong? FirstValidQpc100Ns, Guid? ClientQpcEpoch, Guid? AudioStreamEpoch, CaptureCounts? Wasapi,
    string? PlaybackWaveSha256, int? PlaybackVolumePercent);

internal sealed record ThirdComparison(int Number, SubwindowAlignment? LogBand, WaveformThird Waveform,
    double? WaveformMinusLogBandMs);

internal sealed record OfflineAudioAnalysis(Guid? RunId, Guid? TrialId, AnalysisInput A, AnalysisInput B,
    string SourceSelection, int? ReferenceStartSample16kHz, string? LogBandStatus, double? LogBandScore,
    double? LogBandMargin, double? LogBandSpreadMs, int? LogBandGlobalOffsetMs, WaveformPeak? WaveformGlobal,
    ThirdComparison[] Thirds, bool? ReferenceReproduced, bool? ReferencePcmReproduced, bool? OnlineAlignmentReproduced,
    bool? ContinuousA, bool? ContinuousB, string Finding, double? WaveformSpreadMs, double? StepMs,
    string Coordinate = "Offsets locate the cropped A reference origin on B's PCM grid. They are not one-way latency.",
    string WaveformMethod = "Pre-emphasized PCM ZNCC v1 (diagnostic only)");

internal static class AudioAnalysis
{
    private const double StationaryEvidenceMs = 2;
    private const double VariableEvidenceMs = 5;

    public static int Run(string aPath, string bPath, string output, CancellationToken token, string? labReport = null)
    {
        var a = DiagnosticAudio.Read(aPath);
        var b = DiagnosticAudio.Read(bPath);
        try
        {
            var report = Analyze(a, b, token, labReport);
            using var target = new FileStream(output, FileMode.CreateNew);
            JsonSerializer.Serialize(target, report, DiagnosticAudio.Json);
            Console.WriteLine($"Diagnostic finding: {report.Finding}. Saved {output}.");
            return 0;
        }
        finally
        {
            Array.Clear(a.Samples);
            Array.Clear(b.Samples);
        }
    }

    internal static OfflineAudioAnalysis Analyze(DiagnosticInput a, DiagnosticInput b, CancellationToken token,
        string? labReport = null)
    {
        var am = a.Metadata;
        var bm = b.Metadata;
        if (am is not null && am.Role != "a" || bm is not null && bm.Role != "b" ||
            am is not null && bm is not null && (am.RunId != bm.RunId || am.TrialId != bm.TrialId))
            throw new InvalidDataException("A and B metadata must describe opposite roles in the same trial.");

        var x = SpeechMatcher.Resample(a.Samples, a.Rate);
        var y = SpeechMatcher.Resample(b.Samples, b.Rate);
        const int length = SpeechMatcher.ReferenceSamples;
        bool? CheckA(int start) => am?.Timing.TryLocate(start, length, a.Samples.Length, out _);
        var source = SpeechMatcher.SelectSpeech(x.AsSpan(0, Math.Min(x.Length, TrialTiming.SourceSeconds * SpeechMatcher.SampleRate)),
            start => CheckA(start) != false, token);
        int? start = am?.SourceSelection is not null ? am.Reference?.StartSample16kHz : source.Reference?.StartSample;
        bool? reproduced = am?.SourceSelection is not null
            ? am.SourceSelection == source.Status && start == source.Reference?.StartSample : null;
        if (start is not { } offset)
            return Report(source.Status == "NoContinuousSourceTimestamps" || reproduced == false
                ? "CaptureOrReferenceIssue" : "NoComparableReference");
        if (offset < 0 || offset > x.Length - length || am?.Reference is { } recorded &&
            (recorded.EndSampleExclusive16kHz != offset + length || recorded.CenterSample16kHz != offset + length / 2))
            return Report("CaptureOrReferenceIssue");
        bool? continuousA = CheckA(offset);
        float[] clip = x.AsSpan(offset, length).ToArray();
        byte[] pcm = Pcm16.Encode(clip);
        bool? pcmReproduced = am?.ReferencePcm16Sha256 is { } expectedHash
            ? expectedHash == Convert.ToHexString(SHA256.HashData(pcm)) : null;
        var dsp = SpeechMatcher.Match(Pcm16.Decode(pcm), y, token);
        var waveform = WaveformMatcher.Analyze(clip, y, token);
        bool? online = labReport is null ? null : CheckOnline(labReport, am, dsp);
        var thirds = waveform.Thirds.Select((third, i) =>
        {
            var local = dsp.Alignment?.Subwindows?[i];
            return new ThirdComparison(i + 1, local, third, third.OffsetMs - local?.Best.OffsetMs);
        }).ToArray();

        WaveformPeak[] probes = waveform.Thirds.SelectMany(t => new[] { t.First, t.Second }).ToArray();
        WaveformPeak[] evidence = waveform.Thirds.SelectMany(t =>
            t.Joint is { OffsetSample: not null } joint && t.OffsetMs.HasValue ? new[] { joint } : new[] { t.First, t.Second })
            .ToArray();
        int[] starts = evidence.Where(p => p.OffsetSample.HasValue)
            .Select(p => p.ReferenceStartSample + p.OffsetSample!.Value).ToArray();
        bool? continuousB = null;
        if (starts.Length == evidence.Length && bm is not null)
        {
            int begin = starts.Min();
            int end = evidence.Zip(starts, (p, s) => s + p.ReferenceLengthSamples).Max();
            continuousB = bm.Timing.TryLocate(begin, end - begin, b.Samples.Length, out _);
        }
        // A split with two supported, stable probes on each side distinguishes a step
        // from an isolated outlying probe. It does not identify a transport mechanism.
        double? spread = starts.Length == evidence.Length ? Spread(evidence.Select(p => p.OffsetMs!.Value).ToArray()) : null;
        double[] shifts = probes.Select(p => p.OffsetMs).OfType<double>().ToArray();
        double? step = null;
        if (spread is > VariableEvidenceMs && shifts.Length == probes.Length)
            for (int split = 2; split <= shifts.Length - 2; split++)
            {
                var before = shifts[..split];
                var after = shifts[split..];
                if (Spread(before) <= StationaryEvidenceMs && Spread(after) <= StationaryEvidenceMs)
                    step = after.Average() - before.Average();
            }

        string finding = reproduced == false || pcmReproduced == false || online == false || continuousA == false || continuousB == false
            ? "CaptureOrReferenceIssue"
            : spread is null ? "WaveformInconclusive"
            : continuousA != true || continuousB != true ? "CaptureContinuityUnverified"
            : spread <= StationaryEvidenceMs ? dsp.Status == "NonStationary" ? "LogBandDisagreesWithStableWaveform" : "StableWaveform"
            : step.HasValue ? "WaveformLagStepSupported"
            : spread > VariableEvidenceMs ? "VariableWaveformAlignment"
            : "WaveformInconclusive";

        return Report(finding, dsp, waveform.Global, thirds, pcmReproduced, online, continuousA, continuousB, spread, step);

        OfflineAudioAnalysis Report(string finding, SpeechMatch? match = null, WaveformPeak? global = null,
            ThirdComparison[]? comparisons = null, bool? pcmMatches = null, bool? onlineMatch = null, bool? aContinuous = null,
            bool? bContinuous = null, double? spreadMs = null, double? stepMs = null) =>
            new(am?.RunId ?? bm?.RunId, am?.TrialId ?? bm?.TrialId, Describe(a), Describe(b),
                am?.SourceSelection ?? source.Status, start, match?.Status, match?.Score, match?.Margin,
                match?.SubwindowSpreadMs, match?.Alignment?.GlobalOffsetMs, global, comparisons ?? [], reproduced,
                pcmMatches, onlineMatch, aContinuous, bContinuous, finding, spreadMs, stepMs);
    }

    private static double Spread(double[] offsets) => offsets.Max() - offsets.Min();

    private static AnalysisInput Describe(DiagnosticInput input) => new(input.Rate, input.Samples.Length, input.Channels,
        input.Metadata?.Timing.SelectedChannel ?? 0, input.Sha256, input.Metadata?.FirstValidQpc100Ns,
        input.Metadata?.Timing.ClockEpoch.Id, input.Metadata?.Timing.StreamEpoch.Id, input.Metadata?.Wasapi,
        input.Metadata?.PlaybackWaveSha256, input.Metadata?.PlaybackVolumePercent);

    private static bool? CheckOnline(string path, DiagnosticAudioMetadata? metadata, SpeechMatch replay)
    {
        if (metadata is null)
            throw new InvalidDataException("The optional lab report requires diagnostic WAV sidecar metadata.");
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("The lab report exceeds the diagnostic size limit.");
        using var document = JsonDocument.Parse(stream);
        var report = document.RootElement;
        if (!report.TryGetProperty("runId", out var run) || run.GetGuid() != metadata.RunId)
            throw new InvalidDataException("The lab report belongs to a different run.");
        foreach (var trial in report.GetProperty("trials").EnumerateArray())
        {
            if (trial.GetProperty("trialId").GetGuid() != metadata.TrialId)
                continue;
            if (!trial.TryGetProperty("b", out var b) || b.ValueKind != JsonValueKind.Object ||
                !b.TryGetProperty("dsp", out var dsp) || dsp.ValueKind != JsonValueKind.Object ||
                !dsp.TryGetProperty("alignment", out var alignment))
                return null;
            return dsp.GetProperty("status").GetString() == replay.Status &&
                JsonElement.DeepEquals(alignment, JsonSerializer.SerializeToElement(replay.Alignment, DiagnosticAudio.Json));
        }
        throw new InvalidDataException("The lab report does not contain this trial.");
    }
}
