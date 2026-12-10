using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed record LabInterval(decimal EstimateMs, decimal LowerMs, decimal UpperMs, string Acceptance);

internal sealed record LabOutcome(string DspStatus, string ClockStatus, string? Rejection,
    decimal? CombinedWidthMs = null, LabInterval? AcceptedDelay = null, LabInterval? DiagnosticDelay = null,
    string? ClockDetail = null)
{
    public static LabOutcome Evaluate(LabSource? source, LabReceiver receiver) =>
        Evaluate(receiver, source?.Clock.Projection,
            source?.Activity is { Status: not "Selected" } activity ? activity.Status : null, source?.Clock.Status);

    public static LabOutcome Evaluate(LabReceiver receiver, ServerTimeProjection? sourceProjection,
        string? sourceRejection, string? sourceClockStatus = null)
    {
        string dsp = receiver.Dsp?.Status ?? "NotEvaluated";
        if (dsp != "Matched")
            return new(dsp, "NotEvaluated", sourceRejection ?? dsp);
        if (sourceProjection is not { } a || receiver.Clock?.Projection is not { } b)
            return new(dsp, "ClockUnavailable", sourceProjection is null
                ? "SenderClockUnavailable" : "ReceiverClockUnavailable",
                ClockDetail: $"A={sourceClockStatus ?? (sourceProjection is null ? "Unavailable" : "Success")}; B={receiver.Clock?.Status ?? "Unavailable"}");
        var status = ClockDelay.TryMeasure(a, b, out var delay, out var details, out var diagnostic);
        decimal? width = (decimal?)details.CombinedWidthNanoseconds / 1_000_000;
        if (status != ClockProjectionStatus.Success)
            return new(dsp, status.ToString(), details.Rejection.ToString(), width, DiagnosticDelay:
                diagnostic is { } unaccepted ? Interval(unaccepted, "NOT ACCEPTED") : null);
        if (delay.LowerNanoseconds <= 0 || delay.UpperNanoseconds > TrialTiming.MaximumDelaySeconds * 1_000_000_000L)
            return new(dsp, "Success", "DelayOutsideAllowedRange", width);
        return new(dsp, "Success", null, width, Interval(delay, "ACCEPTED"));
    }

    private static LabInterval Interval(ClockDelay delay, string acceptance) => new(
        (decimal)delay.EstimateNanoseconds / 1_000_000, (decimal)delay.LowerNanoseconds / 1_000_000,
        (decimal)delay.UpperNanoseconds / 1_000_000, acceptance);
}

internal sealed record LabTrialReport(Guid RunId, Guid TrialId, int Number, DateTimeOffset StartedUtc,
    string Mode, ClientBuild SenderBuild, ClientBuild? ReceiverBuild = null)
{
    public string Protocol => LabProtocol.Subprotocol;
    public DateTimeOffset? EndedUtc { get; set; }
    public string Status { get; set; } = "InProgress";
    public LabSource? A { get; set; }
    public LabReceiver? B { get; set; }
    public LabOutcome? Outcome { get; set; }
    public LabFault? Error { get; set; }
    public List<string> Warnings { get; } = [];
}

internal sealed class LabReport(int requested, string mode, int pauseMs, string? playbackDevice, int? volumePercent,
    string audioOrigin = "WASAPI")
{
    public int SchemaVersion => 1;
    public string Direction => "A WASAPI microphone to B WASAPI render loopback";
    public string Protocol => LabProtocol.Subprotocol;
    public string DspMethod => "log-band ZNCC v0";
    public decimal ClockWidthLimitMs => ClockDelay.MaximumCombinedWidthNanoseconds / 1_000_000m;
    public Guid RunId { get; set; } = Guid.NewGuid();
    public string Mode => mode;
    public string AudioOrigin => audioOrigin;
    public int PauseMs => pauseMs;
    public string? PlaybackDevice => playbackDevice;
    public int? VolumePercent => volumePercent;
    public string? PlaybackWaveSha256 { get; init; }
    public int RequestedTrials => requested;
    public ClientBuild ABuild => Build;
    public ClientBuild? BBuild { get; set; }
    public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedUtc { get; set; }
    public string Status { get; set; } = "InProgress";
    public LabFault? Error { get; set; }
    public List<LabTrialReport> Trials { get; } = [];

    internal static ClientBuild Build { get; } = ReadBuild();

    private static ClientBuild ReadBuild()
    {
        var assembly = typeof(LabReport).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
            assembly.GetName().Version!.ToString();
        var parts = version.Split('+', 2);
        return new(parts[0], parts.Length == 2 ? parts[1] : "unknown");
    }

    public string Save(string root)
    {
        string directory = Path.GetFullPath(Path.Combine(root, RunId.ToString("N")));
        WriteFile(directory, "results.json", JsonSerializer.Serialize(this, Json));
        WriteFile(directory, "summary.md", Summary());
        return directory;
    }

    internal static void WriteFile(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Summary()
    {
        var output = new StringBuilder("# DelayMeter lab series\n\n");
        output.AppendLine($"- Run ID `{RunId}` ({Mode}, {Status}, {AudioOrigin})");
        output.AppendLine($"- Started {StartedUtc:O} UTC");
        output.AppendLine($"- Attempts started {Trials.Count}/{RequestedTrials}; completed {Trials.Count(t => t.Status == "Completed")}");
        output.AppendLine($"- DSP Matched {Trials.Count(t => t.Outcome?.DspStatus == "Matched")}");
        output.AppendLine($"- DSP Rejected {Trials.Count(t => t.Outcome is { DspStatus: not ("Matched" or "NotEvaluated") })}");
        output.AppendLine($"- ClockUncertain {Trials.Count(t => t.Outcome?.ClockStatus == "ClockUncertain")}");
        output.AppendLine($"- Accepted latency measurements {Trials.Count(t => t.Outcome?.AcceptedDelay is not null)}");
        if (Error is { } error)
            output.AppendLine($"- Session error `{error.Code}`");
        output.AppendLine("\n## DSP refusals\n");
        var rejected = Trials.Where(t => t.Outcome is { DspStatus: not ("Matched" or "NotEvaluated") })
            .GroupBy(t => t.Outcome!.Rejection);
        foreach (var group in rejected)
            output.AppendLine($"- {group.Key} {group.Count()}");
        if (!rejected.Any())
            output.AppendLine("None.");

        output.AppendLine("\n## Clock width and RTT (ms)\n");
        DescribeClock("A", Trials.Select(t => t.A?.Clock));
        DescribeClock("B", Trials.Select(t => t.B?.Clock));
        Distribution("Combined width", Trials.Select(t => t.Outcome?.CombinedWidthMs));
        Distribution("Combined width minus sum of minimum RTTs", Trials.Select(t => t.Outcome?.CombinedWidthMs -
            (t.A?.Clock.Statistics?.MinimumRttNanoseconds + t.B?.Clock?.Statistics?.MinimumRttNanoseconds) / 1_000_000));
        output.AppendLine("\n## DSP stability\n");
        Distribution("Score", Trials.Select(t => (decimal?)t.B?.Dsp?.Score));
        Distribution("Margin", Trials.Select(t => (decimal?)t.B?.Dsp?.Margin));
        Distribution("Subwindow alignment spread (ms)", Trials.Select(t => (decimal?)t.B?.Dsp?.SubwindowSpreadMs));
        if (Trials.Any(t => t.B?.Dsp?.Alignment is not null))
        {
            output.AppendLine("\nOffsets (ms) are candidate positions of the cropped A reference origin on B's PCM grid, measured from the start of B's capture. Reference centers are relative to the cropped A reference. Scores and peak separation are ZNCC similarities.");
            foreach (var t in Trials)
            {
                if (t.B?.Dsp is not { Alignment: { } alignment } dsp)
                    continue;
                string spread = dsp.SubwindowSpreadMs is { } ms ? $", spread {F((decimal)ms)} ms" : "";
                output.AppendLine($"- #{t.Number} `{t.TrialId}` {dsp.Status}, global offset {alignment.GlobalOffsetMs} ms{spread}");
                if (alignment.Subwindows is not { } subwindows)
                    continue;
                for (int i = 0; i < subwindows.Length; i++)
                {
                    var window = subwindows[i];
                    string second = window.SecondPeak is { } p && window.PeakSeparation is { } separation
                        ? $"{p.OffsetMs} ms (score {F((decimal)p.Score)}), separation {F((decimal)separation)}"
                        : "unavailable";
                    string edge = window.BestAtSearchEdge ? ", best at search edge" : "";
                    output.AppendLine($"  - Third {i + 1}, reference center {F((decimal)window.ReferenceCenterMs)} ms, " +
                        $"best {window.Best.OffsetMs} ms (score {F((decimal)window.Best.Score)}), " +
                        $"delta {window.DeltaFromGlobalMs} ms, second peak {second}{edge}.");
                    output.AppendLine($"    Search scores from {window.SearchStartOffsetMs} ms in {window.SearchStepMs} ms steps: " +
                        string.Join(", ", window.SearchScores.Select(s => F((decimal)s))));
                }
            }
        }

        output.AppendLine("\n## Accepted A to B intervals (ms)\n");
        foreach (var t in Trials.Where(t => t.Outcome?.AcceptedDelay is not null))
        {
            var interval = t.Outcome!.AcceptedDelay!;
            output.AppendLine($"- #{t.Number} `{t.TrialId}` [{F(interval.LowerMs)}, {F(interval.UpperMs)}]");
        }
        if (!Trials.Any(t => t.Outcome?.AcceptedDelay is not null))
            output.AppendLine("No accepted measurements.");
        output.AppendLine("\nThese conditional intervals cover clock-model uncertainty only. Total uncertainty is unknown.");

        output.AppendLine("\n## Anomalies\n");
        bool any = false;
        foreach (var t in Trials.Where(t => t.Status != "Completed" || t.Outcome?.Rejection is not null || t.Warnings.Count != 0))
        {
            any = true;
            var notes = new[] { t.Error?.Code, t.Outcome?.Rejection, t.Outcome?.ClockDetail }.OfType<string>().Concat(t.Warnings);
            output.AppendLine($"- #{t.Number} `{t.TrialId}` {t.Status}. {string.Join(" ", notes)}");
            if (t.Outcome?.DiagnosticDelay is { } diagnostic)
                output.AppendLine($"  - Clock-only interval [{F(diagnostic.LowerMs)}, {F(diagnostic.UpperMs)}] ms, **NOT ACCEPTED**.");
        }
        if (!any)
            output.AppendLine("None.");
        return output.ToString();

        void DescribeClock(string role, IEnumerable<LabClock?> clocks)
        {
            var samples = clocks.OfType<LabClock>().ToArray();
            Distribution(role + " width", samples.Select(c => c.WidthNanoseconds / 1_000_000));
            Distribution(role + " RTT min", samples.Select(c => c.Statistics?.MinimumRttNanoseconds / 1_000_000));
            Distribution(role + " RTT median", samples.Select(c => c.Statistics?.MedianRttNanoseconds / 1_000_000));
            Distribution(role + " RTT p95", samples.Select(c => c.Statistics?.P95RttNanoseconds / 1_000_000));
            var pairs = samples.Where(c => c.WidthNanoseconds.HasValue && c.Statistics.HasValue)
                .Select(c => (Width: c.WidthNanoseconds!.Value / 1_000_000, Rtt: c.Statistics!.Value.MinimumRttNanoseconds / 1_000_000))
                .ToArray();
            Distribution(role + " width minus minimum RTT", pairs.Select(p => (decimal?)(p.Width - p.Rtt)));
            double? correlation = Correlation(pairs);
            output.AppendLine($"- {role} Pearson r (width vs minimum RTT), paired n={pairs.Length}: " +
                (correlation is { } r ? F((decimal)r) : "unavailable (requires 3 pairs and variation in both)"));
        }

        void Distribution(string label, IEnumerable<decimal?> values)
        {
            var sorted = values.OfType<decimal>().Order().ToArray();
            if (sorted.Length == 0)
            {
                output.AppendLine($"- {label}: no observations");
                return;
            }
            decimal median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
            decimal p95 = sorted[(int)Math.Ceiling(sorted.Length * .95) - 1];
            output.AppendLine($"- {label}: n={sorted.Length}, min {F(sorted[0])}, median {F(median)}, p95 {F(p95)}, max {F(sorted[^1])}");
        }
    }

    private static string F(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static double? Correlation((decimal Width, decimal Rtt)[] pairs)
    {
        if (pairs.Length < 3)
            return null;
        decimal x = pairs.Average(p => p.Width), y = pairs.Average(p => p.Rtt);
        double xx = (double)pairs.Sum(p => (p.Width - x) * (p.Width - x));
        double yy = (double)pairs.Sum(p => (p.Rtt - y) * (p.Rtt - y));
        return xx == 0 || yy == 0 ? null : (double)pairs.Sum(p => (p.Width - x) * (p.Rtt - y)) / Math.Sqrt(xx * yy);
    }
}
