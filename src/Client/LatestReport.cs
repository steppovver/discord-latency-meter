using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal static class LatestReport
{
    private record ReceiverReport(Guid RunId, string Status, int Started, int Completed, DateTimeOffset StartedUtc,
        DateTimeOffset EndedUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabResult? Summary = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static void SaveReceiver(string root, Guid id, string status, int started, int completed, DateTimeOffset startedUtc, LabResult? summary = null)
    {
        string directory = Path.GetFullPath(Path.Combine(root, id.ToString("N")));
        LabReport.WriteFile(directory, "receiver.json",
            JsonSerializer.Serialize(new ReceiverReport(id, status, started, completed, startedUtc, DateTimeOffset.UtcNow, summary), Json));
    }

    public static int Print(string root, TextWriter output, bool russian = false)
    {
        var directory = Directory.Exists(root) ? new DirectoryInfo(root).EnumerateDirectories()
            .Where(d => Guid.TryParseExact(d.Name, "N", out _))
            .Select(d => new { Directory = d, Updated = d.EnumerateFiles()
                .Where(f => f.Name is "results.json" or "receiver.json")
                .Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max() })
            .Where(r => r.Updated != DateTime.MinValue)
            .OrderByDescending(r => r.Updated).FirstOrDefault()?.Directory : null;
        if (directory is null)
        {
            output.WriteLine(russian ? "Сохранённых измерений пока нет." : $"No lab reports in {root}");
            return 1;
        }

        output.WriteLine(directory.FullName);
        string results = Path.Combine(directory.FullName, "results.json");
        if (File.Exists(results))
        {
            using var stream = new FileStream(results, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var run = document.RootElement;
            var trials = run.GetProperty("trials");
            var completed = trials.EnumerateArray().Count(t => t.GetProperty("status").GetString() == "Completed");
            var outcomes = trials.EnumerateArray().Select(t => t.GetProperty("outcome"))
                .Where(t => t.ValueKind == JsonValueKind.Object).ToArray();
            var accepted = outcomes.Select(t => t.GetProperty("acceptedDelay"))
                .Where(t => t.ValueKind == JsonValueKind.Object)
                .Select(t => t.GetProperty("estimateMs").GetDecimal()).Order().ToArray();
            if (russian)
                LabPresentation.Print(output, LabPresentation.Result(trials.EnumerateArray().Select(t =>
                    t.GetProperty("outcome").Deserialize<LabOutcome>(Json))));
            else
                output.WriteLine($"{run.GetProperty("status").GetString()}: {trials.GetArrayLength()}/{run.GetProperty("requestedTrials").GetInt32()} attempts started, " +
                $"{completed} completed, {outcomes.Count(o => o.GetProperty("dspStatus").GetString() == "Matched")} DSP matched, {accepted.Length} accepted.");
            if (!russian && accepted.Length != 0)
            {
                decimal median = (accepted[(accepted.Length - 1) / 2] + accepted[accepted.Length / 2]) / 2;
                output.WriteLine($"Accepted median: {median.ToString("0.###", CultureInfo.InvariantCulture)} ms (A to B).");
            }
        }
        else
        {
            using var stream = new FileStream(Path.Combine(directory.FullName, "receiver.json"), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete);
            var run = JsonSerializer.Deserialize<ReceiverReport>(stream, Json) ??
                throw new InvalidDataException("Invalid receiver report.");
            if (russian && run.Summary is { } summary)
                LabPresentation.Print(output, summary);
            else if (russian)
                output.WriteLine($"На B завершено {run.Completed} из {run.Started} начатых попыток. Итоговая сводка недоступна.");
            else
                output.WriteLine($"B {run.Status}: {run.Started} attempts started, {run.Completed} completed. A has the combined results.");
        }

        foreach (var file in directory.EnumerateFiles().Where(f => f.Extension is ".json" or ".wav" or ".md").OrderBy(f => f.Name))
            output.WriteLine($"  {file.Name}");
        return 0;
    }
}
