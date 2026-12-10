using System.Diagnostics;
using DelayMeasure.Core;
using DelayMeasure.Protocol;

namespace DelayMeasure.Server;

internal sealed class LabSession : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(LabProtocol.PairingSeconds));
    private readonly long created = Stopwatch.GetTimestamp();
    private readonly HashSet<Guid> used = [];
    private Trial? trial;
    private CancellationTokenRegistration trialDeadline;
    private Guid active;
    private LabReceiver? receiver;
    private ClientBuild? receiverBuild;
    private bool joined, running, ending, acknowledged, disposed, receiverAllowsSave, saveAudio;

    private readonly bool allowRetention;
    private LabResult? summary;

    public LabSession(Guid id = default, bool allowRetention = true)
    {
        Id = id == Guid.Empty ? Guid.NewGuid() : id;
        this.allowRetention = allowRetention;
        Token = lifetime.Token;
    }

    public Guid Id { get; }
    public CancellationToken Token { get; }
    public bool ReceiverAcknowledged { get { lock (gate) return acknowledged; } }
    public bool CanJoin { get { lock (gate) return Joinable(); } }

    private bool Joinable() => !joined && !Token.IsCancellationRequested &&
        Stopwatch.GetElapsedTime(created).TotalSeconds < LabProtocol.PairingSeconds;

    public void AcknowledgeReceiver()
    {
        lock (gate)
            acknowledged = true;
    }

    public bool TryJoin()
    {
        lock (gate)
        {
            if (!Joinable())
                return false;
            joined = true;
            lifetime.CancelAfter(TimeSpan.FromSeconds(LabProtocol.SessionSeconds));
            return true;
        }
    }

    public (Message Reply, byte[]? Audio) Handle(bool sender, Message request, ServerClockEpoch epoch)
    {
        lock (gate)
        {
            if (disposed || Token.IsCancellationRequested)
                return Error();
            switch (request.Kind)
            {
                case "lab-status":
                    if (sender)
                        return (new(acknowledged ? "acknowledged" : receiverBuild is null ? "waiting" : "prepared",
                            RunId: Id, Build: receiverBuild, SaveAudio: receiverAllowsSave), null);
                    return (new(ending ? "ended" : running ? "armed" : "waiting", TrialId: active, RunId: Id,
                        SaveAudio: running && saveAudio, Summary: ending ? summary : null), null);
                case "lab-prepare" when !sender && receiverBuild is null && request.Build is not null:
                    receiverBuild = request.Build;
                    receiverAllowsSave = allowRetention && request.SaveAudio;
                    return (new("ok"), null);
                case "lab-start" when sender && joined && receiverBuild is not null && !ending && trial is null &&
                    (!request.SaveAudio || receiverAllowsSave) &&
                    request.TrialId != Guid.Empty && used.Count < LabProtocol.MaximumRounds && used.Add(request.TrialId):
                    trial = new(Wire.Subprotocol);
                    active = request.TrialId;
                    receiver = null;
                    trial.Handle(false, new("prepare"), epoch);
                    trial.Handle(true, new("arm"), epoch);
                    trialDeadline = trial.Token.Register(End);
                    running = true;
                    saveAudio = request.SaveAudio;
                    return (new("ok", TrialId: active, SaveAudio: saveAudio), null);
                case "lab-end" when sender && trial is null && !ending &&
                    (request.Summary is null || request.Summary.IsValid() && request.Summary.Attempts == used.Count):
                    summary = request.Summary;
                    ending = true;
                    return (new("ok"), null);
                case "lab-ack" when !sender && ending:
                    return (new("ok"), null);
            }

            if (trial is null || request.TrialId != active || trial.Token.IsCancellationRequested)
                return Error();
            if (request.Kind == "lab-fault" && !sender && receiver is null && request.Receiver?.Fault is not null)
            {
                receiver = request.Receiver with { Build = receiverBuild! };
                return (new("ok", TrialId: active), null);
            }
            if (request.Kind == "lab-finish" && sender && receiver is not null)
            {
                trialDeadline.Unregister();
                trial.End();
                trial = null;
                running = false;
                var finished = active;
                active = Guid.Empty;
                return (new("ok", TrialId: finished), null);
            }
            if (sender && receiver is not null && (request.Kind == "status" || receiver.Fault is not null))
                return (new("result", TrialId: active, Receiver: receiver), null);
            if (receiver is not null ||
                request.Kind is not ("status" or "ready" or "closed" or "offer" or "source-rejected" or "reference" or "result") ||
                request.Kind == "result" && (request.Receiver?.Dsp is null || request.Receiver.Fault is not null ||
                    request.Text != (request.Receiver.Dsp.Status == "Matched" ? "Matched" : "Rejected")))
                return Error();

            var (reply, audio) = trial.Handle(sender, request, epoch);
            if (request.Kind == "result" && reply.Kind == "ok")
                receiver = request.Receiver! with { Build = receiverBuild! };
            return (reply with { TrialId = active }, audio);
        }
    }

    public void Store(Guid trialId, byte[] audio)
    {
        lock (gate)
        {
            if (disposed || trial is null || active != trialId || Token.IsCancellationRequested)
            {
                Array.Clear(audio);
                throw new InvalidDataException("The lab trial upload slot is closed.");
            }
            trial.Store(audio);
        }
    }

    public void End()
    {
        lock (gate)
        {
            if (!disposed)
                lifetime.Cancel();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            trialDeadline.Unregister();
            trial?.End();
            lifetime.Dispose();
        }
    }

    private static (Message, byte[]?) Error() => (new("error", Text: "Invalid lab role, trial ID, state, or deadline."), null);
}
