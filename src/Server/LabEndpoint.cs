using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Server;

internal static class LabEndpoint
{
    public static void Map(WebApplication app, ServerClockEpoch epoch, string accessToken)
    {
        var sessions = new ConcurrentDictionary<string, LabSession>();
        var capacity = new SemaphoreSlim(8);
        app.MapGet("/lab/{role}", async (HttpContext context, string role) =>
        {
            if (!Wire.SecretEquals(context.Request.Headers.Authorization.ToString(), "Bearer " + accessToken))
            {
                context.Response.StatusCode = 401;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (!context.WebSockets.WebSocketRequestedProtocols.Contains(LabProtocol.Subprotocol))
            {
                context.Response.StatusCode = 426;
                return;
            }

            bool sender = role == "a";
            LabSession session;
            string code;
            if (role == "b")
            {
                if (!capacity.Wait(0))
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                code = Wire.NewSecret();
                session = new LabSession();
                if (!sessions.TryAdd(code, session))
                {
                    session.Dispose();
                    capacity.Release();
                    context.Response.StatusCode = 503;
                    return;
                }
            }
            else
            {
                code = context.Request.Headers[LabProtocol.PairingHeader].ToString();
                if (!sender || code.Length != 64 || !sessions.TryGetValue(code, out var found) || !found.TryJoin())
                {
                    context.Response.StatusCode = 403;
                    return;
                }
                session = found;
                sessions.TryRemove(code, out _);
            }

            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, session.Token, app.Lifetime.ApplicationStopping);
                var token = lifetime.Token;
                using var socket = await context.WebSockets.AcceptWebSocketAsync(LabProtocol.Subprotocol);
                await Wire.WriteMessage(socket, new("welcome", epoch.Id, Text: sender ? null : code, RunId: session.Id), token);
                while (!token.IsCancellationRequested)
                {
                    Message request;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        // The clients keep exchanging sync messages even during WASAPI capture.
                        // An idle read deadline also detects a peer whose TCP connection goes silent.
                        idle.CancelAfter(TimeSpan.FromSeconds(LabProtocol.PeerIdleSeconds));
                        request = await Wire.ReadMessage(socket, idle.Token, LabProtocol.MetadataLimit);
                    }
                    var received = MonotonicClock.ReadServer(epoch);
                    if (request.Kind == "sync")
                    {
                        var sending = MonotonicClock.ReadServer(epoch);
                        await Wire.WriteMessage(socket, new("sync", epoch.Id, request.Seq, request.T1,
                            received.Nanoseconds, sending.Nanoseconds), token);
                        continue;
                    }

                    var (reply, audio) = session.Handle(sender, request, epoch);
                    try
                    {
                        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
                        exchange.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
                        await Wire.WriteMessage(socket, reply, exchange.Token);
                        if (!sender && request.Kind == "lab-ack" && reply.Kind == "ok")
                            session.AcknowledgeReceiver();
                        if (audio is not null)
                            await socket.SendAsync(audio.AsMemory(), WebSocketMessageType.Binary, true, exchange.Token);
                        if (reply.Kind == "upload")
                        {
                            session.Store(request.TrialId, await Wire.ReadReference(socket, exchange.Token));
                            await Wire.WriteMessage(socket, new("stored", TrialId: request.TrialId), exchange.Token);
                        }
                    }
                    finally
                    {
                        if (audio is not null)
                            Array.Clear(audio);
                    }
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or WebSocketException or
                OperationCanceledException or JsonException)
            {
                // Never log headers, pairing codes, diagnostic payloads or audio.
            }
            finally
            {
                if (sender || !session.ReceiverAcknowledged)
                    session.End();
                if (!sender)
                {
                    if (session.ReceiverAcknowledged)
                    {
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, session.Token); }
                        catch (OperationCanceledException) { }
                    }
                    sessions.TryRemove(code, out _);
                    session.Dispose();
                    capacity.Release();
                }
            }
        });
    }
}
