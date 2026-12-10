using System.Net;
using System.Net.WebSockets;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class DiscordTrial
{
    public static async Task<int> Run(ProbeMode mode, string selector, CancellationToken userToken)
    {
        var address = Environment.GetEnvironmentVariable("DLM_SERVER");
        var access = Environment.GetEnvironmentVariable("DLM_TOKEN");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)))
            throw new ArgumentException("Set DLM_SERVER to wss://host[:port] or use ws://localhost:port for local testing.");
        if (string.IsNullOrWhiteSpace(access))
            throw new ArgumentException("Set DLM_TOKEN to the server's access token.");

        string endpoint = Program.Endpoint(mode, selector);
        bool sender = mode == ProbeMode.Capture;
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + access);
        socket.Options.AddSubProtocol(Wire.Subprotocol);
        if (!sender)
        {
            var invite = Environment.GetEnvironmentVariable("DLM_INVITE");
            if (invite?.Length != 64 || !invite.All(Uri.IsHexDigit))
                throw new ArgumentException("On B, set DLM_INVITE to the invitation shown by client A.");
            socket.Options.SetRequestHeader(Wire.InvitationHeader, invite);
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        session.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ClientSeconds));
        Message welcome;
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds));
            try
            {
                await socket.ConnectAsync(new Uri(uri, sender ? "/session/a" : "/session/b"), handshake.Token);
            }
            catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UpgradeRequired)
            {
                throw new InvalidDataException("This trial requires DelayMeter protocol v2. Update the server and use the same client version on A and B.");
            }
            welcome = await Wire.ReadMessage(socket, handshake.Token);
        }
        if (welcome.Kind != "welcome" || welcome.Epoch == Guid.Empty || (sender && welcome.Text?.Length != 64))
            throw new InvalidDataException("The server did not confirm the session version.");
        if (sender)
            Console.WriteLine($"Invitation for B (share privately): {welcome.Text}");
        Console.WriteLine("This session records one test phrase with both participants' consent. A's recording may contain audio before NVIDIA Broadcast processing.");
        Console.WriteLine("Only the short reference clip from A is sent. Press Ctrl+C to cancel the trial.");

        var clientEpoch = new ClientClockEpoch(Guid.NewGuid());
        using var connection = new TrialConnection(socket, new(welcome.Epoch), clientEpoch);
        var sync = connection.Synchronize(session.Token);
        var trial = RunTrial();
        try
        {
            if (await Task.WhenAny(trial, sync) == sync)
                await sync;
            return await trial;
        }
        finally
        {
            await session.CancelAsync();
            socket.Abort();
            try { await Task.WhenAll(trial, sync); }
            catch (Exception)
            {
                // Preserve the outcome above while both tasks finish releasing their resources.
            }
        }

        async Task<int> RunTrial()
        {
            await connection.WarmUp(session.Token);
            return sender
                ? await SendReference(connection, endpoint, clientEpoch, session.Token)
                : await ReceiveReference(connection, endpoint, clientEpoch, session.Token);
        }
    }

    private static async Task<int> SendReference(TrialConnection connection, string endpoint, ClientClockEpoch epoch,
        CancellationToken token)
    {
        Console.WriteLine("Waiting for B to consent and get ready...");
        await connection.AwaitStatus("prepared", token);
        Console.WriteLine("Once the private call is active, press Enter and wait for the 'Speak now' prompt.");
        if (await Task.Run(Console.ReadLine).WaitAsync(token) is null)
            throw new ArgumentException("Press Enter in an interactive console to start the trial on A.");
        AudioRecording audio;
        using (var startWindow = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            startWindow.CancelAfter(TimeSpan.FromSeconds(TrialTiming.SourceDeadlineSeconds));
            try
            {
                await connection.Send(new("arm"), startWindow.Token);
                Console.WriteLine("Waiting for B to start recording before the countdown...");
                await connection.AwaitStatus("ready", startWindow.Token);
                audio = await Capture(ProbeMode.Capture, endpoint, TrialTiming.SourceSeconds, epoch, startWindow.Token,
                    () => Console.WriteLine("Speak now: say one natural, non-repeating phrase for 3 to 4 seconds."),
                    () => Countdown(startWindow.Token));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The capture sequence timed out. Start a new trial when both devices are ready.");
            }
        }
        float[]? samples = null;
        SpeechReference? reference = null;
        byte[]? pcm = null;
        try
        {
            await connection.Send(new("closed"), token);
            samples = SpeechMatcher.Resample(audio.Samples, audio.Timing.SampleRate);
            LocalTimestamp stamp = default;
            var selection = SpeechMatcher.SelectSpeech(samples.AsSpan(0,
                Math.Min(samples.Length, TrialTiming.SourceSeconds * SpeechMatcher.SampleRate)), start =>
            {
                if (!audio.Timing.TryLocate(start, SpeechMatcher.ReferenceSamples, audio.Samples.Length, out var candidate))
                    return false;
                stamp = candidate;
                return true;
            }, token);
            reference = selection.Reference;
            Program.PrintSelection(selection, 1000d * audio.Samples.Length / audio.Timing.SampleRate);
            if (reference is null)
            {
                await connection.Send(new("source-rejected", Text: selection.Status), token);
                await connection.AwaitStatus("result", token);
                return 4;
            }
            await connection.AwaitStatus("closed", token);
            var (projection, status) = await connection.Project(stamp, token);
            Console.WriteLine($"A audio timestamp: {audio.Timing.EndpointName} | QPC {stamp.Nanoseconds} ns.");
            Console.WriteLine($"A marker clock map: {status}.");
            if (projection is { } projected)
                PrintClockUncertainty("A", projected);
            pcm = Pcm16.Encode(reference.Samples);
            await connection.Upload(new("offer", Projection: projection, Center: reference.CenterSample), pcm, token);
            var outcome = await connection.AwaitStatus("result", token);
            Console.WriteLine($"DSP result on B: {outcome.Text}. See B for the latency estimate and timing diagnostics.");
            return outcome.Text == "Matched" ? 0 : 4;
        }
        finally
        {
            if (pcm is not null)
                Array.Clear(pcm);
            if (reference is not null)
                Array.Clear(reference.Samples);
            if (samples is not null && samples != audio.Samples)
                Array.Clear(samples);
            Array.Clear(audio.Samples);
        }
    }

    private static async Task<int> ReceiveReference(TrialConnection connection, string endpoint, ClientClockEpoch epoch,
        CancellationToken token)
    {
        await connection.Send(new("prepare"), token);
        Console.WriteLine("B is ready. Waiting for A to start the trial...");
        await connection.AwaitStatus("armed", token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(token);
        var capture = Capture(ProbeMode.Loopback, endpoint, TrialTiming.ReceiverSeconds, epoch, recording.Token,
            () => started.TrySetResult());
        AudioRecording? audio = null;
        byte[]? pcm = null;
        float[]? reference = null, samples = null;
        try
        {
            if (await Task.WhenAny(started.Task, capture) == capture)
                audio = await capture;
            await connection.Send(new("ready"), token);
            audio ??= await capture;
            await connection.Send(new("closed"), token);
            var (metadata, received) = await connection.AwaitReference(token);
            if (received is null)
            {
                Console.WriteLine($"One-way latency A to B is unknown. A rejected the source: {metadata.Text}. See A for activity diagnostics.");
                await connection.Send(new("result", Text: "Rejected"), token);
                return 4;
            }
            pcm = received;
            reference = Pcm16.Decode(pcm);
            samples = SpeechMatcher.Resample(audio.Samples, audio.Timing.SampleRate);
            var match = SpeechMatcher.Match(reference, samples, token);
            Program.PrintMatch(match);
            if (match.Found)
            {
                Program.PrintPositions(metadata.Center, match.ReceiverStartSample + SpeechMatcher.ReferenceSamples / 2);
                await PrintDelay(connection, metadata, audio, match, token);
            }
            else
                Console.WriteLine("One-way latency A to B is unknown. The match was rejected.");

            await connection.Send(new("result", Text: match.Found ? "Matched" : "Rejected"), token);
            return match.Found ? 0 : 4;
        }
        finally
        {
            if (pcm is not null)
                Array.Clear(pcm);
            if (reference is not null)
                Array.Clear(reference);
            if (samples is not null && samples != audio?.Samples)
                Array.Clear(samples);
            await recording.CancelAsync();
            if (audio is null)
            {
                try { audio = await capture; }
                catch (Exception) { /* Preserve the original outcome. */ }
            }
            if (audio is not null)
                Array.Clear(audio.Samples);
        }
    }

    private static async Task PrintDelay(TrialConnection connection, Message metadata, AudioRecording audio,
        SpeechMatch match, CancellationToken token)
    {
        if (metadata.Projection is { } sender)
            PrintClockUncertainty("A", sender);
        if (!audio.Timing.TryLocate(match.ReceiverStartSample, SpeechMatcher.ReferenceSamples, audio.Samples.Length, out var stamp))
        {
            Console.WriteLine("One-way latency A to B is unknown. B's window has no continuous WASAPI timestamps.");
            return;
        }
        Console.WriteLine($"B audio timestamp: {audio.Timing.EndpointName} | QPC {stamp.Nanoseconds} ns.");
        var (projection, status) = await connection.Project(stamp, token);
        Console.WriteLine($"B marker clock map: {status}.");
        if (projection is { } receiver)
            PrintClockUncertainty("B", receiver);
        if (metadata.Projection is not { } a || projection is not { } b)
        {
            string senderStatus = metadata.Projection.HasValue ? "Success" : "SenderClockUnavailable (see A's marker clock map)";
            string receiverStatus = projection.HasValue ? "Success" : "ReceiverClockUnavailable (see B's marker clock map)";
            Console.WriteLine($"One-way latency A to B is unknown. Clock projection status: A {senderStatus}, B {receiverStatus}.");
            return;
        }
        var measured = ClockDelay.TryMeasure(a, b, out var delay, out var diagnostics);
        if (diagnostics.CombinedWidthNanoseconds is { } width)
            Console.WriteLine($"Combined clock interval width: {(decimal)width / 1_000_000:F6} ms " +
                $"(limit {ClockDelay.MaximumCombinedWidthNanoseconds / 1_000_000} ms).");
        if (measured != ClockProjectionStatus.Success)
        {
            Console.WriteLine($"One-way latency A to B is unknown. Clock alignment status: {measured} ({diagnostics.Rejection}).");
            return;
        }
        if (delay.LowerNanoseconds <= 0 || delay.UpperNanoseconds > TrialTiming.MaximumDelaySeconds * 1_000_000_000L)
        {
            Console.WriteLine("One-way latency A to B is unknown. The clock interval must be entirely within (0, 3000] ms.");
            return;
        }

        const double nsPerMs = 1_000_000;
        double point = Math.Round((double)delay.EstimateNanoseconds / (5 * nsPerMs)) * 5;
        double lower = Math.Floor((double)delay.LowerNanoseconds / nsPerMs);
        double upper = Math.Ceiling((double)delay.UpperNanoseconds / nsPerMs);
        Console.WriteLine($"Experimental latency estimate A to B (microphone timestamp to Loopback timestamp): about {point:F0} ms.");
        Console.WriteLine($"Conditional bounds for the selected frames, clock model only: [{lower:F0}; {upper:F0}] ms.");
        Console.WriteLine("Total uncertainty is unknown. DSP and audio timestamp offsets need field validation.");
    }

    private static void PrintClockUncertainty(string role, ServerTimeProjection projection)
    {
        decimal below = ((decimal)projection.Estimate.Nanoseconds - projection.Lower.Nanoseconds) / 1_000_000;
        decimal above = ((decimal)projection.Upper.Nanoseconds - projection.Estimate.Nanoseconds) / 1_000_000;
        Console.WriteLine($"{role} marker clock uncertainty: -{below:F6}/+{above:F6} ms from the estimate, " +
            $"full width {below + above:F6} ms | server epoch={projection.Estimate.Epoch.Id}.");
    }

    private static void Countdown(CancellationToken token)
    {
        Console.WriteLine("Get ready. Speak after the prompt.");
        for (int seconds = TrialTiming.CountdownSeconds; seconds > 0; seconds--)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine(seconds);
            if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                token.ThrowIfCancellationRequested();
        }
    }

    private static Task<AudioRecording> Capture(ProbeMode mode, string endpoint, int seconds, ClientClockEpoch epoch,
        CancellationToken token, Action started, Action? beforeStart = null) => Task.Factory.StartNew(() =>
        WasapiProbe.Record(mode, endpoint, TimeSpan.FromSeconds(seconds), epoch, Console.Out, token, started, beforeStart),
        token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
