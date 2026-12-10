using System.Collections.Concurrent;
using System.Net.WebSockets;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using DelayMeasure.Server;

var builder = WebApplication.CreateBuilder(args);
var accessToken = builder.Configuration["DLM_TOKEN"];
if (accessToken is null || accessToken.Length < 32 || accessToken.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
    throw new InvalidOperationException("Set DLM_TOKEN to a random access token (at least 32 ASCII letters/digits, - or _).");

var app = builder.Build();
app.UseWebSockets();
var epoch = new ServerClockEpoch(Guid.NewGuid());
var sessions = new ConcurrentDictionary<string, Trial>();
using var capacity = new SemaphoreSlim(16);
app.MapGet("/health", () => Results.Text("ok"));
LabEndpoint.Map(app, epoch, accessToken);
app.MapGet("/session/{role}", async (HttpContext context, string role) =>
{
    if (!Wire.SecretEquals(context.Request.Headers.Authorization.ToString(), "Bearer " + accessToken))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    if (!context.WebSockets.IsWebSocketRequest || context.Request.Headers.ContainsKey("Origin"))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    var requested = context.WebSockets.WebSocketRequestedProtocols;
    string? protocol = requested.Contains(Wire.Subprotocol) ? Wire.Subprotocol :
        requested.Contains(Wire.LegacySubprotocol) ? Wire.LegacySubprotocol : null;
    if (protocol is null)
    {
        context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
        return;
    }

    Trial trial;
    bool sender = role == "a";
    string invitation;
    if (sender)
    {
        if (!capacity.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        invitation = Wire.NewSecret();
        trial = new Trial(protocol);
        if (!sessions.TryAdd(invitation, trial))
        {
            capacity.Release();
            trial.Dispose();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
    }
    else
    {
        invitation = context.Request.Headers[Wire.InvitationHeader].ToString();
        if (role != "b" || !sessions.TryGetValue(invitation, out Trial? found))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!requested.Contains(found.Subprotocol))
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }
        if (!found.TryJoin())
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        trial = found;
    }

    bool receiverReported = false;
    try
    {
        using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, trial.Token, app.Lifetime.ApplicationStopping);
        CancellationToken token = tokenSource.Token;
        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(trial.Subprotocol);
        await Wire.WriteMessage(socket, new("welcome", epoch.Id, Text: sender ? invitation : null), token);
        while (!token.IsCancellationRequested)
        {
            var request = await Wire.ReadMessage(socket, token);
            var received = MonotonicClock.ReadServer(epoch);
            if (request.Kind == "sync")
            {
                var sending = MonotonicClock.ReadServer(epoch);
                await Wire.WriteMessage(socket, new("sync", epoch.Id, request.Seq, request.T1,
                    received.Nanoseconds, sending.Nanoseconds), token);
                continue;
            }

            var reply = trial.Handle(sender, request, epoch);
            if (!sender && trial.Subprotocol == Wire.Subprotocol && request.Kind == "result" && reply.Message.Kind == "ok")
            {
                // B has finished. Keep the result available to A even if B closes first.
                receiverReported = true;
                using var acknowledge = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, app.Lifetime.ApplicationStopping);
                acknowledge.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
                await Wire.WriteMessage(socket, reply.Message, acknowledge.Token);
                continue;
            }
            if (reply.Audio is { } audio)
            {
                try
                {
                    using var forward = CancellationTokenSource.CreateLinkedTokenSource(token);
                    forward.CancelAfter(TimeSpan.FromSeconds(10));
                    await Wire.WriteMessage(socket, reply.Message, forward.Token);
                    await socket.SendAsync(audio.AsMemory(), WebSocketMessageType.Binary, true, forward.Token);
                }
                finally
                {
                    Array.Clear(audio);
                }
                continue;
            }
            await Wire.WriteMessage(socket, reply.Message, token);
            if (reply.Message.Kind == "upload")
            {
                using var upload = CancellationTokenSource.CreateLinkedTokenSource(token);
                upload.CancelAfter(TimeSpan.FromSeconds(10));
                trial.Store(await Wire.ReadReference(socket, upload.Token));
                await Wire.WriteMessage(socket, new("stored"), token);
            }
        }
    }
    catch (Exception error) when (error is IOException or InvalidDataException or WebSocketException or OperationCanceledException or
        System.Text.Json.JsonException)
    {
        // Session loss, limits, and malformed payloads terminate the trial without logging request bodies.
    }
    finally
    {
        if (!receiverReported)
            trial.End();
        if (sender)
        {
            sessions.TryRemove(invitation, out _);
            capacity.Release();
        }
    }
});
app.Run();
