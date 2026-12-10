using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DelayMeasure.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DelayMeasure.WindowsAudio;

public enum ProbeMode { Capture, Loopback }

public readonly record struct AudioEndpoint(string Id, string Name);

public static class WasapiProbe
{
    private const int DeviceInvalidated = unchecked((int)0x88890004);
    private const int ResourcesInvalidated = unchecked((int)0x88890026);
    private const int BufferError = unchecked((int)0x88890018);

    // The calling thread owns all COM objects and performs both GetBuffer and ReleaseBuffer.
    public static IReadOnlyList<AudioEndpoint> List(ProbeMode mode)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var endpoints = enumerator.EnumerateAudioEndPoints(Flow(mode), DeviceState.Active);
        var result = new List<AudioEndpoint>();
        foreach (MMDevice device in endpoints)
        {
            using (device)
                result.Add(new AudioEndpoint(device.ID, device.FriendlyName));
        }
        return result;
    }

    public static int Run(ProbeMode mode, string endpointId, TimeSpan duration, bool delayCheck,
        TextWriter output, CancellationToken cancellation)
    {
        try
        {
            return Capture(mode, endpointId, duration, delayCheck, output, cancellation);
        }
        catch (COMException error)
        {
            bool invalidated = IsInvalidation(error);
            output.WriteLine($"WASAPI 0x{error.HResult:X8}: {error.Message}");
            if (invalidated)
                output.WriteLine("Stream invalidated. Reconnect, list endpoints, and start a new stream.");
            return invalidated ? 3 : 1;
        }
    }

    public static AudioRecording Record(ProbeMode mode, string endpointId, TimeSpan duration,
        ClientClockEpoch clockEpoch, TextWriter output, CancellationToken cancellation, Action? started = null,
        Action? beforeStart = null, bool allowNoPackets = false, bool retainChannels = false)
    {
        using var collector = new RecordingCollector(clockEpoch, retainChannels);
        int status = Capture(mode, endpointId, duration, false, output, cancellation, collector, started, beforeStart);
        cancellation.ThrowIfCancellationRequested();
        if (status != 0 && !(allowNoPackets && status == 4))
            throw new InvalidOperationException("No usable WASAPI packets. Check the endpoint, microphone permissions and active playback.");
        return collector.Build();
    }

    private static int Capture(ProbeMode mode, string endpointId, TimeSpan duration, bool delayCheck,
        TextWriter output, CancellationToken cancellation, RecordingCollector? collector = null, Action? started = null,
        Action? beforeStart = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        using MMDevice device = enumerator.GetDevice(endpointId);
        if (device.DataFlow != Flow(mode) || device.State != DeviceState.Active)
        {
            output.WriteLine("Select an active endpoint of the requested direction using list.");
            return 2;
        }

        using var ready = new AutoResetEvent(false);
        using var client = device.CreateAudioClient();
        WaveFormat format = client.MixFormat;
        var extensible = format as WaveFormatExtensible;
        WaveFormatEncoding encoding = extensible?.ToStandardWaveFormat().Encoding ?? format.Encoding;
        var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.NoPersist;
        if (mode == ProbeMode.Loopback)
            flags |= AudioClientStreamFlags.Loopback;

        // Request a 100 ms shared buffer. Report the actual allocation from the engine.
        client.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, format, Guid.Empty);
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        AudioCaptureClient capture = client.AudioCaptureClient;
        var streamEpoch = new AudioStreamEpoch(Guid.NewGuid());
        var clockEpoch = collector?.ClockEpoch ?? new ClientClockEpoch(Guid.NewGuid());
        var diagnostics = new ProbeDiagnostics(streamEpoch, clockEpoch, format.SampleRate);
        collector?.Initialize(mode, device.FriendlyName, endpointId, streamEpoch, format, encoding, duration);
        WaitHandle[] handles = [ready, cancellation.WaitHandle];

        output.WriteLine($"{mode} shared | endpoint={device.FriendlyName} | streamEpoch={streamEpoch.Id} | qpcEpoch={clockEpoch.Id}");
        output.WriteLine($"Format: {format.SampleRate} Hz, channels={format.Channels}, encoding={encoding}, " +
            $"containerBits={format.BitsPerSample}, validBits={extensible?.ValidBitsPerSample ?? format.BitsPerSample}, " +
            $"blockAlignBytes={format.BlockAlign}, channelMask={extensible?.ChannelMask:X}, subtype={extensible?.SubFormat}");
        output.WriteLine($"Buffer: {client.BufferSize} frames | defaultEnginePeriod={client.DefaultDevicePeriod / 10_000d:F3} ms | " +
            $"reportedStreamLatency={client.StreamLatency / 10_000d:F3} ms | QPF={Stopwatch.Frequency} Hz");
        output.WriteLine($"Capture window: {duration.TotalSeconds:F0} s. Press Ctrl+C to stop.");

        beforeStart?.Invoke();
        cancellation.ThrowIfCancellationRequested();
        client.Start();
        try
        {
            long captureStart = Stopwatch.GetTimestamp();
            started?.Invoke();
            Drain(capture, device, diagnostics, format, encoding, handles, captureStart, duration, delayCheck, cancellation, collector);
            client.Stop();
        }
        catch
        {
            // Preserve the original failure if Stop also fails after invalidation.
            try { client.Stop(); }
            catch (COMException) { }
            throw;
        }
        finally
        {
            collector?.Counts = diagnostics.Snapshot();
            diagnostics.Write(output);
        }

        return diagnostics.ValidPackets > 0 ? 0 : 4;
    }

    private static void Drain(AudioCaptureClient capture, MMDevice device, ProbeDiagnostics diagnostics,
        WaveFormat format, WaveFormatEncoding encoding, WaitHandle[] handles, long start, TimeSpan duration,
        bool delayCheck, CancellationToken cancellation, RecordingCollector? collector)
    {
        while (!cancellation.IsCancellationRequested)
        {
            TimeSpan remaining = duration - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
                break;
            int wake = WaitHandle.WaitAny(handles, Math.Min(250, (int)Math.Ceiling(remaining.TotalMilliseconds)));
            if (wake == 1 || cancellation.IsCancellationRequested)
                break;
            if (wake == WaitHandle.WaitTimeout && device.State != DeviceState.Active)
                throw new AudioDeviceDisconnectedException(DeviceInvalidated);
            if (wake == WaitHandle.WaitTimeout)
                diagnostics.WaitTimeouts++;

            bool readPacket = false;
            while (!cancellation.IsCancellationRequested && Stopwatch.GetElapsedTime(start) < duration &&
                capture.GetNextPacketSize() > 0)
            {
                IntPtr pointer;
                int frames;
                AudioClientBufferFlags flags;
                long position, q100;
                try
                {
                    pointer = capture.GetBuffer(out frames, out flags, out position, out q100);
                }
                catch (COMException error) when (error.HResult == BufferError)
                {
                    diagnostics.BufferError();
                    collector?.BreakContinuity();
                    break;
                }
                if (frames == 0)
                    break;

                long readQpc;
                double? peak;
                try
                {
                    readQpc = Stopwatch.GetTimestamp();
                    collector?.Append(pointer, frames, unchecked((ulong)position), unchecked((ulong)q100),
                        (AudioPacketFlags)flags);
                    peak = flags.HasFlag(AudioClientBufferFlags.Silent)
                        ? 0
                        : ReadPeak(pointer, checked(frames * format.BlockAlign), encoding, format.BitsPerSample);
                }
                finally
                {
                    capture.ReleaseBuffer(frames);
                }

                readPacket = true;
                diagnostics.Observe(unchecked((ulong)position), (uint)frames, unchecked((ulong)q100),
                    (AudioPacketFlags)flags, readQpc, peak, delayCheck, cancellation);
            }
            if (!readPacket)
                diagnostics.EmptyReads++;
        }
    }

    private static unsafe double? ReadPeak(IntPtr pointer, int length, WaveFormatEncoding encoding, int bits)
    {
        if (pointer == IntPtr.Zero)
            throw new InvalidOperationException("WASAPI returned a null pointer for a non-silent packet.");
        if (!SupportsPcm(encoding, bits))
            return null;

        var data = new ReadOnlySpan<byte>((void*)pointer, length);
        double peak = 0;
        for (int offset = 0; offset < data.Length; offset += bits / 8)
        {
            double value = ReadSample(data[offset..], encoding, bits);
            if (double.IsFinite(value))
                peak = Math.Max(peak, Math.Abs(value));
        }
        return peak;
    }

    internal static bool SupportsPcm(WaveFormatEncoding encoding, int bits) =>
        (encoding, bits) is (WaveFormatEncoding.IeeeFloat, 32) or (WaveFormatEncoding.Pcm, 8 or 16 or 24 or 32);

    internal static float ReadSample(ReadOnlySpan<byte> sample, WaveFormatEncoding encoding, int bits) =>
        (encoding, bits) switch
        {
            (WaveFormatEncoding.IeeeFloat, 32) => BinaryPrimitives.ReadSingleLittleEndian(sample),
            (_, 8) => (sample[0] - 128) / 128f,
            (_, 16) => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            (_, 24) => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
        };

    private static bool IsInvalidation(COMException error) =>
        error.HResult is DeviceInvalidated or ResourcesInvalidated;

    private static DataFlow Flow(ProbeMode mode) => mode == ProbeMode.Capture ? DataFlow.Capture : DataFlow.Render;
}
