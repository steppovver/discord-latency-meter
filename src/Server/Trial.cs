using System.Diagnostics;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Server;

/// <summary>One authorized sender, one invitation, one receiver and one bounded trial per session.</summary>
internal sealed class Trial : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromMinutes(2));
    private long armedAt;
    private bool joined, prepared, ready, sourceClosed, receiverClosed, uploadGranted, delivered, stored, ended;
    private byte[]? reference;
    private Message? sourceMarker;
    private string? result;

    public CancellationToken Token { get; }

    public Trial() => Token = lifetime.Token;

    public bool TryJoin()
    {
        lock (gate)
        {
            if (joined || ended || Token.IsCancellationRequested)
                return false;
            return joined = true;
        }
    }

    public (Message Message, byte[]? Audio) Handle(bool sender, Message request, ServerClockEpoch epoch)
    {
        lock (gate)
        {
            if (ended || Token.IsCancellationRequested ||
                (armedAt != 0 && Stopwatch.GetElapsedTime(armedAt) > TimeSpan.FromSeconds(30)))
                return (new("error", Text: "The trial has ended or timed out."), null);
            switch (request.Kind)
            {
                case "status":
                    if (sender)
                        return (new(result is not null ? "result" : receiverClosed && sourceClosed ? "closed" :
                            ready ? "ready" : prepared ? "prepared" : joined ? "joined" : "waiting", Text: result), null);
                    return (new(armedAt != 0 ? "armed" : "waiting"), null);
                case "prepare" when !sender && !prepared:
                    prepared = true;
                    break;
                case "arm" when sender && prepared && armedAt == 0:
                    armedAt = Stopwatch.GetTimestamp();
                    lifetime.CancelAfter(TimeSpan.FromSeconds(30));
                    break;
                case "ready" when !sender && armedAt != 0 && !ready:
                    ready = true;
                    break;
                case "closed" when sender && ready && !sourceClosed:
                    sourceClosed = true;
                    break;
                case "closed" when !sender && ready && !receiverClosed:
                    receiverClosed = true;
                    break;
                case "offer" when sender && sourceClosed && receiverClosed && !uploadGranted &&
                    request.Center is >= SpeechMatcher.ReferenceSamples / 2 and <= 2 * SpeechMatcher.SampleRate &&
                    ValidProjection(request.Projection, epoch):
                    uploadGranted = true;
                    sourceMarker = new("reference", Epoch: epoch.Id, Text: request.Projection is null ? "SenderClockUnavailable" : null,
                        Projection: request.Projection, Center: request.Center);
                    return (new("upload"), null);
                case "reference" when !sender && receiverClosed && !delivered:
                    if (reference is null)
                        return (new("waiting"), null);
                    var bytes = reference;
                    reference = null;
                    delivered = true;
                    return (sourceMarker!, bytes);
                case "result" when !sender && delivered && result is null && request.Text is "Matched" or "Rejected":
                    result = request.Text;
                    break;
                default:
                    return (new("error", Text: "This message is not allowed for the current role or trial state."), null);
            }
            return (new("ok"), null);
        }
    }

    public void Store(byte[] audio)
    {
        lock (gate)
        {
            if (ended || Token.IsCancellationRequested || !uploadGranted || stored || audio.Length != Wire.ReferenceBytes)
            {
                Array.Clear(audio);
                throw new InvalidDataException("The reference clip upload slot is closed.");
            }
            reference = audio;
            stored = true;
        }
    }

    private static bool ValidProjection(ServerTimeProjection? p, ServerClockEpoch epoch) =>
        p is null || (p.Value is var stamp && stamp.Estimate.Epoch == epoch && stamp.Lower.Epoch == epoch &&
        stamp.Upper.Epoch == epoch && stamp.Lower.Nanoseconds <= stamp.Estimate.Nanoseconds &&
        stamp.Estimate.Nanoseconds <= stamp.Upper.Nanoseconds);

    public void End()
    {
        lock (gate)
        {
            if (ended)
                return;
            ended = true;
            if (reference is not null)
                Array.Clear(reference);
            reference = null;
            sourceMarker = null;
        }
        lifetime.Cancel();
        Dispose();
    }

    public void Dispose() => lifetime.Dispose();
}
