using System.Net;
using System.Net.WebSockets;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed record LabAdmission(ClientWebSocket Socket, Message Welcome);

internal sealed class LobbyClient : IDisposable
{
    private readonly ClientWebSocket socket = new();

    public async Task Open(Uri server, string access, bool sender, CancellationToken token)
    {
        using var deadline = Deadline(token);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + access);
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.AddSubProtocol(LabProtocol.Subprotocol);
        try { await socket.ConnectAsync(new Uri(server, LobbyProtocol.Path(sender)), deadline.Token); }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            throw new LabException("AccessDenied");
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or
            HttpStatusCode.UpgradeRequired)
        {
            throw new LabException("LobbyUnsupported");
        }
        if (socket.SubProtocol != LabProtocol.Subprotocol ||
            (await Wire.ReadMessage(socket, deadline.Token)).Kind != "lobby-ready")
            throw new InvalidDataException("Сервер не подтвердил подключение к списку участников.");
    }

    public Task<Message> Send(Message request, CancellationToken token) => Exchange(request, token);

    private async Task<Message> Exchange(Message request, CancellationToken token)
    {
        using var deadline = Deadline(token);
        await Wire.WriteMessage(socket, request, deadline.Token);
        return await Wire.ReadMessage(socket, deadline.Token);
    }

    public LabAdmission Admit(Message welcome)
    {
        if (welcome.Kind != "welcome" || welcome.RunId == Guid.Empty || welcome.Epoch == Guid.Empty)
            throw new InvalidDataException("Сервер не подтвердил согласие на серию.");
        return new(socket, welcome);
    }

    private static CancellationTokenSource Deadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
        return deadline;
    }

    public void Dispose() => socket.Dispose();
}
