using System.Net.WebSockets;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Server;

internal sealed class Lobby(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> receivers = [];

    public sealed class Entry(bool sender)
    {
        public bool Sender { get; } = sender;
        public Guid Id { get; } = Guid.NewGuid();
        public string? Name { get; set; }
        public Match? Match { get; set; }
    }

    public sealed class Match(Entry a, Entry b, long created)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Entry A { get; } = a;
        public Entry B { get; } = b;
        public long Created { get; } = created;
        public string? Ended { get; set; }
        public LabSession? Session { get; set; }
        public int Closed { get; set; }
    }

    public async Task Serve(HttpContext context, ServerClockEpoch epoch, bool sender, CancellationToken stopping)
    {
        var entry = new Entry(sender);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        waiting.CancelAfter(TimeSpan.FromSeconds(LobbyProtocol.WaitSeconds));
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(LabProtocol.Subprotocol);
            await Wire.WriteMessage(socket, new("lobby-ready"), waiting.Token);
            while (true)
            {
                Message request;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(waiting.Token))
                {
                    if (!sender || entry.Match is not null)
                        idle.CancelAfter(TimeSpan.FromSeconds(LabProtocol.PeerIdleSeconds));
                    request = await Wire.ReadMessage(socket, idle.Token);
                }
                var (reply, session) = Handle(entry, request, epoch);
                await Wire.WriteMessage(socket, reply, waiting.Token);
                if (session is not null)
                {
                    await LabEndpoint.Exchange(socket, context.RequestAborted, stopping, session, sender, epoch);
                    return;
                }
            }
        }
        finally { Disconnect(entry); }
    }

    public (Message, LabSession?) Handle(Entry entry, Message request, ServerClockEpoch epoch)
    {
        lock (gate)
        {
            if (entry.Match is { } match)
            {
                Expire(match);
                if (match.Ended is { } terminal)
                {
                    entry.Match = null;
                    return (new(terminal), null);
                }
                if (match.Session is null && request.RunId == match.Id && !entry.Sender)
                {
                    if (request.Kind == "lobby-decline")
                    {
                        EndPending(match, "lobby-declined");
                        return (new("lobby-declined"), null);
                    }
                    if (request.Kind == "lobby-accept")
                    {
                        match.Session = new LabSession(match.Id, allowRetention: false);
                        if (!match.Session.TryJoin())
                            throw new InvalidOperationException("Could not start the approved session.");
                    }
                }
                if (match.Session is { } session &&
                    (request.Kind == "lobby-status" || !entry.Sender && request.Kind == "lobby-accept" && request.RunId == match.Id))
                    return (new("welcome", epoch.Id, RunId: session.Id), session);

                return request.Kind == "lobby-status"
                    ? (new(entry.Sender ? "lobby-pending" : "lobby-offer", Text: match.A.Name, RunId: match.Id), null)
                    : (new("error"), null);
            }

            switch (request.Kind)
            {
                case "lobby-register" when !entry.Sender && entry.Name is null && LobbyProtocol.ValidName(request.Text):
                    if (receivers.Count >= LobbyProtocol.MaximumReceivers)
                        return (new("lobby-full"), null);
                    entry.Name = request.Text;
                    receivers.Add(entry.Id, entry);
                    return (new("lobby-waiting"), null);
                case "lobby-list" when entry.Sender:
                    foreach (var b in receivers.Values)
                        if (b.Match is { } pending)
                            Expire(pending);
                    return (new("lobby-list", Lobby: receivers.Values.Where(b => b.Match is null)
                        .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Id)
                        .Select(b => new LobbyReceiver(b.Id, b.Name!)).ToArray()), null);
                case "lobby-request" when entry.Sender && LobbyProtocol.ValidName(request.Text):
                    if (!receivers.TryGetValue(request.RunId, out var selected))
                        return (new("lobby-unavailable"), null);
                    if (selected.Match is { } reserved)
                        Expire(reserved);
                    if (selected.Match is not null)
                        return (new("lobby-unavailable"), null);
                    entry.Name = request.Text;
                    selected.Match = entry.Match = new(entry, selected, clock.GetTimestamp());
                    return (new("lobby-pending", RunId: entry.Match.Id), null);
                case "lobby-status" when !entry.Sender && entry.Name is not null:
                    return (new("lobby-waiting"), null);
                default:
                    return (new("error"), null);
            }
        }
    }

    private void Expire(Match match)
    {
        if (match.Session is null && match.Ended is null &&
            clock.GetElapsedTime(match.Created) >= TimeSpan.FromSeconds(LobbyProtocol.ConsentSeconds))
            EndPending(match, "lobby-expired");
    }

    private static void EndPending(Match match, string status)
    {
        match.Ended = status;
        match.B.Match = null;
    }

    private void Disconnect(Entry entry)
    {
        lock (gate)
        {
            if (!entry.Sender)
                receivers.Remove(entry.Id);
            if (entry.Match is not { } match || match.Ended is not null)
                return;
            if (match.Session is not { } session)
            {
                EndPending(match, "lobby-disconnected");
                return;
            }
            if (entry.Sender || !session.ReceiverAcknowledged)
                session.End();
            if (++match.Closed == 2)
                session.Dispose();
        }
    }
}
