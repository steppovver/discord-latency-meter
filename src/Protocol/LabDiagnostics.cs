using System.Text.Json.Serialization;
using DelayMeasure.Core;

namespace DelayMeasure.Protocol;

public static class LabProtocol
{
    public const string Subprotocol = "delay-meter.lab.v1";
    public const string PairingHeader = "X-DelayMeter-Pair";
    public const int PairingSeconds = 120;
    public const int MaximumRounds = 30;
    public const int SessionSeconds = 1800;
    public const int TrialSeconds = 40;
    public const int PeerIdleSeconds = 8;
    public const int MetadataLimit = 65536;
}

public sealed record ClientBuild(string Version, string GitCommit);

public sealed record CaptureReport(string EndpointName, CaptureFormat? Format, double DurationMs,
    double? PeakFullScale, double? RmsFullScale, int ClippedSamples, Guid AudioStreamEpoch, CaptureCounts? Wasapi);

// Each exchange's T1/T4 use the client QPC epoch; T2/T3 use the server monotonic epoch.
public sealed record SyncExchange(ulong Sequence, long T1Nanoseconds, long T2Nanoseconds, long T3Nanoseconds,
    long T4Nanoseconds, string Status);

public sealed record LabClock(string Status, Guid ClientQpcEpoch, Guid ServerEpoch, LocalTimestamp? Marker,
    ServerTimeProjection? Projection, ClockSyncStatistics? Statistics, ClockAnchorSupport? Support, long? MapVersion,
    SyncExchange[] Exchanges)
{
    public decimal? WidthNanoseconds => Projection is { } p ? (decimal)p.Upper.Nanoseconds - p.Lower.Nanoseconds : null;
}

public sealed record SourceActivity(string Status, int? AbsoluteActiveMs, double? NoiseFloorRms, int? ActiveMs,
    int? LongestActiveMs, int? SelectedActiveMs, int? SelectedLongestActiveMs, int? SelectedWeakestThirdMs,
    int? SelectedMinimumModulatedBands);

public sealed record ReferenceWindow(int StartSample16kHz, int EndSampleExclusive16kHz, int CenterSample16kHz)
{
    public decimal OffsetMs => StartSample16kHz / 16m;
    public decimal EndMs => EndSampleExclusive16kHz / 16m;
}

public sealed record LabSource(CaptureReport Capture, SourceActivity? Activity, ReferenceWindow? Reference, LabClock Clock);

public sealed record LabDsp(string Status, double? Score = null, double? Margin = null,
    double[]? SubwindowScores = null, double? SubwindowSpreadMs = null, double? ObservedSpreadMs = null,
    double? PeakRadiusMs = null, bool? PeakTouchesBoundary = null, int? ReceiverStartSample16kHz = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpeechAlignment? Alignment = null);

public sealed record LabFault(string Code, int? HResult = null);

public sealed record LabReceiver(ClientBuild Build, CaptureReport? Capture, LabDsp? Dsp, LabClock? Clock,
    LabFault? Fault = null);
