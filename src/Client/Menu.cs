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

        while (true)
        {
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += handler;
            try
            {
                Console.WriteLine();
                Console.WriteLine("1. Измерить задержку моего голоса");
                Console.WriteLine("2. Измерить задержку собеседника");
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
        Console.WriteLine("1. Микрофон для живого голоса");
        Console.WriteLine("2. Устройства и WAV для тестовой записи");
        Console.WriteLine("3. Выход Discord для захвата голоса собеседника");
        Console.WriteLine("4. Адрес сервера и токен");
        switch (SetupCli.Choice("Пункт настроек (0 — назад)", "0", "0", "1", "2", "3", "4"))
        {
            case "1":
                store.Save(settings.WithSender(ConfigureManual(settings, change: true)));
                break;
            case "2":
                store.Save(settings.WithSender(await ConfigurePlayback(store, settings, change: true, token)));
                break;
            case "3":
                store.Save(settings with { Role = "b", B = Device(ReceiverDevice, ProbeMode.Loopback, settings.B) });
                break;
            case "4":
                string server = SettingsStore.ParseServer(SetupCli.Prompt("Адрес сервера (wss://…)",
                    settings.Server ?? Environment.GetEnvironmentVariable("DLM_SERVER") ?? ReleaseDefaults.Server)).AbsoluteUri;
                store.SetToken(SetupCli.Secret("Токен доступа"));
                store.Save(settings with { Server = server });
                break;
            default:
                return;
        }
        Console.WriteLine("Настройки сохранены для этого пользователя Windows.");
    }

    private const string ReceiverDevice = "Выберите устройство, в котором слышите Discord (WASAPI loopback).";

    private static readonly string[] KnownVirtualNames = ["CABLE", "VB-Audio", "VoiceMeeter", "NVIDIA Broadcast", "Virtual"];

    internal static SenderSettings SelectManual(LabSettings settings, IReadOnlyList<AudioEndpoint> devices, bool change,
        Func<IReadOnlyList<AudioEndpoint>, SavedEndpoint?, SavedEndpoint> pick)
    {
        var microphones = devices.Where(device => !KnownVirtualNames.Any(name =>
            device.Name.Contains(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        var saved = settings.SenderFor("manual");
        if (!change && settings.ManualA is { } manual && microphones.Any(d => d.Id == manual.Microphone.Id))
            return manual;
        if (microphones.Length == 0)
            throw new InvalidOperationException("Подключите или включите физический микрофон в Windows.");
        var mic = pick(microphones, saved?.Microphone);
        return new(mic, null, "manual", LabPlayback.DefaultVolumePercent, saved?.Rounds ?? 3, saved?.PauseMs ?? 1500, null);
    }

    private static SenderSettings ConfigureManual(LabSettings settings, bool change) =>
        SelectManual(settings, WasapiProbe.List(ProbeMode.Capture), change, (devices, previous) =>
            Device("Выберите физический микрофон, через который вы говорите в Discord.", devices, previous));

    private static async Task<SenderSettings> ConfigurePlayback(SettingsStore store, LabSettings settings,
        bool change, CancellationToken token)
    {
        var a = settings.SenderFor("playback");
        var mic = Pick("Микрофон Discord на A (CABLE Output)", ProbeMode.Capture, a?.Microphone);
        var output = Pick("Выход для тестовой фразы (CABLE Input)", ProbeMode.Loopback, a?.Output);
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
        return new(mic, output, "playback", volume, rounds, a?.PauseMs ?? 1500, wave);

        SavedEndpoint Pick(string label, ProbeMode mode, SavedEndpoint? previous)
        {
            var devices = CableDevices(mode);
            if (devices.Length == 0)
                throw new InvalidOperationException("Для тестовой записи нужны CABLE Input и CABLE Output. Выберите живой голос для обычного микрофона.");
            return !change && devices.Any(d => d.Id == previous?.Id) ? previous! : Device(label, devices, previous);
        }
    }

    internal static SavedEndpoint Device(string label, ProbeMode mode, SavedEndpoint? previous = null) =>
        Device(label, WasapiProbe.List(mode), previous);

    private static SavedEndpoint Device(string label, IReadOnlyList<AudioEndpoint> devices, SavedEndpoint? previous)
    {
        if (devices.Count == 0)
            throw new InvalidOperationException("Подключите или включите нужное устройство в Windows.");
        Console.WriteLine(label);
        int fallback = 1;
        for (int i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            Console.WriteLine($"  {i + 1}. {device.Name}");
            if (device.Id == previous?.Id)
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
        Console.WriteLine("1. Живой голос — говорить в обычный микрофон");
        Console.WriteLine("2. Тестовая запись — автоматическое воспроизведение WAV/TTS");
        string mode = SetupCli.Choice("Режим измерения (0 — назад)",
            settings.LastSenderMode == "playback" ? "2" : "1", "0", "1", "2");
        if (mode == "0")
            return;
        var savedPlayback = settings.SenderFor("playback");
        bool playback = mode == "2";
        var a = !playback ? ConfigureManual(settings, change: false) :
            PlaybackReady(savedPlayback) ? savedPlayback! : await ConfigurePlayback(store, settings, change: false, token);
        settings = settings.WithSender(a);
        store.Save(settings);
        using var player = playback ? new LabPlayback(a.Wave!.Path, a.Volume) : null;
        if (player is not null && player.WaveSha256 != a.Wave!.Sha256)
            throw new InvalidDataException("Тестовый WAV изменился. Укажите его заново в настройках.");
        Console.WriteLine("Откройте приватный звонок Discord. Убедитесь, что все участники согласны на тестовый захват.");
        Console.WriteLine($"Вход Discord и микрофон для захвата: {a.Microphone.Name}. B подтвердит участие перед захватом.");
        using var lobby = await Open(store, settings, true, token);
        while (true)
        {
            var list = await lobby.Send(new("lobby-list"), token);
            if (list.Kind != "lobby-list" || list.Lobby is not { } receivers)
                throw new InvalidDataException("Сервер не вернул список получателей.");
            if (receivers.Length == 0)
            {
                Console.WriteLine("Получателей пока нет. Попросите друга выбрать «Измерить задержку собеседника».");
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
            Console.WriteLine($"Получатель: {target.Name}. Для каждой попытки разрешите захват тестовой речи и передачу короткого эталона.");
            if (SetupCli.Choice("1 — согласен, 0 — в меню", "0", "0", "1") != "1")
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
            await RunLab(store, settings).Sender(null, a.Microphone.Id, SenderOptions(a, store.Reports, player),
                player is null ? null : ct => player.Play(a.Output!.Id, ct), token, admission: lobby.Admit(reply));
            return;
        }
    }

    internal static LabOptions SenderOptions(SenderSettings sender, string reports, LabPlayback? player) =>
        new(sender.Mode, sender.Rounds, reports, sender.PauseMs, player is null ? null : sender.Output?.Name,
            player is null ? null : sender.Volume) { PlaybackWaveSha256 = player?.WaveSha256 };

    private static AudioEndpoint[] CableDevices(ProbeMode mode) => WasapiProbe.List(mode).Where(device =>
        device.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) &&
        device.Name.Contains(mode == ProbeMode.Capture ? "Output" : "Input", StringComparison.OrdinalIgnoreCase)).ToArray();

    private static bool PlaybackReady(SenderSettings? sender) => sender is { Wave: not null, Output: not null } &&
        File.Exists(sender.Wave.Path) && CableDevices(ProbeMode.Capture).Any(d => d.Id == sender.Microphone.Id) &&
        CableDevices(ProbeMode.Loopback).Any(d => d.Id == sender.Output.Id);

    private static bool Active(ProbeMode mode, SavedEndpoint? endpoint) =>
        endpoint is not null && WasapiProbe.List(mode).Any(d => d.Id == endpoint.Id);

    private static async Task Receiver(SettingsStore store, LabSettings settings, CancellationToken token)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("Откройте EXE в обычном окне, чтобы подтвердить участие с клавиатуры.");
        var endpoint = Active(ProbeMode.Loopback, settings.B) ? settings.B! :
            Device(ReceiverDevice, ProbeMode.Loopback, settings.B);
        if (settings.Role != "b" || settings.B != endpoint)
            store.Save(settings = settings with { Role = "b", B = endpoint });

        Console.WriteLine($"Захват выхода Discord: {endpoint.Name}.");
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
                await RunLab(store, settings).Receiver(endpoint.Id, token, reportRoot: store.Reports, admission: lobby.Admit(state));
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
