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
        var offers = new ConcurrentDictionary<string, (LabSession Session, LabPairOffer Offer)>();
        var capacity = new SemaphoreSlim(8);
        var lobby = new Lobby(TimeProvider.System);
        app.MapGet("/lab/{role}", async (HttpContext context, string role) =>
        {
            if (!Wire.SecretEquals(context.Request.Headers.Authorization.ToString(), "Bearer " + accessToken))
            {
                context.Response.StatusCode = 401;
                return;
            }
            if (context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 400;
                return;
            }
            string locator = context.Request.Headers[LabPairing.LocatorHeader].ToString();
            if (role == "peer")
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!LabPairing.IsSecret(locator) || !offers.TryGetValue(locator, out var peer) ||
                    !peer.Session.CanJoin)
                    context.Response.StatusCode = 404;
                else
                    await context.Response.WriteAsJsonAsync(peer.Offer, context.RequestAborted);
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (!context.WebSockets.WebSocketRequestedProtocols.Contains(LabProtocol.Subprotocol))
            {
                context.Response.StatusCode = 426;
                return;
            }

            if (role is "lobby-a" or "lobby-b")
            {
                try { await lobby.Serve(context, epoch, role == "lobby-a", app.Lifetime.ApplicationStopping); }
                catch (Exception error) when (IsConnectionError(error)) { }
                return;
            }

            bool sender = role == "a";
            bool trusted = role == "trusted-b";
            LabSession session;
            string code;
            if (role == "b" || trusted)
            {
                string nonce = context.Request.Headers[LabPairing.NonceHeader].ToString();
                string proof = context.Request.Headers[LabPairing.ProofHeader].ToString();
                code = trusted ? context.Request.Headers[LabProtocol.PairingHeader].ToString() : Wire.NewSecret();
                if (trusted && !(LabPairing.IsSecret(locator) && LabPairing.IsSecret(nonce) &&
                    LabPairing.IsSecret(proof) && LabPairing.IsSecret(code)))
                {
                    context.Response.StatusCode = 400;
                    return;
                }
                if (!capacity.Wait(0))
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                session = new LabSession();
                if (!sessions.TryAdd(code, session))
                {
                    session.Dispose();
                    capacity.Release();
                    context.Response.StatusCode = 503;
                    return;
                }
                if (trusted && !offers.TryAdd(locator, (session, new(nonce, proof))))
                {
                    sessions.TryRemove(new KeyValuePair<string, LabSession>(code, session));
                    session.Dispose();
                    capacity.Release();
                    context.Response.StatusCode = 409;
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
                sessions.TryRemove(new KeyValuePair<string, LabSession>(code, session));
            }

            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, session.Token, app.Lifetime.ApplicationStopping);
                var token = lifetime.Token;
                using var socket = await context.WebSockets.AcceptWebSocketAsync(LabProtocol.Subprotocol);
                await Wire.WriteMessage(socket, new("welcome", epoch.Id, Text: sender || trusted ? null : code,
                    RunId: session.Id), token);
                await Exchange(socket, context.RequestAborted, app.Lifetime.ApplicationStopping, session, sender, epoch);
            }
            catch (Exception error) when (IsConnectionError(error))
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
                    if (trusted)
                        offers.TryRemove(locator, out _);
                    sessions.TryRemove(new KeyValuePair<string, LabSession>(code, session));
                    session.Dispose();
                    capacity.Release();
                }
            }
        });
    }

    private static bool IsConnectionError(Exception error) => error is IOException or InvalidDataException or
        WebSocketException or OperationCanceledException or JsonException;

    internal static async Task Exchange(WebSocket socket, CancellationToken client, CancellationToken stopping,
        LabSession session, bool sender, ServerClockEpoch epoch)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(client, stopping, session.Token);
        var token = lifetime.Token;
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
}
