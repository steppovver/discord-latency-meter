namespace DelayMeasure.Core;

/// <summary>Identifies one continuous epoch of a client's QPC clock.</summary>
public readonly record struct ClientClockEpoch(Guid Id);

/// <summary>Identifies the monotonic clock of one server process.</summary>
public readonly record struct ServerClockEpoch(Guid Id);

/// <summary>Identifies one open audio stream with its own frame origin.</summary>
public readonly record struct AudioStreamEpoch(Guid Id);

/// <summary>Zero-based native frame position within an audio stream. Each frame contains all channels.</summary>
public readonly record struct AudioFramePosition(AudioStreamEpoch StreamEpoch, ulong Frames);

/// <summary>Raw QueryPerformanceCounter reading in ticks at the client's QueryPerformanceFrequency.</summary>
public readonly record struct QpcTimestamp(ClientClockEpoch Epoch, long CounterTicks);

/// <summary>
/// QPC time in 100 ns units from the QPC origin. WASAPI GetBuffer reports this value
/// for the first frame of a packet.
/// </summary>
public readonly record struct Qpc100NanosecondTimestamp(ClientClockEpoch Epoch, ulong Ticks100Nanoseconds);

/// <summary>Client QPC time in signed nanoseconds from the same origin as the raw counter.</summary>
public readonly record struct LocalTimestamp(ClientClockEpoch Epoch, long Nanoseconds);

/// <summary>Time in signed nanoseconds from the server's monotonic Stopwatch counter origin.</summary>
public readonly record struct ServerTimestamp(ServerClockEpoch Epoch, long Nanoseconds);
