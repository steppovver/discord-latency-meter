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
            throw new ArgumentException("Укажите DLM_SERVER в виде wss://домен[:порт] или ws://localhost:порт для проверки.");
        if (string.IsNullOrWhiteSpace(access))
            throw new ArgumentException("Задайте DLM_TOKEN, совпадающий с токеном сервера.");

        string endpoint = Program.Endpoint(mode, selector);
        bool sender = mode == ProbeMode.Capture;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + access);
        socket.Options.AddSubProtocol(Wire.Subprotocol);
        if (!sender)
        {
            var invite = Environment.GetEnvironmentVariable("DLM_INVITE");
            if (invite?.Length != 64 || !invite.All(Uri.IsHexDigit))
                throw new ArgumentException("На B задайте DLM_INVITE приглашением, показанным клиентом A.");
            socket.Options.SetRequestHeader(Wire.InvitationHeader, invite);
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        session.CancelAfter(TimeSpan.FromSeconds(115));
        await socket.ConnectAsync(new Uri(uri, sender ? "/session/a" : "/session/b"), session.Token);
        var welcome = await Wire.ReadMessage(socket, session.Token);
        if (welcome.Kind != "welcome" || welcome.Epoch == Guid.Empty || (sender && welcome.Text?.Length != 64))
            throw new InvalidDataException("Сервер не подтвердил версию сессии.");
        if (sender)
            Console.WriteLine($"Приглашение для B (передайте лично): {welcome.Text}");
        Console.WriteLine("Сессия на одну фразу. Участники подтверждают запись теста. A может содержать звук до Broadcast.");
        Console.WriteLine("Обрабатывается только короткий эталон A. Ctrl+C прерывает пробу.");

        var clientEpoch = new ClientClockEpoch(Guid.NewGuid());
        using var connection = new TrialConnection(socket, new(welcome.Epoch), clientEpoch);
        var sync = connection.Synchronize(session.Token);
        try
        {
            await connection.WarmUp(session.Token);
            return sender
                ? await SendReference(connection, endpoint, clientEpoch, session.Token)
                : await ReceiveReference(connection, endpoint, clientEpoch, session.Token);
        }
        finally
        {
            await session.CancelAsync();
            socket.Abort();
            try { await sync; }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or InvalidDataException)
            {
                // In-flight sync is interrupted when this one-shot session closes.
            }
        }
    }

    private static async Task<int> SendReference(TrialConnection connection, string endpoint, ClientClockEpoch epoch,
        CancellationToken token)
    {
        Console.WriteLine("Ожидание согласия и готовности B…");
        await connection.AwaitStatus("prepared", token);
        Console.WriteLine("Когда приватный звонок идёт, нажмите Enter. Дождитесь сообщения «Говорите».");
        if (await Task.Run(Console.ReadLine).WaitAsync(token) is null)
            throw new ArgumentException("Для запуска A нажмите Enter в интерактивной консоли.");
        await connection.Send(new("arm"), token);
        await connection.AwaitStatus("ready", token);
        var audio = await Capture(ProbeMode.Capture, endpoint, 2, epoch, token,
            () => Console.WriteLine("Говорите: одна короткая фраза, около одной секунды."));
        float[]? samples = null;
        SpeechReference? reference = null;
        byte[]? pcm = null;
        try
        {
            await connection.Send(new("closed"), token);
            samples = SpeechMatcher.Resample(audio.Samples, audio.Timing.SampleRate);
            LocalTimestamp stamp = default;
            reference = SpeechMatcher.SelectReference(samples, start =>
            {
                if (!audio.Timing.TryLocate(start, SpeechMatcher.ReferenceSamples, audio.Samples.Length, out var candidate))
                    return false;
                stamp = candidate;
                return true;
            });
            await connection.AwaitStatus("closed", token);
            var (projection, status) = await connection.Project(stamp, token);
            Console.WriteLine($"Привязка A: {status} | {audio.Timing.EndpointName} | QPC {stamp.Nanoseconds} нс.");
            pcm = Pcm16.Encode(reference.Samples);
            await connection.Upload(new("offer", Projection: projection, Center: reference.CenterSample), pcm, token);
            var outcome = await connection.AwaitStatus("result", token);
            Console.WriteLine($"Результат DSP на B: {outcome.Text}. Оценка и диагностика времени выводятся на B.");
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
        Console.WriteLine("B готов. Ожидание начала пробы от A…");
        await connection.AwaitStatus("armed", token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = Capture(ProbeMode.Loopback, endpoint, 9, epoch, token, () => started.TrySetResult());
        if (await Task.WhenAny(started.Task, capture) == capture)
            await capture;
        await connection.Send(new("ready"), token);
        var audio = await capture;
        byte[]? pcm = null;
        float[]? reference = null, samples = null;
        try
        {
            await connection.Send(new("closed"), token);
            var (metadata, received) = await connection.AwaitReference(token);
            pcm = received;
            reference = Pcm16.Decode(pcm);
            samples = SpeechMatcher.Resample(audio.Samples, audio.Timing.SampleRate);
            var match = SpeechMatcher.Match(reference, samples);
            Program.PrintMatch(match);
            if (match.Found)
            {
                Program.PrintPositions(metadata.Center, match.ReceiverStartSample + SpeechMatcher.ReferenceSamples / 2);
                await PrintDelay(connection, metadata, audio, match, token);
            }
            else
                Console.WriteLine("Односторонняя задержка A → B неизвестна. Совпадение отклонено.");

            await connection.Send(new("result", Text: match.Found ? "Matched" : "Rejected"), token);
            // Give A time to receive the outcome before disconnect cancels the shared session.
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(250, token);
                    await connection.Send(new("status"), token);
                }
            }
            catch (Exception error) when (error is IOException or WebSocketException)
            {
                // A normally closes as soon as it receives the result.
            }
            return match.Found ? 0 : 4;
        }
        finally
        {
            if (pcm is not null)
                Array.Clear(pcm);
            if (reference is not null)
                Array.Clear(reference);
            if (samples is not null && samples != audio.Samples)
                Array.Clear(samples);
            Array.Clear(audio.Samples);
        }
    }

    private static async Task PrintDelay(TrialConnection connection, Message metadata, AudioRecording audio,
        SpeechMatch match, CancellationToken token)
    {
        if (!audio.Timing.TryLocate(match.ReceiverStartSample, SpeechMatcher.ReferenceSamples, audio.Samples.Length, out var stamp))
        {
            Console.WriteLine("Односторонняя задержка A → B неизвестна. Окно B без непрерывных опор WASAPI.");
            return;
        }
        Console.WriteLine($"Привязка B: {audio.Timing.EndpointName} | QPC {stamp.Nanoseconds} нс.");
        var (projection, status) = await connection.Project(stamp, token);
        if (metadata.Projection is not { } a || projection is not { } b)
        {
            Console.WriteLine($"Односторонняя задержка A → B неизвестна. Карта A: {metadata.Text ?? "Ready"}, B: {status}.");
            return;
        }
        var measured = ClockDelay.TryMeasure(a, b, out var delay);
        if (measured != ClockProjectionStatus.Success)
        {
            Console.WriteLine($"Односторонняя задержка A → B неизвестна. Сведение часов: {measured}.");
            return;
        }
        if (delay.LowerNanoseconds <= 0 || delay.UpperNanoseconds > 3_000_000_000)
        {
            Console.WriteLine("Односторонняя задержка A → B неизвестна. Сетевой интервал выходит за допустимые 0–3000 мс.");
            return;
        }

        const double nsPerMs = 1_000_000;
        double point = Math.Round((double)delay.EstimateNanoseconds / (5 * nsPerMs)) * 5;
        double lower = Math.Floor((double)delay.LowerNanoseconds / nsPerMs);
        double upper = Math.Ceiling((double)delay.UpperNanoseconds / nsPerMs);
        Console.WriteLine($"Экспериментальная оценка A → B (метка микрофона → метка loopback): около {point:F0} мс.");
        Console.WriteLine($"Условные границы для выбранных кадров, только модель часов: [{lower:F0}; {upper:F0}] мс.");
        Console.WriteLine("Полная неопределённость неизвестна: DSP и смещения аудиометок требуют полевой проверки.");
    }

    private static Task<AudioRecording> Capture(ProbeMode mode, string endpoint, int seconds, ClientClockEpoch epoch,
        CancellationToken token, Action started) => Task.Factory.StartNew(() =>
        WasapiProbe.Record(mode, endpoint, TimeSpan.FromSeconds(seconds), epoch, Console.Out, token, started),
        token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
