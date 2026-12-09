using System.Net.WebSockets;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed class TrialConnection(ClientWebSocket socket, ServerClockEpoch serverEpoch, ClientClockEpoch clientEpoch)
    : IDisposable
{
    private readonly SemaphoreSlim io = new(1);
    private readonly object clockGate = new();
    private readonly SyncEstimator clock = new(clientEpoch, serverEpoch, () => MonotonicClock.ReadClient(clientEpoch), new());
    private ulong sequence;
    private SyncSampleStatus? syncFailure;

    public async Task Synchronize(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await io.WaitAsync(token);
            try
            {
                var t1 = MonotonicClock.ReadClient(clientEpoch);
                ulong seq = ++sequence;
                var reply = await Exchange(new("sync", Seq: seq, T1: t1.Nanoseconds), token);
                var t4 = MonotonicClock.ReadClient(clientEpoch);
                if (reply.Kind != "sync" || reply.Epoch != serverEpoch.Id || reply.T1 != t1.Nanoseconds || reply.Seq != seq)
                    throw new InvalidDataException("Сервер вернул неподходящий ответ синхронизации.");
                lock (clockGate)
                {
                    var status = clock.Add(new(seq, t1, new(serverEpoch, reply.T2), new(serverEpoch, reply.T3), t4));
                    if (status != SyncSampleStatus.Accepted && syncFailure is null)
                    {
                        syncFailure = status;
                        Console.WriteLine($"Синхронизация отклонена Core: {status}. Сессия доступна для DSP.");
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
                    Console.WriteLine($"Часы Core: {status}, медиана RTT {map!.Statistics.MedianRttNanoseconds / 1_000_000:F1} мс.");
                    return;
                }
            }
            await Task.Delay(500, token);
        }
        Console.WriteLine("Часы Core ещё прогреваются. Сессия доступна для DSP.");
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
                    var projected = map!.TryProject(stamp, out var projection);
                    if (projected == ClockProjectionStatus.Success)
                        return (projection, projected.ToString());
                    diagnostic = projected.ToString();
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
        try { return await Exchange(request, token); }
        finally { io.Release(); }
    }

    public async Task Upload(Message offer, byte[] bytes, CancellationToken token)
    {
        await io.WaitAsync(token);
        try
        {
            if ((await Exchange(offer, token)).Kind != "upload")
                throw new InvalidDataException("Сервер не разрешил передачу эталона.");
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, token);
            if ((await Wire.ReadMessage(socket, token)).Kind != "stored")
                throw new InvalidDataException("Сервер не подтвердил получение эталона.");
        }
        finally { io.Release(); }
    }

    public async Task<(Message Metadata, byte[] Audio)> AwaitReference(CancellationToken token)
    {
        while (true)
        {
            await io.WaitAsync(token);
            try
            {
                var reply = await Exchange(new("reference"), token);
                if (reply.Kind == "reference" && reply.Epoch == serverEpoch.Id)
                    return (reply, await Wire.ReadReference(socket, token));
                if (reply.Kind != "waiting")
                    throw new InvalidDataException("Сервер вернул неподходящий эталон.");
            }
            finally { io.Release(); }
            await Task.Delay(250, token);
        }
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
        var reply = await Wire.ReadMessage(socket, token);
        if (reply.Kind == "error")
            throw new InvalidDataException(reply.Text ?? "Сервер отклонил запрос.");
        return reply;
    }

    public void Dispose() => io.Dispose();
}
