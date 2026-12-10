namespace DelayMeasure.Protocol;

public static class LobbyProtocol
{
    public const int WaitSeconds = 300;
    public const int ConsentSeconds = 30;
    public const int MaximumReceivers = 8;
    public static string Path(bool sender) => sender ? "/lab/lobby-a" : "/lab/lobby-b";

    public static bool ValidName(string? name) => name is { Length: > 0 and <= 48 } &&
        name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.');
}

public sealed record LobbyReceiver(Guid Id, string Name);

// A WASAPI microphone to B WASAPI render loopback, in milliseconds.
public sealed record LabResult(string Status, decimal? DelayMs, int Attempts, int Matched)
{
    public bool IsValid() => Attempts is >= 0 and <= LabProtocol.MaximumRounds && Matched >= 0 && Matched <= Attempts &&
        (Status switch
        {
            "Accepted" => Matched > 0 && DelayMs is > 0 and <= TrialTiming.MaximumDelaySeconds * 1000,
            "Preliminary" => Matched > 0 && DelayMs.HasValue,
            "Unknown" => DelayMs is null,
            _ => false
        });
}
