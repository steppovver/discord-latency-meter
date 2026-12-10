namespace DelayMeasure.Protocol;

// Control deadlines only. Audio markers come from the WASAPI packet timeline.
public static class TrialTiming
{
    public const int CountdownSeconds = 3;
    public const int SourceSeconds = 5;
    public const int SourceDeadlineSeconds = 11; // From A sending arm: 3 s for control and setup.
    public const int MaximumDelaySeconds = 3;
    public const int ReceiverSeconds = SourceDeadlineSeconds + MaximumDelaySeconds + 1;
    public const int ArmedSeconds = 30;
    public const int SessionSeconds = 120;
    public const int ClientSeconds = 115;
    public const int ExchangeSeconds = 8;
}
