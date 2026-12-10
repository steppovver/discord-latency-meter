using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal static class LabPresentation
{
    public static LabInterval? Preliminary(LabOutcome? outcome) =>
        outcome is { DspStatus: "Matched", ClockStatus: "ClockUncertain" } ? outcome.DiagnosticDelay : null;

    internal static LabResult Result(IEnumerable<LabOutcome?> attempts)
    {
        var items = attempts.ToArray();
        var accepted = items.Select(t => t?.AcceptedDelay?.EstimateMs).OfType<decimal>().Order().ToArray();
        var preliminary = items.Select(t => Preliminary(t)?.EstimateMs).OfType<decimal>().Order().ToArray();
        return new(accepted.Length > 0 ? "Accepted" : preliminary.Length > 0 ? "Preliminary" : "Unknown",
            Median(accepted.Length > 0 ? accepted : preliminary), items.Length, items.Count(t => t?.DspStatus == "Matched"));
    }

    private static decimal? Median(decimal[] sorted) => sorted.Length == 0 ? null :
        (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;

    public static void Print(TextWriter output, LabResult result)
    {
        output.WriteLine();
        output.WriteLine(result.Status switch
        {
            "Accepted" => $"Итоговая задержка A → B: {result.DelayMs:0} мс",
            "Preliminary" => $"Итоговая оценка A → B: ~{result.DelayMs:0} мс",
            _ => "Задержка A → B неизвестна."
        });
        output.WriteLine(result.Status switch
        {
            "Accepted" => "Статус: ПРИНЯТО",
            "Preliminary" => "Статус: ПРЕДВАРИТЕЛЬНО (Preliminary). Точность ограничена синхронизацией часов.",
            _ => "Статус: РЕЗУЛЬТАТА НЕТ"
        });
        output.WriteLine($"DSP: {result.Matched}/{result.Attempts} совпадений");
    }

    public static void PrintAttempt(TextWriter output, int number, LabOutcome outcome)
    {
        string prefix = $"Попытка {number}:";
        if (outcome.AcceptedDelay is { } accepted)
            output.WriteLine($"{prefix} {accepted.EstimateMs:0} мс [{accepted.LowerMs:0}…{accepted.UpperMs:0}], принято.");
        else if (Preliminary(outcome) is { } estimate)
            output.WriteLine($"{prefix} ~{estimate.EstimateMs:0} мс [{estimate.LowerMs:0}…{estimate.UpperMs:0}], предварительно. " +
                $"Неопределённость часов ~{outcome.CombinedWidthMs:0} мс.");
        else if (outcome.DspStatus == "Matched")
            output.WriteLine($"{prefix} DSP нашёл совпадение, оценка задержки недоступна ({outcome.ClockStatus}).");
        else
        {
            string code = outcome.Rejection ?? outcome.DspStatus;
            string reason = code switch
            {
                "InsufficientSourceActivity" => "Микрофон передал слишком тихий сигнал или слишком мало речи. Проверьте вход и говорите 3–4 секунды.",
                "SourceTooShort" => "Запись с микрофона слишком короткая для речевого эталона.",
                "SourceActivityTooBrief" or "FragmentActivityTooSparse" => "В записи слишком мало непрерывной речи. Произнесите несколько предложений без длинных пауз.",
                "InsufficientSpectralVariation" => "В записи мало различимых звуков речи. Попробуйте другую фразу.",
                "NoContinuousSourceTimestamps" => "В метках аудиокадров микрофона обнаружен разрыв.",
                "NoReceiverAudio" or "ReceiverTooShort" => "На выбранном выходе недостаточно звука. Проверьте, где слышен Discord.",
                "NonStationary" => "Части фразы совпали с разными смещениями. Одну задержку для этой попытки определить нельзя.",
                "Ambiguous" => "Найдено несколько похожих совпадений. Попробуйте другую фразу.",
                _ => "Не удалось уверенно сопоставить фразу с записью выхода Discord."
            };
            output.WriteLine($"{prefix} {reason} ({code})");
        }
    }
}
