using System.Diagnostics;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Server;

/// <summary>One authorized sender, one invitation, one receiver and one bounded trial per session.</summary>
internal sealed class Trial : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(TrialTiming.SessionSeconds));
    private readonly long createdAt = Stopwatch.GetTimestamp();
    private long armedAt;
    private bool joined, prepared, ready, sourceClosed, receiverClosed, uploadGranted, delivered, stored, ended;
    private byte[]? reference;
    private Message? sourceMarker;
    private string? result;
    private string? sourceRejection;

    public string Subprotocol { get; }
    public CancellationToken Token { get; }

    public Trial(string subprotocol)
    {
        Subprotocol = subprotocol;
        Token = lifetime.Token;
    }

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
                (armedAt != 0 && Stopwatch.GetElapsedTime(armedAt) > TimeSpan.FromSeconds(TrialTiming.ArmedSeconds)))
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
                    var remaining = TimeSpan.FromSeconds(TrialTiming.SessionSeconds) - Stopwatch.GetElapsedTime(createdAt);
                    lifetime.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(remaining.TotalSeconds, 0, TrialTiming.ArmedSeconds)));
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
                    sourceRejection is null && ValidCenter(request.Center) &&
                    ValidProjection(request.Projection, epoch):
                    uploadGranted = true;
                    sourceMarker = new("reference", Epoch: epoch.Id, Text: request.Projection is null ? "SenderClockUnavailable" : null,
                        Projection: request.Projection, Center: request.Center);
                    return (new("upload"), null);
                case "source-rejected" when Subprotocol == Wire.Subprotocol && sender && sourceClosed &&
                    !uploadGranted && sourceRejection is null &&
                    request.Text is "SourceTooShort" or "InsufficientSourceActivity" or "SourceActivityTooBrief" or "FragmentActivityTooSparse"
                        or "InsufficientSpectralVariation" or "NoContinuousSourceTimestamps":
                    sourceRejection = request.Text;
                    break;
                case "reference" when !sender && receiverClosed && !delivered:
                    if (sourceRejection is not null)
                    {
                        delivered = true;
                        return (new("source-rejected", Epoch: epoch.Id, Text: sourceRejection), null);
                    }
                    if (reference is null)
                        return (new("waiting"), null);
                    var bytes = reference;
                    reference = null;
                    delivered = true;
                    return (sourceMarker!, bytes);
                case "result" when !sender && delivered && result is null &&
                    (request.Text == "Rejected" || request.Text == "Matched" && sourceRejection is null):
                    result = request.Text;
                    break;
                default:
                    return (new("error", Text: "This message is not allowed for the current role or trial state."), null);
            }
            return (new("ok"), null);
        }
    }

    private bool ValidCenter(int center)
    {
        int half = SpeechMatcher.ReferenceSamples / 2;
        int limit = Subprotocol == Wire.LegacySubprotocol
            ? 2 * SpeechMatcher.SampleRate
            : TrialTiming.SourceSeconds * SpeechMatcher.SampleRate - half;
        return center >= half && center <= limit;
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
