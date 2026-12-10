using System.Diagnostics;
using DelayMeasure.Core;

namespace DelayMeasure.WindowsAudio;

internal sealed class ProbeDiagnostics(AudioStreamEpoch streamEpoch, ClientClockEpoch clockEpoch, int nominalRate)
{
    private readonly AudioTimeline timeline = new(streamEpoch, clockEpoch);
    private readonly double[] residualsUs = new double[32768];
    private readonly double[] agesMs = new double[32768];
    private readonly int[] continuityCounts = new int[Enum.GetValues<AudioContinuity>().Length];
    private PacketAnchor? first;
    private PacketAnchor last;
    private int packets, silent, discontinuities, timestampErrors, bufferErrors, intervals;
    private int minFrames = int.MaxValue, maxFrames;
    private ulong totalFrames, minStep = ulong.MaxValue, maxStep;
    private double minRate = double.PositiveInfinity, maxRate, maxResidualUs;
    private double minAgeMs = double.PositiveInfinity, maxAgeMs = double.NegativeInfinity;
    private double? peak;
    private int negativeAges;
    private (decimal Frame, long BeforeNs, long AfterNs, double WaitMs)? delay;
    private string? followingDelay;

    public int ValidPackets { get; private set; }
    public int WaitTimeouts { get; set; }
    public int EmptyReads { get; set; }

    public CaptureCounts Snapshot() => new(packets, ValidPackets, silent, discontinuities, timestampErrors,
        bufferErrors, Count(AudioContinuity.FrameGap), Count(AudioContinuity.FrameOverlap),
        Count(AudioContinuity.NonIncreasingTime), EmptyReads, WaitTimeouts, negativeAges,
        ValidPackets > 0 ? minAgeMs : null, ValidPackets > 0 ? maxAgeMs : null);

    public void BufferError()
    {
        bufferErrors++;
        timeline.BreakContinuity();
        if (delay.HasValue && followingDelay is null)
            followingDelay = "BufferError";
    }

    public void Observe(ulong frame, uint count, ulong q100, AudioPacketFlags flags, long readQpc,
        double? packetPeak, bool delayCheck, CancellationToken cancellation)
    {
        packets++;
        totalFrames += count;
        minFrames = Math.Min(minFrames, (int)count);
        maxFrames = Math.Max(maxFrames, (int)count);
        if (packetPeak is double measured)
            peak = Math.Max(peak ?? 0, measured);
        if (flags.HasFlag(AudioPacketFlags.Silent))
            silent++;
        if (flags.HasFlag(AudioPacketFlags.DataDiscontinuity))
            discontinuities++;
        if (flags.HasFlag(AudioPacketFlags.TimestampError))
            timestampErrors++;

        var qpc = new Qpc100NanosecondTimestamp(clockEpoch, q100);
        var (continuity, interval) = timeline.Observe(new AudioFramePosition(streamEpoch, frame), count, qpc, flags);
        continuityCounts[(int)continuity]++;
        if (delay.HasValue && followingDelay is null)
            followingDelay = continuity.ToString();
        if (continuity == AudioContinuity.TimestampError)
            return;

        var readTime = TimeUnits.ToLocalTimestamp(new QpcTimestamp(clockEpoch, readQpc), Stopwatch.Frequency);
        last = new PacketAnchor(frame, count, q100, flags, readQpc, readTime.Nanoseconds);
        first ??= last;
        double ageMs = TimeUnits.ElapsedNanoseconds(readTime, TimeUnits.ToLocalTimestamp(qpc)) / 1_000_000d;
        if (ageMs < 0)
            negativeAges++;
        if (ValidPackets < agesMs.Length)
            agesMs[ValidPackets] = ageMs;
        minAgeMs = Math.Min(minAgeMs, ageMs);
        maxAgeMs = Math.Max(maxAgeMs, ageMs);
        ValidPackets++;
        if (interval is not AudioFrameInterval pair)
            return;

        minStep = Math.Min(minStep, pair.FrameStep);
        maxStep = Math.Max(maxStep, pair.FrameStep);
        minRate = Math.Min(minRate, pair.EstimatedSampleRateHz);
        maxRate = Math.Max(maxRate, pair.EstimatedSampleRateHz);
        double residual = Math.Abs(pair.NominalResidualNanoseconds(nominalRate)) / 1000;
        if (intervals < residualsUs.Length)
            residualsUs[intervals] = residual;
        maxResidualUs = Math.Max(maxResidualUs, residual);
        intervals++;

        if (delayCheck && delay is null)
        {
            decimal middle = pair.StartFrame + pair.FrameStep / 2m;
            long before = pair.MapFrame(streamEpoch, middle).Nanoseconds;
            long start = Stopwatch.GetTimestamp();
            cancellation.WaitHandle.WaitOne(20);
            long after = pair.MapFrame(streamEpoch, middle).Nanoseconds;
            delay = (middle, before, after, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    public void Write(TextWriter output)
    {
        output.WriteLine($"Packets: total={packets}, timestampValid={ValidPackets}, silent={silent}, " +
            $"dataDiscontinuity={discontinuities}, timestampError={timestampErrors}, bufferErrors={bufferErrors}, " +
            $"emptyDrains={EmptyReads}, waitTimeouts={WaitTimeouts}");
        output.WriteLine($"Frames: total={totalFrames}, packetSizeMinMax={(packets == 0 ? "n/a" : $"{minFrames}..{maxFrames}")}, " +
            $"signalPeakFullScale={(peak is double value ? $"{value:F6}" : "n/a")}");
        if (first is PacketAnchor initial)
        {
            WriteAnchor(output, "First timestamp-valid packet", initial);
            WriteAnchor(output, "Last timestamp-valid packet", last);
        }
        output.WriteLine($"Continuity: intervals={intervals}, frameGaps={Count(AudioContinuity.FrameGap)}, " +
            $"frameOverlapsOrRegressions={Count(AudioContinuity.FrameOverlap)}, " +
            $"nonIncreasingQpc={Count(AudioContinuity.NonIncreasingTime)}");
        if (intervals > 0)
        {
            output.WriteLine($"Continuous position step min/max={minStep}/{maxStep} frames | estimated rate min/max={minRate:F3}/{maxRate:F3} Hz");
            WritePercentiles(output, "Absolute residual from nominal interval", "us", residualsUs, intervals, maxResidualUs);
        }
        if (ValidPackets > 0)
        {
            output.WriteLine($"Read age min/max={minAgeMs:F3}/{maxAgeMs:F3} ms | negative={negativeAges}");
            WritePercentiles(output, "Read age (read QPC after GetBuffer minus first frame QPC, diagnostic only)",
                "ms", agesMs, ValidPackets, maxAgeMs);
        }
        if (delay is { } check)
        {
            output.WriteLine($"Read-delay check: waited={check.WaitMs:F3} ms, frame={check.Frame}, " +
                $"mappedBefore={check.BeforeNs} ns, mappedAfter={check.AfterNs} ns, " +
                $"nextPacket={followingDelay ?? "unobserved"}");
        }
        if (ValidPackets == 0)
            output.WriteLine("No usable packet timestamp. Loopback can be idle until audio plays.");
    }

    private int Count(AudioContinuity state) => continuityCounts[(int)state];

    private static void WriteAnchor(TextWriter output, string label, PacketAnchor anchor) =>
        output.WriteLine($"{label}: firstFrame={anchor.Frame}, frames={anchor.Count}, qpc100ns={anchor.Q100}, " +
            $"readQpcTicks={anchor.ReadQpcTicks}, readQpcNs={anchor.ReadQpcNanoseconds}, flags={anchor.Flags}");

    private static void WritePercentiles(TextWriter output, string label, string unit, double[] samples, int total, double maximum)
    {
        int count = Math.Min(total, samples.Length);
        Array.Sort(samples, 0, count);
        double median = samples[(count - 1) / 2];
        double p95 = samples[(int)Math.Ceiling(count * .95) - 1];
        output.WriteLine($"{label}: p50={median:F3}, p95={p95:F3}, max={maximum:F3} {unit} (percentile samples {count}/{total})");
    }

    private readonly record struct PacketAnchor(ulong Frame, uint Count, ulong Q100, AudioPacketFlags Flags,
        long ReadQpcTicks, long ReadQpcNanoseconds);
}
