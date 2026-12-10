using System.Net.WebSockets;
using System.Runtime.InteropServices;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class Menu
{
    internal static async Task<int> Run(SettingsStore store)
    {
        Console.WriteLine("╔══════════════════════════════════════╗");
        Console.WriteLine("║        DISCORD LATENCY METER         ║");
        Console.WriteLine("╚══════════════════════════════════════╝");

        bool first = true;
        while (true)
        {
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += handler;
            try
            {
                if (first)
                {
                    first = false;
                    var initial = store.Load();
                    if (initial.Role is null)
                        await Configure(store, initial, cancel.Token);
                }
                Console.WriteLine();
                Console.WriteLine("1. Начать измерение");
                Console.WriteLine("2. Ожидать измерение");
                Console.WriteLine("3. Последние результаты");
                Console.WriteLine("4. Настройки");
                Console.WriteLine("5. Проверить подключение");
                Console.WriteLine("0. Выход");
                Console.Write("> ");
                switch (Console.ReadLine()?.Trim())
                {
                    case "1":
                        await Sender(store, store.Load(), cancel.Token);
                        break;
                    case "2":
                        await Receiver(store, store.Load(), cancel.Token);
                        break;
                    case "3":
                        LatestReport.Print(store.Reports, Console.Out, russian: true);
                        break;
                    case "4":
                        await Configure(store, store.Load(), cancel.Token);
                        break;
                    case "5":
                        using (var lobby = await Open(store, store.Load(), true, cancel.Token))
                        {
                            if ((await lobby.Send(new("lobby-list"), cancel.Token)).Kind != "lobby-list")
                                throw new InvalidDataException("Сервер не ответил на проверку lobby.");
                            Console.WriteLine("Подключение к серверу работает.");
                        }
                        break;
                    case "0":
                    case null:
                        return 0;
                    default:
                        Console.WriteLine("Выберите пункт меню от 0 до 5.");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine(cancel.IsCancellationRequested ? "Действие отменено." : "Время ожидания истекло.");
            }
            catch (LabException error) { Console.WriteLine(SessionFailure(error.Code)); }
            catch (COMException error)
            {
                Console.WriteLine($"Не удалось открыть аудиоустройство (0x{error.HResult:X8}). Проверьте устройство и разрешения Windows.");
            }
            catch (Exception error) when (error is WebSocketException or EndOfStreamException)
            {
                Console.WriteLine("Соединение с сервером потеряно или истекло время ожидания. Повторите действие из меню.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
            {
                Console.WriteLine($"Не удалось выполнить действие. {error.Message}");
            }
            finally { Console.CancelKeyPress -= handler; }
        }
    }

    private static async Task Configure(SettingsStore store, LabSettings settings, CancellationToken token)
    {
        string choice = SetupCli.Choice("Настройка: 1 — A (отправитель), 2 — B (получатель), 0 — назад",
            settings.Role == "b" ? "2" : "1", "1", "2", "0");
        if (choice != "0")
            await ConfigureRole(store, settings, choice == "1", change: settings.Role is not null, token);
    }

    private static async Task<LabSettings> ConfigureRole(SettingsStore store, LabSettings settings, bool sender,
        bool change, CancellationToken token)
    {
        if (sender)
        {
            var a = settings.A;
            var mic = Pick("Микрофон Discord на A (CABLE Output)", ProbeMode.Capture, a?.Microphone, "CABLE Output");
            var output = Pick("Выход для тестовой фразы (CABLE Input)", ProbeMode.Loopback, a?.Output, "CABLE Input");
            SavedWave? wave = null;
            string path = a?.Wave?.Path ?? store.WavePath;
            if (File.Exists(path))
            {
                try
                {
                    var existing = SetupAudio.Validate(path, token);
                    if (a?.Wave is null || existing.Sha256 == a.Wave.Sha256)
                    {
                        wave = existing;
                        Console.WriteLine("Используется сохранённая тестовая фраза.");
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException) { }
            }
            if (change && wave is not null &&
                SetupCli.Choice("Тестовая фраза: 1 — оставить, 2 — заменить", "1", "1", "2") == "2")
                wave = null;
            wave ??= await SetupAudio.Configure(store, token, russian: true);
            int rounds = a?.Rounds ?? 3;
            int volume = a?.Volume ?? LabPlayback.DefaultVolumePercent;
            if (change)
            {
                rounds = Number("Число попыток", rounds, 1, LabProtocol.MaximumRounds);
                volume = Number("Громкость, %", volume, 1, LabPlayback.MaximumVolumePercent);
            }
            settings = settings with { Role = "a", A = new(mic, output, "playback", volume, rounds, a?.PauseMs ?? 1500, wave) };
        }
        else
        {
            settings = settings with { Role = "b", B = Pick("Выход Discord на B (WASAPI loopback)", ProbeMode.Loopback, settings.B) };
        }
        store.Save(settings);
        Console.WriteLine("Настройки сохранены для этого пользователя Windows.");
        return settings;

        SavedEndpoint Pick(string label, ProbeMode mode, SavedEndpoint? previous, string? preferred = null) =>
            !change && previous is not null && WasapiProbe.List(mode).Any(d => d.Id == previous.Id) ? previous :
                Device(label, mode, previous, preferred);
    }

    internal static SavedEndpoint Device(string label, ProbeMode mode, SavedEndpoint? previous = null, string? preferred = null)
    {
        var devices = WasapiProbe.List(mode);
        if (devices.Count == 0)
            throw new InvalidOperationException("Подключите или включите нужное устройство в Windows.");
        Console.WriteLine(label);
        int fallback = 1;
        for (int i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            Console.WriteLine($"  {i + 1}. {device.Name}");
            if (device.Id == previous?.Id || previous is null &&
                preferred is not null && device.Name.Contains(preferred, StringComparison.OrdinalIgnoreCase))
                fallback = i + 1;
        }
        var selected = devices[Number("Номер устройства", fallback, 1, devices.Count) - 1];
        return new(selected.Id, selected.Name);
    }

    private static int Number(string label, int? fallback, int min, int max)
    {
        while (true)
        {
            if (int.TryParse(SetupCli.Prompt($"{label} ({min}–{max})", fallback?.ToString()), out int value) &&
                value >= min && value <= max)
                return value;
        }
    }

    internal static LobbyReceiver? Choose(LobbyReceiver[] receivers, Func<int> select)
    {
        if (receivers.Length < 2)
            return receivers.SingleOrDefault();
        int picked = select();
        return picked == 0 ? null : receivers[picked - 1];
    }

    private static async Task Sender(SettingsStore store, LabSettings settings, CancellationToken token)
    {
        if (!SenderReady(settings.A))
            settings = await ConfigureRole(store, settings, true, change: false, token);
        var a = settings.A!;
        using var player = new LabPlayback(a.Wave!.Path, a.Volume);
        if (player.WaveSha256 != a.Wave.Sha256)
            throw new InvalidDataException("Тестовый WAV изменился. Укажите его заново в настройках.");
        Console.WriteLine("Откройте приватный звонок Discord. Убедитесь, что все участники согласны на тестовый захват.");
        Console.WriteLine("На A Discord должен слушать выбранный микрофон. B подтвердит участие перед захватом.");
        using var lobby = await Open(store, settings, true, token);
        while (true)
        {
            var list = await lobby.Send(new("lobby-list"), token);
            if (list.Kind != "lobby-list" || list.Lobby is not { } receivers)
                throw new InvalidDataException("Сервер не вернул список получателей.");
            if (receivers.Length == 0)
            {
                Console.WriteLine("Получателей пока нет. Попросите друга выбрать «Ожидать измерение».");
                if (SetupCli.Choice("1 — обновить список, 0 — в меню", "1", "1", "0") == "0")
                    return;
                continue;
            }

            var target = Choose(receivers, () =>
            {
                for (int i = 0; i < receivers.Length; i++)
                    Console.WriteLine($"  {i + 1}. {receivers[i].Name}");
                return Number("Выберите получателя (0 — в меню)", null, 0, receivers.Length);
            });
            if (target is null)
                return;

            var reply = await lobby.Send(new("lobby-request", Text: ComputerName(), RunId: target.Id), token);
            if (reply.Kind == "lobby-unavailable")
            {
                Console.WriteLine("Получатель уже занят или отключился. Обновляю список.");
                continue;
            }
            if (reply.Kind != "lobby-pending")
                throw new InvalidDataException("Сервер не принял запрос.");
            Console.WriteLine($"Запрос отправлен на {target.Name}. Ждём согласия. Ctrl+C — отмена.");
            do
            {
                await Task.Delay(250, token);
                reply = await lobby.Send(new("lobby-status"), token);
            } while (reply.Kind == "lobby-pending");
            if (reply.Kind != "welcome")
            {
                Console.WriteLine(reply.Kind switch
                {
                    "lobby-declined" => "Получатель отказался от измерения.",
                    "lobby-expired" => "Получатель не ответил вовремя.",
                    _ => "Получатель отключился. Повторите действие из меню."
                });
                return;
            }

            Console.WriteLine("Участие подтверждено. Подготовка к измерению.");
            await RunLab(store, settings).Sender(null, a.Microphone.Id,
                new("playback", a.Rounds, store.Reports, a.PauseMs, a.Output!.Name, a.Volume)
                { PlaybackWaveSha256 = player.WaveSha256 }, ct => player.Play(a.Output.Id, ct), token,
                admission: lobby.Admit(reply));
            return;
        }
    }

    private static bool SenderReady(SenderSettings? a) => a is { Wave: not null, Output: not null } &&
        File.Exists(a.Wave.Path) && Active(ProbeMode.Capture, a.Microphone) && Active(ProbeMode.Loopback, a.Output);

    private static bool Active(ProbeMode mode, SavedEndpoint? endpoint) =>
        endpoint is not null && WasapiProbe.List(mode).Any(d => d.Id == endpoint.Id);

    private static async Task Receiver(SettingsStore store, LabSettings settings, CancellationToken token)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("Откройте EXE в обычном окне, чтобы подтвердить участие с клавиатуры.");
        if (!Active(ProbeMode.Loopback, settings.B))
            settings = await ConfigureRole(store, settings, false, change: false, token);

        using var lobby = await Open(store, settings, false, token);
        var state = await lobby.Send(new("lobby-register", Text: ComputerName()), token);
        if (state.Kind != "lobby-waiting")
            throw new InvalidDataException("Список получателей заполнен. Повторите попытку позже.");
        Console.WriteLine($"Ожидание подключения ({ComputerName()}, до {LobbyProtocol.WaitSeconds / 60} мин). Ctrl+C — отмена.");
        Guid offered = Guid.Empty;
        while (true)
        {
            await Task.Delay(250, token);
            state = await lobby.Send(new("lobby-status"), token);
            if (state.Kind != "lobby-offer")
            {
                if (offered != Guid.Empty)
                    Console.WriteLine("Запрос закрыт. Ожидание подключения.");
                offered = Guid.Empty;
                continue;
            }
            if (state.RunId != offered)
            {
                while (Console.KeyAvailable)
                    Console.ReadKey(intercept: true);
                offered = state.RunId;
                Console.WriteLine($"ПК «{state.Text}» запрашивает измерение. Разрешить захват звука с выбранного выхода Discord?");
                Console.WriteLine("Y / Д — разрешить, N / Н — отказать.");
            }
            if (!Console.KeyAvailable)
                continue;
            if (ConsentAnswer(Console.ReadKey(intercept: true).KeyChar) is not { } allow)
                continue;
            state = await lobby.Send(new(allow ? "lobby-accept" : "lobby-decline", RunId: offered), token);
            if (state.Kind == "welcome" && allow)
                await RunLab(store, settings).Receiver(settings.B!.Id, token, reportRoot: store.Reports, admission: lobby.Admit(state));
            else
                Console.WriteLine(state.Kind == "lobby-declined" ? "Участие отклонено." : "Запрос уже закрыт.");
            return;
        }
    }

    internal static bool? ConsentAnswer(char key) => char.ToLowerInvariant(key) switch
    {
        'y' or 'д' => true,
        'n' or 'н' => false,
        _ => null
    };

    private static string ComputerName()
    {
        string name = new(Environment.MachineName.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').Take(48).ToArray());
        return name.Length == 0 ? "Windows PC" : name;
    }

    private static async Task<LobbyClient> Open(SettingsStore store, LabSettings settings, bool sender, CancellationToken token)
    {
        (Uri server, string access) = store.Connection(settings);
        var lobby = new LobbyClient();
        try
        {
            await lobby.Open(server, access, sender, token);
            return lobby;
        }
        catch
        {
            lobby.Dispose();
            throw;
        }
    }

    private static LabRun RunLab(SettingsStore store, LabSettings settings)
    {
        (Uri server, string access) = store.Connection(settings);
        return new(server, access, new LabAudio(), Console.Out, LabCli.Countdown, russian: true);
    }

    internal static string SessionFailure(string code) => code switch
    {
        "AccessDenied" => "Сервер отклонил доступ. Проверьте сохранённое переопределение или версию EXE.",
        "LobbyUnsupported" => "Сервер пока не поддерживает список участников.",
        "Cancelled" => "Измерение отменено.",
        "PeerDisconnected" or "ConnectionLost" => "Связь с другим участником потеряна.",
        "DeadlineTimeout" => "Истекло время ожидания. Повторите измерение из меню.",
        "WasapiError" or "InvalidStateOrAudioDevice" => "Сбой аудиоустройства. Проверьте подключение и настройки Windows.",
        _ => $"Измерение прервано ({code}). Подробности в отчёте."
    };
}
