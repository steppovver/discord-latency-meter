using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal sealed record LabOptions(string Mode, int Rounds, string ReportRoot, int PauseMs,
    string? PlaybackDevice, int? VolumePercent)
{
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(25);
    public bool SaveAudio { get; init; }
    public string? PlaybackWaveSha256 { get; init; }
}

internal sealed class LabRun(Uri server, string access, ILabAudio audio, TextWriter output,
    Action<CancellationToken> countdown, string audioOrigin = "WASAPI", bool russian = false)
{
    public async Task<int> Sender(string? code, string endpoint, LabOptions options, Func<CancellationToken, Task>? play,
        CancellationToken user, TrustedPeer? peer = null, LabAdmission? admission = null)
    {
        var report = new LabReport(options.Rounds, options.Mode, options.PauseMs, options.PlaybackDevice, options.VolumePercent,
            audioOrigin) { PlaybackWaveSha256 = options.PlaybackWaveSha256 };
        LabTrialReport? current = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(user);
        lifetime.CancelAfter(TimeSpan.FromSeconds(LabProtocol.SessionSeconds));
        using var socket = admission?.Socket ?? new ClientWebSocket();
        LabFault? disconnected = null;
        try
        {
            if (peer is not null)
            {
                output.WriteLine($"Waiting for consenting trusted receiver '{peer.Name}'.");
                code = await TrustedPair.Discover(server, access, peer, lifetime.Token);
            }
            // Give the paired series its full lifetime after discovery.
            lifetime.CancelAfter(TimeSpan.FromSeconds(LabProtocol.SessionSeconds));
            var welcome = admission?.Welcome ?? await Connect(socket, true, code, lifetime.Token);
            report.RunId = welcome.RunId;
            using var connection = new TrialConnection(socket, new(welcome.Epoch), new(Guid.NewGuid()), lab: true);
            var sync = Monitor(connection, lifetime, fault => disconnected = fault);
            try
            {
                var prepared = await WaitForPeer(connection, "prepared", options.ReadyTimeout, lifetime.Token);
                report.BBuild = prepared.Build ?? throw new InvalidDataException("Missing receiver build.");
                if (options.SaveAudio && !prepared.SaveAudio)
                    throw new LabException("AudioSavingNotConsentedByPeerOrUnsupported");
                await connection.WarmUp(lifetime.Token);
                for (int i = 1; i <= options.Rounds; i++)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    current = new(report.RunId, Guid.NewGuid(), i, DateTimeOffset.UtcNow, options.Mode, LabReport.Build,
                        report.BBuild);
                    report.Trials.Add(current);
                    report.Save(options.ReportRoot);
                    output.WriteLine(russian ? $"Запуск попытки {i}/{options.Rounds}" : $"Trial {i}/{options.Rounds}");
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(LabProtocol.TrialSeconds));
                    using var captureWindow = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                    captureWindow.CancelAfter(TimeSpan.FromSeconds(TrialTiming.SourceDeadlineSeconds));
                    var armed = await connection.Send(new("lab-start", TrialId: current.TrialId, SaveAudio: options.SaveAudio),
                        captureWindow.Token);
                    if (options.SaveAudio && (!armed.SaveAudio || armed.TrialId != current.TrialId))
                        throw new LabException("AudioSavingNotAuthorizedForTrial");
                    await SendTrial(connection, endpoint, play, current, attempt.Token, captureWindow.Token,
                        options.SaveAudio ? options : null);
                    await connection.Send(new("lab-finish", TrialId: current.TrialId), attempt.Token);
                    current.EndedUtc = DateTimeOffset.UtcNow;
                    if (current.B?.Fault is { } fault)
                    {
                        current.Status = "Failed";
                        current.Error = fault;
                        report.Error = new("ReceiverFailed");
                        break;
                    }
                    current.Status = "Completed";
                    if (russian)
                        LabPresentation.PrintAttempt(output, i, current.Outcome!);
                    else
                    {
                        var outcome = current.Outcome!;
                        string latency = outcome.AcceptedDelay is not null ? "accepted" :
                            LabPresentation.Preliminary(outcome) is { } estimate ? $"~{estimate.EstimateMs:0} ms (Preliminary, NOT ACCEPTED)" :
                            "unknown";
                        output.WriteLine($"  DSP {outcome.DspStatus}; clocks {outcome.ClockStatus}; latency {latency}.");
                    }
                    current = null;
                    report.Save(options.ReportRoot);
                    if (i < options.Rounds)
                        await Task.Delay(options.PauseMs, lifetime.Token);
                }
                var result = LabPresentation.Result(report.Trials.Select(t => t.Outcome));
                await connection.Send(new("lab-end", Summary: admission is not null ? result : null), lifetime.Token);
                await WaitForPeer(connection, "acknowledged", TimeSpan.FromSeconds(5), lifetime.Token);
                report.Status = report.Error is null ? "Completed" : "Failed";
                if (russian)
                {
                    output.WriteLine(report.Error is null ? "ИЗМЕРЕНИЕ ЗАВЕРШЕНО" : "СЕРИЯ ЗАВЕРШЕНА ДОСРОЧНО");
                    LabPresentation.Print(output, result);
                }
            }
            finally
            {
                await lifetime.CancelAsync();
                socket.Abort();
                await sync;
            }
        }
        catch (Exception error) when (IsSessionError(error))
        {
            var fault = user.IsCancellationRequested ? new LabFault("Cancelled") : disconnected ?? Describe(error);
            report.Status = fault.Code == "Cancelled" ? "Cancelled" : "Failed";
            report.Error = fault;
            if (current is { Status: "InProgress" })
            {
                current.Status = report.Status;
                current.Error = fault;
                current.EndedUtc = DateTimeOffset.UtcNow;
            }
            output.WriteLine(russian ? Menu.SessionFailure(fault.Code) : $"Lab session ended: {fault.Code}.");
        }
        finally
        {
            report.EndedUtc = DateTimeOffset.UtcNow;
            string reportPath = report.Save(options.ReportRoot);
            output.WriteLine(russian ? $"Отчёт сохранён: {reportPath}" : $"Lab report: {reportPath}");
        }
        return report.Status switch
        {
            "Completed" => 0,
            "Cancelled" => 3,
            _ when report.Error?.Code.EndsWith("Timeout", StringComparison.Ordinal) == true => 3,
            _ => 1
        };
    }

    public async Task<int> Receiver(string endpoint, CancellationToken user, string? audioRoot = null,
        TrustedPeer? peer = null, string? reportRoot = null, LabAdmission? admission = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(user);
        lifetime.CancelAfter(TimeSpan.FromSeconds(LabProtocol.PairingSeconds + LabProtocol.SessionSeconds));
        using var socket = admission?.Socket ?? new ClientWebSocket();
        LabFault? disconnected = null;
        bool failedTrial = false;
        LabResult? summary = null;
        Guid runId = Guid.NewGuid();
        int started = 0, completed = 0;
        string status = "Failed";
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        try
        {
            var welcome = admission?.Welcome ?? await Connect(socket, false, null, lifetime.Token, peer);
            runId = welcome.RunId;
            if (admission is not null)
                output.WriteLine("Участие подтверждено. Подготовка к измерению. Ctrl+C — отмена.");
            else
            {
                if (peer is null)
                    output.WriteLine($"One-time lab pairing code (share privately; expires in {LabProtocol.PairingSeconds} s): {welcome.Text}");
                else
                    output.WriteLine($"Trusted sender '{peer.Name}' can join this session for {LabProtocol.PairingSeconds} s.");
                output.WriteLine("Waiting with audio capture off. Press Ctrl+C to cancel the session.");
            }
            using var connection = new TrialConnection(socket, new(welcome.Epoch), new(Guid.NewGuid()), lab: true);
            var sync = Monitor(connection, lifetime, fault => disconnected = fault);
            try
            {
                await connection.WarmUp(lifetime.Token);
                await connection.Send(new("lab-prepare", Build: LabReport.Build, SaveAudio: audioRoot is not null), lifetime.Token);
                Guid previous = Guid.Empty;
                while (true)
                {
                    var state = await connection.Send(new("lab-status"), lifetime.Token);
                    if (state.Kind == "ended")
                    {
                        await connection.Send(new("lab-ack"), lifetime.Token);
                        status = failedTrial ? "Failed" : "Completed";
                        if (admission is not null && state.Summary is { } result && result.IsValid())
                        {
                            summary = result;
                            LabPresentation.Print(output, result);
                        }
                        return failedTrial ? 1 : 0;
                    }
                    if (state.Kind == "armed" && state.TrialId != Guid.Empty && state.TrialId != previous)
                    {
                        previous = state.TrialId;
                        started++;
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        attempt.CancelAfter(TimeSpan.FromSeconds(LabProtocol.TrialSeconds));
                        failedTrial = !await ReceiveTrial(connection, endpoint, welcome.RunId, previous, started,
                            state.SaveAudio ? audioRoot : null, attempt.Token, lifetime.Token);
                        if (!failedTrial)
                            completed++;
                    }
                    else
                        await Task.Delay(200, lifetime.Token);
                }
            }
            finally
            {
                await lifetime.CancelAsync();
                socket.Abort();
                await sync;
            }
        }
        catch (Exception error) when (IsSessionError(error))
        {
            var fault = user.IsCancellationRequested ? new LabFault("Cancelled") : disconnected ?? Describe(error);
            status = fault.Code;
            output.WriteLine(russian ? Menu.SessionFailure(fault.Code) : $"Lab agent stopped: {fault.Code}.");
            return fault.Code == "Cancelled" || fault.Code.EndsWith("Timeout", StringComparison.Ordinal) ? 3 : 1;
        }
        finally
        {
            if (reportRoot is not null)
                LatestReport.SaveReceiver(reportRoot, runId, status, started, completed, startedUtc, summary);
        }
    }

    private async Task SendTrial(TrialConnection connection, string endpoint, Func<CancellationToken, Task>? play,
        LabTrialReport current, CancellationToken token, CancellationToken captureToken, LabOptions? retention)
    {
        Guid trialId = current.TrialId;
        var state = await WaitForTrial(connection, trialId, "ready", captureToken);
        if (state.Receiver is { } early)
        {
            current.B = early;
            return;
        }

        AudioRecording? recording = null;
        float[]? samples = null;
        SpeechReference? reference = null;
        byte[]? pcm = null;
        try
        {
            recording = await CaptureSource(connection.ClientEpoch, endpoint, play, captureToken, retention is not null);
            var captured = CaptureMetrics(recording);
            current.A = new(captured, null, null, await connection.LabProjection(null, token));
            var closed = await connection.Send(new("closed", TrialId: trialId), token);
            if (closed.Receiver is { Fault: not null } receiverFault)
            {
                current.B = receiverFault;
                return;
            }
            samples = SpeechMatcher.Resample(recording.Samples, recording.Timing.SampleRate);
            LocalTimestamp stamp = default;
            var selected = SpeechMatcher.SelectSpeech(samples.AsSpan(0,
                Math.Min(samples.Length, TrialTiming.SourceSeconds * SpeechMatcher.SampleRate)), start =>
                recording.Timing.TryLocate(start, SpeechMatcher.ReferenceSamples, recording.Samples.Length, out stamp), token);
            reference = selected.Reference;
            var activity = new SourceActivity(selected.Status, selected.AbsoluteActiveMs, selected.NoiseFloorRms,
                selected.ActiveMs, selected.LongestActiveMs, selected.SelectedActiveMs, selected.SelectedLongestActiveMs,
                selected.SelectedWeakestThirdMs, selected.SelectedMinimumModulatedBands);
            current.A = current.A with { Activity = activity };
            if (reference is { } clip)
            {
                current.A = current.A with
                {
                    Reference = new(clip.StartSample, clip.StartSample + clip.Samples.Length, clip.CenterSample)
                };
                pcm = Pcm16.Encode(clip.Samples);
            }
            if (retention is not null)
                output.WriteLine($"Saved local capture: {DiagnosticAudio.Save(retention.ReportRoot, current.RunId, trialId, "a",
                    recording, selected.Status, current.A.Reference, pcm, retention.PlaybackWaveSha256, retention.VolumePercent)}");
            if (captured.ClippedSamples > 0)
                current.Warnings.Add("A microphone reached full scale. Check microphone gain and speaker volume.");
            AddCaptureWarnings("A", captured, current.Warnings);
            if (reference is null)
            {
                if (play is not null)
                    current.Warnings.Add("The microphone did not capture a usable playback reference. Check the physical acoustic path and levels, or try Manual.");
                await connection.Send(new("source-rejected", Text: selected.Status, TrialId: trialId), token);
            }
            else
            {
                state = await WaitForTrial(connection, trialId, "closed", token);
                if (state.Receiver is { } failed)
                {
                    current.B = failed;
                    return;
                }
                var clock = await connection.LabProjection(stamp, token);
                current.A = current.A with { Clock = clock };
                await connection.Upload(new("offer", Projection: clock.Projection, Center: reference.CenterSample, TrialId: trialId),
                    pcm!, token);
            }
            var result = await WaitForTrial(connection, trialId, "result", token);
            current.B = result.Receiver ?? throw new InvalidDataException("Missing receiver diagnostics.");
            if (current.B.Fault is null)
            {
                current.Outcome = LabOutcome.Evaluate(current.A, current.B);
                if (play is not null && reference is not null &&
                    current.Outcome.DspStatus is not ("Matched" or "NonStationary"))
                    current.Warnings.Add("A captured usable speech but B did not match it. Discord echo cancellation or voice gating may suppress playback. Check the route and try Manual.");
                if (current.B.Capture is { } bCapture)
                    AddCaptureWarnings("B", bCapture, current.Warnings);
            }
        }
        catch (LabReceiverFailedException error)
        {
            current.B = error.Receiver;
        }
        finally
        {
            if (pcm is not null)
                Array.Clear(pcm);
            if (reference is not null)
                Array.Clear(reference.Samples);
            if (samples is not null && samples != recording?.Samples)
                Array.Clear(samples);
            recording?.ClearAudio();
        }
    }

    private async Task<AudioRecording> CaptureSource(ClientClockEpoch epoch, string endpoint,
        Func<CancellationToken, Task>? play, CancellationToken token, bool retainChannels)
    {
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = audio.Capture(ProbeMode.Capture, endpoint, epoch, () => started.TrySetResult(), () =>
        {
            if (russian && play is null)
                output.WriteLine("После обратного отсчёта произнесите несколько предложений обычным голосом. Говорите примерно 3–4 секунды.");
            countdown(recording.Token);
        }, recording.Token, retainChannels);
        Task? playback = null;
        try
        {
            if (await Task.WhenAny(started.Task, capture) == capture && !started.Task.IsCompletedSuccessfully)
            {
                await capture;
                throw new InvalidDataException("Microphone capture did not start.");
            }
            output.WriteLine(play is null ? (russian ? "Говорите сейчас." : "Speak now.") :
                (russian ? "Воспроизведение тестовой фразы." : "Playing the test WAV."));
            if (play is not null)
            {
                playback = play(recording.Token);
                if (await Task.WhenAny(playback, capture) == playback)
                    await playback;
            }
            var result = await capture;
            if (playback is not null)
            {
                if (!playback.IsCompleted)
                    throw new LabException("PlaybackExceededCaptureWindow");
                await playback;
            }
            return result;
        }
        catch
        {
            await recording.CancelAsync();
            try { (await capture).ClearAudio(); }
            catch (Exception) { }
            if (playback is not null)
            {
                try { await playback; }
                catch (Exception) { }
            }
            throw;
        }
    }

    private async Task<bool> ReceiveTrial(TrialConnection connection, string endpoint, Guid runId, Guid trialId, int number,
        string? audioRoot, CancellationToken token, CancellationToken session)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(token);
        var capture = audio.Capture(ProbeMode.Loopback, endpoint, connection.ClientEpoch, () => started.TrySetResult(),
            null, recording.Token, audioRoot is not null);
        AudioRecording? received = null;
        byte[]? pcm = null;
        float[]? template = null, samples = null;
        CaptureReport? metrics = null;
        LabClock? clock = null;
        try
        {
            if (await Task.WhenAny(started.Task, capture) == capture && !started.Task.IsCompletedSuccessfully)
            {
                await capture;
                throw new InvalidDataException("Loopback capture did not start.");
            }
            output.WriteLine(russian ? "Захват выхода Discord для текущей попытки." : $"Recording loopback for trial {trialId}.");
            await connection.Send(new("ready", TrialId: trialId), token);
            received = await capture;
            metrics = CaptureMetrics(received);
            if (audioRoot is not null)
                output.WriteLine($"Saved local capture: {DiagnosticAudio.Save(audioRoot, runId, trialId, "b", received)}");
            await connection.Send(new("closed", TrialId: trialId), token);
            var (metadata, bytes) = await connection.AwaitReference(token, trialId);
            pcm = bytes;
            LabDsp dsp;
            LocalTimestamp? marker = null;
            if (pcm is null)
                dsp = new("SourceRejected");
            else if (received.Samples.Length == 0)
                dsp = new("NoReceiverAudio");
            else
            {
                template = Pcm16.Decode(pcm);
                samples = SpeechMatcher.Resample(received.Samples, received.Timing.SampleRate);
                var match = SpeechMatcher.Match(template, samples, token);
                bool scored = match.SourceActiveMs.HasValue && match.Status != "InsufficientSourceActivity";
                dsp = new(match.Status, scored ? match.Score : null, scored ? match.Margin : null, match.SubwindowScores,
                    match.SubwindowSpreadMs, match.Found ? match.ObservedSpreadMs : null, match.PeakRadiusMs,
                    match.PeakTouchesBoundary, match.Found ? match.ReceiverStartSample : null, match.Alignment);
                if (match.Found && received.Timing.TryLocate(match.ReceiverStartSample, SpeechMatcher.ReferenceSamples,
                    received.Samples.Length, out var stamp))
                    marker = stamp;
            }
            clock = await connection.LabProjection(marker, token);
            if (dsp.Status == "Matched" && marker is null)
                clock = clock with { Status = "NoContinuousReceiverTimestamps" };
            var diagnostics = new LabReceiver(LabReport.Build, metrics, dsp, clock);
            await connection.Send(new("result", Text: dsp.Status == "Matched" ? "Matched" : "Rejected",
                TrialId: trialId, Receiver: diagnostics), token);
            if (russian)
                LabPresentation.PrintAttempt(output, number, LabOutcome.Evaluate(diagnostics, metadata.Projection,
                    pcm is null ? metadata.Text : null));
            return true;
        }
        catch (Exception error) when (IsSessionError(error) && !session.IsCancellationRequested)
        {
            await recording.CancelAsync();
            try
            {
                // Close capture before reporting a fatal result, even if a control exchange failed.
                received ??= await capture;
                metrics ??= CaptureMetrics(received);
            }
            catch (Exception) { }
            var fault = Describe(error);
            output.WriteLine(russian ? Menu.SessionFailure(fault.Code) : $"Receiver trial failed: {fault.Code}.");
            await connection.Send(new("lab-fault", TrialId: trialId,
                Receiver: new(LabReport.Build, metrics, null, clock, fault)), session);
            return false;
        }
        finally
        {
            await recording.CancelAsync();
            if (received is null)
            {
                try { received = await capture; }
                catch (Exception) { }
            }
            if (pcm is not null)
                Array.Clear(pcm);
            if (template is not null)
                Array.Clear(template);
            if (samples is not null && samples != received?.Samples)
                Array.Clear(samples);
            received?.ClearAudio();
        }
    }

    private async Task<Message> Connect(ClientWebSocket socket, bool sender, string? code, CancellationToken token,
        TrustedPeer? peer = null)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + access);
        socket.Options.AddSubProtocol(LabProtocol.Subprotocol);
        if (sender)
            socket.Options.SetRequestHeader(LabProtocol.PairingHeader, code);
        if (peer is not null)
        {
            string nonce = Wire.NewSecret();
            socket.Options.SetRequestHeader(LabPairing.LocatorHeader, peer.Locator);
            socket.Options.SetRequestHeader(LabPairing.NonceHeader, nonce);
            socket.Options.SetRequestHeader(LabPairing.ProofHeader, peer.Proof(nonce));
            socket.Options.SetRequestHeader(LabProtocol.PairingHeader, peer.JoinCode(nonce));
        }
        try
        {
            string path = sender ? "/lab/a" : peer is null ? "/lab/b" : LabPairing.ReceiverPath;
            await socket.ConnectAsync(new Uri(server, path), handshake.Token);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.UpgradeRequired or HttpStatusCode.NotFound)
        {
            throw new LabException("IncompatibleLabProtocol");
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            throw new LabException(peer is null ? "PairingDenied" : "IncompatibleTrustedPairing");
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Conflict)
        {
            throw new LabException("TrustedReceiverAlreadyWaiting");
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            throw new LabException("AccessDenied");
        }
        if (socket.SubProtocol != LabProtocol.Subprotocol)
            throw new LabException("IncompatibleLabProtocol");
        var welcome = await Wire.ReadMessage(socket, handshake.Token);
        if (welcome.Kind != "welcome" || welcome.RunId == Guid.Empty || welcome.Epoch == Guid.Empty ||
            !sender && peer is null && (welcome.Text?.Length != 64 || !welcome.Text.All(Uri.IsHexDigit)) ||
            peer is not null && welcome.Text is not null)
            throw new InvalidDataException("Invalid lab welcome.");
        return welcome;
    }

    private static async Task Monitor(TrialConnection connection, CancellationTokenSource lifetime, Action<LabFault> fault)
    {
        try { await connection.Synchronize(lifetime.Token); }
        catch (Exception error) when (IsSessionError(error))
        {
            if (!lifetime.IsCancellationRequested)
            {
                fault(Describe(error));
                await lifetime.CancelAsync();
            }
        }
    }

    private static async Task<Message> WaitForPeer(TrialConnection connection, string phase, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var result = await connection.Send(new("lab-status"), deadline.Token);
                if (result.Kind == phase)
                    return result;
                await Task.Delay(200, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LabException(phase == "prepared" ? "ReceiverReadyTimeout" : "ReceiverEndTimeout");
        }
    }

    private static async Task<Message> WaitForTrial(TrialConnection connection, Guid trialId, string phase, CancellationToken token)
    {
        while (true)
        {
            var status = await connection.Send(new("status", TrialId: trialId), token);
            if (status.Kind == phase || status.Receiver?.Fault is not null)
                return status;
            await Task.Delay(200, token);
        }
    }

    internal static CaptureReport CaptureMetrics(AudioRecording recording)
    {
        double peak = 0, power = 0;
        int clipped = 0;
        foreach (float sample in recording.Samples)
        {
            double magnitude = Math.Abs(sample);
            peak = Math.Max(peak, magnitude);
            power += magnitude * magnitude;
            if (magnitude >= 32767 / 32768d)
                clipped++;
        }
        int count = recording.Samples.Length;
        return new(recording.Timing.EndpointName, recording.Format, 1000d * count / recording.Timing.SampleRate,
            count > 0 ? peak : null, count > 0 ? Math.Sqrt(power / count) : null, clipped, recording.Timing.StreamEpoch.Id,
            recording.Counts);
    }

    private static void AddCaptureWarnings(string role, CaptureReport capture, List<string> warnings)
    {
        if (capture.Wasapi is not { } counts)
            return;
        if (counts.DataDiscontinuities + counts.TimestampErrors + counts.BufferErrors + counts.FrameGaps +
            counts.FrameOverlaps + counts.NonIncreasingQpc > 0)
            warnings.Add($"{role} reported WASAPI continuity or timestamp anomalies.");
        if (counts.NegativeReadAges > 0)
            warnings.Add($"{role} reported negative WASAPI packet read age (diagnostic only).");
    }

    private static bool IsSessionError(Exception error) => error is OperationCanceledException or TimeoutException or
        IOException or WebSocketException or InvalidDataException or InvalidOperationException or COMException or ArgumentException or
        UnauthorizedAccessException or NotSupportedException or JsonException or OverflowException or LabException;

    private static LabFault Describe(Exception error) => error switch
    {
        LabException lab => new(lab.Code),
        OperationCanceledException or TimeoutException => new("DeadlineTimeout"),
        EndOfStreamException or WebSocketException => new("ConnectionLost"),
        COMException com => new("WasapiError", com.HResult),
        InvalidDataException or JsonException => new("InvalidProtocolOrAudioData"),
        IOException or UnauthorizedAccessException => new("FileOrStreamError", error.HResult),
        InvalidOperationException => new("InvalidStateOrAudioDevice"),
        _ => new("LabOperationFailed", error.HResult)
    };

}

internal sealed class LabException(string code) : Exception
{
    public string Code => code;
}
