using System.Net.WebSockets;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed class TrialConnection(ClientWebSocket socket, ServerClockEpoch serverEpoch, ClientClockEpoch clientEpoch,
    bool lab = false)
    : IDisposable
{
    private readonly SemaphoreSlim io = new(1);
    private readonly object clockGate = new();
    private readonly SyncEstimator clock = new(clientEpoch, serverEpoch, () => MonotonicClock.ReadClient(clientEpoch), new());
    private ulong sequence;
    private SyncSampleStatus? syncFailure;
    private readonly Queue<SyncExchange> exchanges = new();
    public ClientClockEpoch ClientEpoch => clientEpoch;

    public async Task Synchronize(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await io.WaitAsync(token);
            try
            {
                var t1 = MonotonicClock.ReadClient(clientEpoch);
                ulong seq = ++sequence;
                using var deadline = ExchangeDeadline(token);
                var reply = await Exchange(new("sync", Seq: seq, T1: t1.Nanoseconds), deadline.Token);
                var t4 = MonotonicClock.ReadClient(clientEpoch);
                if (reply.Kind != "sync" || reply.Epoch != serverEpoch.Id || reply.T1 != t1.Nanoseconds || reply.Seq != seq)
                    throw new InvalidDataException("The server returned an invalid clock synchronization reply.");
                lock (clockGate)
                {
                    var status = clock.Add(new(seq, t1, new(serverEpoch, reply.T2), new(serverEpoch, reply.T3), t4));
                    if (lab)
                    {
                        exchanges.Enqueue(new(seq, t1.Nanoseconds, reply.T2, reply.T3, t4.Nanoseconds, status.ToString()));
                        if (exchanges.Count > 96)
                            exchanges.Dequeue();
                    }
                    if (status != SyncSampleStatus.Accepted && syncFailure is null)
                    {
                        syncFailure = status;
                        Console.WriteLine($"Core rejected the clock synchronization sample: {status}. DSP matching remains available.");
                    }
                }
            }
            finally
            {
                io.Release();
            }
            await Task.Delay(650, token);
        }
    }

    public async Task WarmUp(CancellationToken token)
    {
        for (int i = 0; i < 36; i++)
        {
            lock (clockGate)
            {
                var status = clock.GetMap(out var map);
                if (syncFailure.HasValue)
                    return;
                if (status == ClockSyncStatus.Ready)
                {
                    Console.WriteLine($"Core clock status: {status}, median RTT {map!.Statistics.MedianRttNanoseconds / 1_000_000:F1} ms.");
                    return;
                }
            }
            await Task.Delay(500, token);
        }
        Console.WriteLine("Core clock synchronization is still warming up. DSP matching remains available.");
    }

    public async Task<(ServerTimeProjection? Projection, string Status)> Project(LocalTimestamp stamp, CancellationToken token)
    {
        string diagnostic = "WarmingUp";
        for (int i = 0; i < 10; i++)
        {
            lock (clockGate)
            {
                if (syncFailure is { } failure)
                    return (null, failure.ToString());
                var status = clock.GetMap(out var map);
                diagnostic = status.ToString();
                if (status == ClockSyncStatus.Ready)
                {
                    var projected = map!.TryProject(stamp, out var projection, out var support);
                    var rtt = map.Statistics;
                    diagnostic = $"{projected} | mapVersion={map.Version} | QPC epoch={stamp.Epoch.Id} | " +
                        $"map QPC epoch={map.ClientEpoch.Id} | server epoch={map.ServerEpoch.Id} | " +
                        $"sync samples={rtt.SampleCount}, RTT min/median/p95=" +
                        $"{rtt.MinimumRttNanoseconds / 1_000_000:F3}/{rtt.MedianRttNanoseconds / 1_000_000:F3}/" +
                        $"{rtt.P95RttNanoseconds / 1_000_000:F3} ms";
                    if (support is { } anchors)
                        diagnostic += $" | marker minus first anchor={anchors.SinceFirstAnchorNanoseconds / 1_000_000:F3} ms, " +
                            $"last anchor minus marker={anchors.UntilLastAnchorNanoseconds / 1_000_000:F3} ms, " +
                            $"nearest anchor={anchors.NearestAnchorDistanceNanoseconds / 1_000_000:F3} ms " +
                            $"(limit {ClockMap.MaximumAnchorAgeNanoseconds / 1_000_000} ms)";
                    if (projected == ClockProjectionStatus.Success)
                        return (projection, diagnostic);
                    if (projected != ClockProjectionStatus.Unbracketed)
                        break;
                }
                else if (status != ClockSyncStatus.WarmingUp)
                    break;
            }
            await Task.Delay(250, token);
        }
        return (null, diagnostic);
    }

    public async Task<Message> Send(Message request, CancellationToken token)
    {
        await io.WaitAsync(token);
        try
        {
            using var deadline = ExchangeDeadline(token);
            return await Exchange(request, deadline.Token);
        }
        finally { io.Release(); }
    }

    public async Task Upload(Message offer, byte[] bytes, CancellationToken token)
    {
        await io.WaitAsync(token);
        try
        {
            using var deadline = ExchangeDeadline(token);
            var authorization = await Exchange(offer, deadline.Token);
            if (authorization.Receiver?.Fault is not null)
                throw new LabReceiverFailedException(authorization.Receiver);
            if (authorization.Kind != "upload")
                throw new InvalidDataException("The server did not authorize the reference clip upload.");
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token);
            var stored = await ReadMessage(deadline.Token);
            if (stored.Kind != "stored" || stored.TrialId != offer.TrialId)
                throw new InvalidDataException("The server did not acknowledge the reference clip upload.");
        }
        finally { io.Release(); }
    }

    public async Task<(Message Metadata, byte[]? Audio)> AwaitReference(CancellationToken token, Guid trialId = default)
    {
        while (true)
        {
            await io.WaitAsync(token);
            try
            {
                using var deadline = ExchangeDeadline(token);
                var reply = await Exchange(new("reference", TrialId: trialId), deadline.Token);
                if (reply.Kind == "reference" && reply.Epoch == serverEpoch.Id)
                    return (reply, await Wire.ReadReference(socket, deadline.Token));
                if (reply.Kind == "source-rejected" && reply.Epoch == serverEpoch.Id)
                    return (reply, null);
                if (reply.Kind != "waiting")
                    throw new InvalidDataException("The server returned an invalid reference clip.");
            }
            finally { io.Release(); }
            await Task.Delay(250, token);
        }
    }

    private static CancellationTokenSource ExchangeDeadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
        return deadline;
    }

    public async Task<Message> AwaitStatus(string target, CancellationToken token)
    {
        while (true)
        {
            var status = await Send(new("status"), token);
            if (status.Kind == target)
                return status;
            await Task.Delay(200, token);
        }
    }

    private async Task<Message> Exchange(Message request, CancellationToken token)
    {
        await Wire.WriteMessage(socket, request, token);
        var reply = await ReadMessage(token);
        if (reply.Kind == "error")
            throw new InvalidDataException(lab ? "The lab server rejected the request." :
                reply.Text ?? "The server rejected the request.");
        if (request.TrialId != Guid.Empty && reply.TrialId != request.TrialId)
            throw new InvalidDataException("The server returned a different trial ID.");
        return reply;
    }

    private Task<Message> ReadMessage(CancellationToken token) =>
        Wire.ReadMessage(socket, token, lab ? LabProtocol.MetadataLimit : Wire.MetadataLimit);

    public async Task<LabClock> LabProjection(LocalTimestamp? marker, CancellationToken token)
    {
        LabClock snapshot;
        for (int attempt = 0; ; attempt++)
        {
            lock (clockGate)
            {
                var status = clock.GetMap(out var map);
                ServerTimeProjection? projection = null;
                ClockAnchorSupport? support = null;
                string diagnostic = syncFailure?.ToString() ?? status.ToString();
                if (marker is { } stamp && syncFailure is null && status == ClockSyncStatus.Ready)
                {
                    var projected = map!.TryProject(stamp, out var bounds, out support);
                    diagnostic = projected.ToString();
                    if (projected == ClockProjectionStatus.Success)
                        projection = bounds;
                }
                snapshot = new(diagnostic, clientEpoch.Id, serverEpoch.Id, marker, projection, map?.Statistics,
                    support, map?.Version, exchanges.ToArray());
            }
            if (marker is null || attempt >= 9 || snapshot.Status is not ("WarmingUp" or "Unbracketed"))
                return snapshot;
            await Task.Delay(250, token);
        }
    }

    public void Dispose() => io.Dispose();
}

internal sealed class LabReceiverFailedException(LabReceiver receiver) : Exception
{
    public LabReceiver Receiver { get; } = receiver;
}
