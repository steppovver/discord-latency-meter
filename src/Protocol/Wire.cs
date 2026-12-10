using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DelayMeasure.Core;

namespace DelayMeasure.Protocol;

// Monotonic fields are Int64 nanoseconds in their declared clock epoch.
// Center is the index on A's original 16 kHz recording grid, including the crop offset.
public sealed record Message(string Kind, Guid Epoch = default, ulong Seq = 0, long T1 = 0, long T2 = 0,
    long T3 = 0, string? Text = null, ServerTimeProjection? Projection = null, int Center = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid TrialId = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabReceiver? Receiver = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid RunId = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClientBuild? Build = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SaveAudio = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LobbyReceiver[]? Lobby = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabResult? Summary = null);

public static class Wire
{
    public const int MetadataLimit = 4096;
    public const int ReferenceBytes = SpeechMatcher.ReferenceSamples * sizeof(short);
    public const string LegacySubprotocol = "delay-meter.experimental.v1";
    public const string Subprotocol = "delay-meter.experimental.v2";
    public const string InvitationHeader = "X-DelayMeter-Invitation";

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static bool SecretEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static async Task<Message> ReadMessage(WebSocket socket, CancellationToken token, int limit = MetadataLimit)
    {
        byte[] bytes = await Read(socket, WebSocketMessageType.Text, limit, token);
        return JsonSerializer.Deserialize<Message>(bytes) is { Kind.Length: > 0 } message
            ? message : throw new InvalidDataException("Empty session message.");
    }

    public static Task WriteMessage(WebSocket socket, Message message, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)),
            WebSocketMessageType.Text, true, token);

    public static async Task<byte[]> ReadReference(WebSocket socket, CancellationToken token)
    {
        byte[] bytes = await Read(socket, WebSocketMessageType.Binary, ReferenceBytes, token);
        if (bytes.Length == ReferenceBytes)
            return bytes;
        Array.Clear(bytes);
        throw new InvalidDataException("Invalid PCM16 reference clip length.");
    }

    private static async Task<byte[]> Read(WebSocket socket, WebSocketMessageType type, int limit, CancellationToken token)
    {
        var buffer = new byte[limit + 1];
        try
        {
            int length = 0;
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new EndOfStreamException("The session connection was closed.");
                length += result.Count;
                if (result.MessageType != type || length > limit)
                    throw new InvalidDataException("Invalid session message type or size.");
                if (result.EndOfMessage)
                    return buffer.AsSpan(0, length).ToArray();
            }
        }
        finally
        {
            if (type == WebSocketMessageType.Binary)
                Array.Clear(buffer);
        }
    }
}
