# Быстрый запуск Discord Latency Meter

Один архив Windows x64 подходит для обоих ПК. Распакуйте его и откройте PowerShell в папке с `DelayMeter.exe`. Все проверки ниже используют обычный Discord. У Discord и измерителя свои точки захвата.

## Подготовка Windows

```powershell
$meter = (Resolve-Path .\DelayMeter.exe).Path
& $meter self-test
& $meter list mic
& $meter list loopback
$mic = Read-Host 'Номер или ID физического микрофона из list mic'
$out = Read-Host 'Номер или ID конечных наушников или колонок из list loopback'
```

CLI выводит сообщения на английском. Эталонный self-test показывает `expected 735 ms, observed 735 ms, PASS` в двух прогонах и `Ambiguous, PASS` для повторного фрагмента. Номера относятся к списку указанного направления. Полный ID удобнее, если устройства могут переподключаться. Для микрофона разрешите доступ классическим приложениям в «Параметры → Конфиденциальность и безопасность → Микрофон».

При сборке из исходников на Windows из корня репозитория выполните команды ниже. Папку `artifacts/client-win-x64` можно целиком скопировать на оба ПК. Она включает .NET Runtime.

```powershell
dotnet restore DelayMeasure.slnx --locked-mode
dotnet publish src/Client/Client.csproj -c Release -r win-x64 --self-contained true -p:NuGetLockFilePath=packages.win-x64.lock.json -p:RestoreLockedMode=true -o artifacts/client-win-x64
Set-Location artifacts/client-win-x64
```

## Лабораторная серия через Discord

Установите один Windows ZIP на оба ПК. Откройте приватный звонок, согласуйте захват и хранение со всеми участниками. Проверьте маршрут и уровни. Уберите посторонний звук и используйте активацию голосом в Discord.

### Один раз на каждом ПК

```powershell
.\DelayMeter.exe setup
```

- **A.** Выберите роль `a` и сервер `wss://delaymeter.steppovver.site`. Для цифрового стенда выберите микрофон **CABLE Output** и выход **CABLE Input**, `playback`, три попытки и уровень 50%. Выберите `file` для готового WAV, `mic` для согласованной записи с физического микрофона или `tts` для встроенного Windows SAPI. Автоматический синтез ищет включённый английский или русский голос и проверяет WAV. При отсутствии подходящего голоса выберите `mic` или `file`. WAV должен содержать одну разнообразную разборчивую фразу, обычно 3–4 секунды. Поддерживаются файлы 1,5–4 с, mono/stereo, PCM 16/24/32 бит или float32, 8–96 кГц.
- **B.** Выберите роль `b`, тот же сервер и конечный выход, через который слышен Discord. На описанном стенде это **High Definition Audio Device**.
- **Токен.** Выберите `ssh` на A, если Windows OpenSSH уже знает проверенный ключ хоста VPS и доступна аутентификация SSH без пароля через ключ или агент. Мастер читает текущий токен с VPS. На B выберите `enter` и вставьте токен в скрытый запрос. Пункт `env` сохраняет значение из уже заданной `DLM_TOKEN`. Переменные `DLM_SERVER` и `DLM_TOKEN` имеют приоритет при запуске. Проверьте наличие переопределений через `config show`.
- **Доверенная пара.** Ответьте `yes` на вопрос о доверенном участнике на обоих ПК или позже запустите `trust add`. A подтверждает выбор B и передаёт показанное приглашение B по приватному каналу. B подтверждает выбор A, вводит приглашение в скрытый запрос и возвращает показанное подтверждение. A вводит подтверждение и завершает настройку. Для ежедневного доверенного входа сервер должен поддерживать `/lab/trusted-b` и `/lab/peer`, подпротокол остаётся `delay-meter.lab.v1`.

Настройки сохраняются в `%LOCALAPPDATA%\DelayMeter`. Токен и ключи доверия защищены для текущего пользователя Windows. Тестовый файл находится в `audio\speech.wav` вместе с сохранённой в настройках контрольной суммой. После смены устройства или WAV повторите `setup` для проверки и сохранения выбранного источника.

### Каждый запуск серии

На **B**:

```powershell
.\DelayMeter.exe lab-agent --consent --save-audio
```

На **A**, в течение двух минут после запуска B:

```powershell
.\DelayMeter.exe lab --consent --save-audio
.\DelayMeter.exe report latest
```

При единственном доверенном участнике приложение выбирает его автоматически. При нескольких добавьте `--peer "<имя>"` на нужной стороне. B ждёт с выключенным захватом и открывает поток только для пробы сопряжённой сессии. Ctrl+C останавливает серию. Используйте `--save-audio` на обеих сторонах только при согласии на сохранение полных локальных захватов. При обычной серии без сохранения уберите этот флаг на обоих ПК.

Если доверие ещё не настроено, B печатает одноразовый код на 120 секунд, а A скрыто запрашивает его. Передайте код приватно. Чтобы явно использовать прежний режим, добавьте `--one-time` на обеих сторонах. A также принимает прежнюю `DLM_LAB_CODE`, которая имеет приоритет при запуске. Формы `lab-agent b <устройство>` и `lab a <устройство>` с номером или ID по умолчанию сохраняют одноразовое сопряжение. Добавьте `--peer "<имя>"`, чтобы использовать доверие с явно выбранным устройством. Например, `lab a 1 --rounds 10 --mode manual --consent` запускает ручную серию с подсказкой `Speak now.`

`report latest` показывает каталог последней серии, число попыток и список локальных файлов. A хранит объединённые `results.json` и `summary.md`, включая диагностику обеих сторон. B сохраняет `receiver.json`. Локальные WAV и sidecar при согласии находятся в том же каталоге соответствующего ПК. Базовый путь по умолчанию `%LOCALAPPDATA%\DelayMeter\reports`. Параметр `--reports <directory>` задаёт другой путь. Код выхода 0 означает завершение серии. Число принятых замеров смотрите в отчёте. Диагностический интервал `NOT ACCEPTED` исключён из принятых.

- `config show` показывает сохранённые настройки и наличие переопределений. `config token` обновляет локальный токен скрытым вводом. `config token ssh` повторно считывает текущий серверный токен на A. `config token clear` удаляет локальное значение, а `config reset` сбрасывает настройки, токен и доверие, сохраняя WAV и отчёты.
- `trust list` показывает доверенных участников. Для отзыва остановите действующую сессию и выполните `trust revoke "<имя>"` на обоих ПК. При утрате приглашения или ключа повторите сопряжение. Серверный токен управляется отдельно администратором VPS.


### Разбор `NonStationary`

Для цифрового стенда на A подтвердите в списках вход VB-CABLE Output и выход VB-CABLE Input. Для описанного стенда A использует `lab a 2 --rounds 10 --mode playback --wav .\speech.wav --output 2 --volume 15 --consent`, B запускает `lab-agent b 3 --consent`. Номера относятся к спискам конкретных ПК. Начальная точка такого прогона — захваченные кадры виртуального микрофона A.

- В `b.dsp.alignment` файла `results.json` смотрите `globalOffsetMs` и `subwindows`. Глобальное смещение и позиции обоих локальных пиков в каждой трети указывают, куда от начала записи B попало бы **начало всего выбранного эталона A**. `referenceCenterMs` отсчитывается от начала эталона A. `deltaFromGlobalMs` — локальное смещение минус глобальное. Это координаты DSP, часы A и B здесь ещё не сведены.
- `subwindowSpreadMs` — размах глобальной и трёх локальных позиций. При размахе свыше 15 мс и достаточном сходстве всех третей проба получает `NonStationary` без проекции маркера B. `peakSeparation` — разность scores двух локальных максимумов, когда найден второй. У максимума на границе поиска неизвестно продолжение кривой за пределами `searchScores`. Сводка показывает те же данные. По трём пикам нельзя надёжно оценить растяжение или установить причину расхождения.
- Новые поля в отчёте A требуют сборок A, B и сервера с поддержкой `alignment`. Публичный сервер обновлён. Подпротокол остаётся `delay-meter.lab.v1`.
- Для проверки причины сравните один и тот же WAV в цифровом контроле без Discord и в согласованном звонке. Если отказ повторяется, сопоставьте исходные кадры захватов независимо от полосовой огибающей. Записывайте отдельные диагностические захваты только при согласии и храните их приватно.

## Полевой DSP-эксперимент с VB-CABLE

Распакуйте один архив на оба ПК. Используйте один `speech.wav` и уровень `50` в обоих сценариях. На A подтвердите `list mic` → 2 CABLE Output и `list loopback` → 2 CABLE Input. На B подтвердите `list loopback` → 3 High Definition Audio Device. Уберите другие источники с этих endpoints. Сохранение захватывает всё, что попало на выбранные устройства во время окна, поэтому явно согласуйте и захват, и хранение со всеми участниками.

**Цифровой контроль на A, без Discord.** Закройте Discord или отключите его от CABLE. Команда запускает оба WASAPI-потока до воспроизведения. Capture A — CABLE Output, второй файл — loopback CABLE Input на том же ПК. Команда печатает оба пути.

```powershell
& .\DelayMeter.exe lab-control 2 2 .\speech.wav 50 .\lab-audio\control --consent --save-audio
$control = Get-ChildItem .\lab-audio\control -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$ca = Get-ChildItem $control.FullName -Filter '*-a.wav' | Select-Object -First 1
$cb = Get-ChildItem $control.FullName -Filter '*-b.wav' | Select-Object -First 1
$controlJson = Join-Path $control.FullName 'analysis.json'
& .\DelayMeter.exe analyze-audio --a $ca.FullName --b $cb.FullName --output $controlJson
```

**Звонок.** Выберите в Discord CABLE Output на A и High Definition Audio Device на B. На обоих ПК задайте `DLM_SERVER` и `DLM_TOKEN` как в разделе сетевой пробы. На B запустите агент и приватно передайте одноразовый код на A.

```powershell
# B
& .\DelayMeter.exe lab-agent b 3 --consent --save-audio --reports .\lab-audio\receiver
```

```powershell
# A
$pair = Read-Host 'Одноразовый lab-код от B' -AsSecureString
$env:DLM_LAB_CODE = [System.Net.NetworkCredential]::new('', $pair).Password
Remove-Variable pair
try {
    & .\DelayMeter.exe lab a 2 --rounds 3 --mode playback --wav .\speech.wav --output 2 --volume 50 --consent --save-audio --reports .\lab-audio\discord
} finally {
    Remove-Item Env:DLM_LAB_CODE -ErrorAction SilentlyContinue
}
```

Оба клиента должны явно задать `--consent --save-audio`. При запросе A без согласия B захват не начнётся. При обычном запуске WAV не создаются. Файлы `<trialId>-a.wav` и `<trialId>-b.wav` остаются на своих ПК под одинаковой папкой идентификатора серии. Это float32 WAV с исходной частотой, количеством каналов и последовательностью полученных WASAPI-кадров. При пропуске пакета отсутствующие кадры не восстанавливаются. Соседний `.wav.json` содержит SHA-256, число кадров, QPC-метки пакетов в единицах по 100 нс с локальной эпохой, флаги, счётчики и выбранный DSP-канал. На A сохраняются координаты и хеш эталона, а для playback — SHA-256 исходного WAV и уровень.

Перенесите с B на A пары `*-b.wav` и `*-b.wav.json` приватным локальным способом после согласования. Положите их рядом с соответствующими A WAV и `results.json` в папке серии A. Приложение не передаёт эти файлы через VPS. Один файл анализа для каждой полной пары и один отчёт для передачи:

```powershell
$run = Get-ChildItem .\lab-audio\discord -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$results = Join-Path $run.FullName 'results.json'
Get-ChildItem $run.FullName -Filter '*-a.wav' | ForEach-Object {
    $id = $_.BaseName -replace '-a$', ''
    $bw = Join-Path $run.FullName "$id-b.wav"
    if (Test-Path -LiteralPath $bw) {
        & .\DelayMeter.exe analyze-audio --a $_.FullName --b $bw --output (Join-Path $run.FullName "$id-analysis.json") --lab-results $results
        if ($LASTEXITCODE) { throw "Analysis failed for $id" }
    }
}
& .\field-report.ps1 -Control $controlJson -LabRun $run.FullName -Output .\field-report.json
```

`field-report.json` включает контроль, исходные числовые отчёты и результаты анализа попыток. Поле `samePlaybackAsControl` сверяет SHA-256 исходного WAV и уровень. У попытки с отсутствующей парой `offlineAnalysis` пуст. Передавайте этот JSON без WAV и пакетных sidecar, если для следующего анализа достаточно числовых данных.

**Как различать гипотезы.**

- **A · `LogBandDisagreesWithStableWaveform`.** Log-band отвергает пробу, а все три области имеют поддержку независимых зондов и общий разброс ≤2 мс. Пакетные опоры непрерывны внутри проверенных интервалов. Сравните с контролем и посмотрите `logBand`, `waveform` и `waveformMinusLogBandMs` в каждой трети. Это свидетельство расхождения признаков в проверенных областях.
- **B · `WaveformLagStepSupported`.** По обе стороны перехода есть как минимум по два независимо найденных устойчивых зонда, суммарный разброс >5 мс, опоры непрерывны. Отрицательный `stepMs` совместим с пропуском, положительный — со вставкой или повтором. Для подтверждения повторения проверьте сам участок WAV между зондами. `VariableWaveformAlignment` указывает на разброс без подтверждённой ступени. Сравните локальный контроль с звонком до вывода о месте возникновения деформации.
- **C · `WaveformInconclusive`.** Пик слабый, широкий, на границе или неоднозначный либо зондов недостаточно. Позиции неподдержанных пиков пусты. `CaptureContinuityUnverified` означает, что сравнение PCM возможно, но отсутствуют нужные пакетные опоры для вывода о захвате.
- **D · `CaptureOrReferenceIssue`.** Проверьте `continuousA/B`, совпадение отбора и SHA-256 эталона, воспроизведение `alignment` из онлайн-отчёта и пакетные флаги в соответствующем sidecar. При нарушении опор внутри проверяемого участка вывод о деформации тракта откладывается.

Позиции относятся к началу вырезанного эталона A на шкале PCM B. Из этих позиций не вычисляется задержка между ПК. Анализ не меняет 15 мс, score/margin, 100 мс и решение исходной пробы.

## Реальные записи и локальное сопоставление без сервера

Согласуйте запись со всеми, чей голос может попасть в тест. После сообщения `Capture started` скажите одну отчётливую неповторяющуюся фразу продолжительностью около секунды. Используйте новые имена файлов для каждой попытки.

```powershell
$trial = New-Item -ItemType Directory (Join-Path $env:TEMP ('delay-meter-' + [guid]::NewGuid()))
$a = Join-Path $trial.FullName 'A.wav'
$b = Join-Path $trial.FullName 'B.wav'
& $meter record mic $mic $a 4 --consent
```

На одном ПК запустите в том же окне. Воспроизведение направляется на выбранный вами конечный выход, через который одновременно записывается loopback.

```powershell
$job = Start-Job -ScriptBlock {
    param($exe, $device, $target)
    & $exe record loopback $device $target 9 --consent
} -ArgumentList $meter, $out, $b
Start-Sleep -Seconds 2
& $meter play $a $out
Receive-Job $job -Wait -AutoRemoveJob
& $meter match $a $b
```

После записи проверьте `signalPeakFullScale`. Нулевой уровень на A указывает на тишину, выключенный микрофон или неверный источник. При нуле пакетов B проверьте, шло ли воспроизведение через выбранный выход. Сохраните рядом `.wav` и `.wav.json`. JSON содержит позиции и QPC-метки пакетов в исходной локальной эпохе. `match` выдаёт сходство, отрыв от конкурирующего совпадения, центры в двух файлах и доступные опоры WASAPI. Смещения от начала файлов нельзя вычитать как одностороннюю задержку.

Для автономной пробы через Discord на двух ПК сначала запустите на B:

```powershell
& $meter record loopback $out "$env:TEMP\discord-B.wav" 11 --consent
```

Затем сразу запустите на A, дождитесь сообщения о захвате и произнесите фразу в обычном приватном звонке.

```powershell
& $meter record mic $mic "$env:TEMP\discord-A.wav" 4 --consent
```

Вручную передайте согласованные файлы и парные JSON на один из ПК и выполните `& $meter match <путь-к-A.wav> <путь-к-B.wav>`, заменив оба аргумента путями. Удалите согласованные локальные файлы по окончании эксперимента.

## Linux VPS с Docker и TLS

На `79.141.174.15` используется [deploy/compose.host-proxy.yaml](deploy/compose.host-proxy.yaml) из `/opt/delay-meter`. Он запускает только приложение. Действующий Caddy обслуживает `delaymeter.steppovver.site`, автоматически продлевает TLS-сертификат и проксирует запросы на `127.0.0.1:18082`. Файл `/opt/delay-meter/.env` принадлежит `root` и имеет права `0600`. Для проверки установки на VPS выполните:

```bash
cd /opt/delay-meter
docker compose -f deploy/compose.host-proxy.yaml config --quiet
docker compose -f deploy/compose.host-proxy.yaml ps
curl --fail --show-error https://delaymeter.steppovver.site/health
```

### Отдельная установка с Caddy в Compose

Нужны Docker с Compose, уже настроенное DNS-имя, указывающее на VPS, и открытые входящие TCP-порты 80 и 443 для Caddy. Из PowerShell можно открыть SSH, указав свои учётные данные. Приглашение на пробу и токен сервера передаются участнику отдельно, по приватному каналу.

```powershell
$vps = Read-Host 'SSH-адрес вида имя_пользователя@адрес_VPS'
ssh $vps
```

На VPS перейдите в корень копии проекта и выполните:

```bash
read -r -p 'DNS-имя VPS: ' DLM_DOMAIN
DLM_TOKEN="$(openssl rand -hex 32)"
export DLM_DOMAIN DLM_TOKEN
docker compose -f deploy/compose.yaml config --quiet
docker compose -f deploy/compose.yaml up -d --build
docker compose -f deploy/compose.yaml ps
curl --fail "https://$DLM_DOMAIN/health"
printf 'Токен для двух клиентов: %s\n' "$DLM_TOKEN"
```

Для повторного развёртывания задайте прежний токен из своего хранилища секретов или выдайте новый обоим ПК. `DLM_HTTPS_PORT` меняет внешний HTTPS-порт Compose. В этом случае добавьте `:порт` в адрес клиента и проверяйте доступность порта 80 для получения сертификата. Серверное приложение доступно внутри сети Compose, публичное подключение идёт через Caddy. Пользовательский HTTP-доступ без TLS разрешён CLI только к loopback.

## Первый сетевой тест Discord A → B

Публичный сервер поддерживает подпротокол v2 с ревизии `7e0de9c405ff718fe088c01df45f49644c9c8fab`. На обоих ПК используйте сборку из одного архива. Если клиент сообщает `This trial requires DelayMeter protocol v2`, проверьте адрес сервера и версию второго клиента. Сервер обслуживает пары старых клиентов по v1. Для других развёртываний обновите только сервис `server` командой `docker compose -f deploy/compose.host-proxy.yaml up -d --build server` из каталога установки.

В приватном звонке выберите в Discord физический микрофон A и конечный выход B в **Voice & Video**. Закройте постороннее воспроизведение и локальный мониторинг на B. B может выключить передачу своего микрофона в звонок. Для первой серии используйте прямой маршрут. Если включён Push-to-Talk, удерживайте кнопку до и после фразы. [Настройки голоса Discord](https://support.discord.com/hc/en-us/articles/360045138471-Discord-Voice-and-Video-Troubleshooting-Guide)

На **обоих** ПК проверьте HTTPS и задайте адрес в том же окне PowerShell, из которого запустите приложение. Ответ проверки должен быть `ok`. Клиент сам добавляет `/session/a` или `/session/b` к базовому адресу.

```powershell
curl.exe --fail --show-error --max-time 15 https://delaymeter.steppovver.site/health
$env:DLM_SERVER = 'wss://delaymeter.steppovver.site'
```

После ротации 10 декабря 2026 года загрузите актуальный токен на обоих ПК, даже если `DLM_TOKEN` уже задан в открытом окне. Владелец с SSH-доступом может загрузить его прямо в окружение текущего PowerShell. Команда не выводит токен на экран и не подставляет его в историю команд.

```powershell
$token = @(ssh -o BatchMode=yes -o ConnectTimeout=10 root@79.141.174.15 "sed -n 's/^DLM_TOKEN=//p' /opt/delay-meter/.env")
if ($LASTEXITCODE -ne 0 -or $token.Count -ne 1 -or $token[0] -cnotmatch '^[0-9a-f]{64}$') {
    Remove-Variable token
    throw 'Could not load the DelayMeter access token.'
}
$env:DLM_TOKEN = $token[0]
Remove-Variable token
```

Если у второго ПК нет SSH-доступа, выдайте ему актуальный токен через защищённую запись в менеджере секретов. Получатель вводит его скрыто:

```powershell
$secret = Read-Host 'Токен доступа с VPS' -AsSecureString
$env:DLM_TOKEN = [System.Net.NetworkCredential]::new('', $secret).Password
Remove-Variable secret
```

На **A** запустите и приватно передайте B код из строки `Invitation for B`.

```powershell
& $meter discord a $mic --consent
```

На **B** введите приглашение и запустите захват с указанного конечного выхода.

```powershell
$invite = Read-Host '64-символьное приглашение от A' -AsSecureString
$env:DLM_INVITE = [System.Net.NetworkCredential]::new('', $invite).Password
& $meter discord b $out --consent
Remove-Item Env:DLM_INVITE
```

Когда **A** предложит нажать Enter, убедитесь, что оба участника согласны на тест, и нажмите Enter. B начнёт запись, затем A покажет `3`, `2`, `1`. После `Speak now` произнесите один раз естественную неповторяющуюся фразу на 3–4 секунды, например «Сегодня синий поезд отправляется с третьей платформы». Окно микрофона A длится 5 секунд, окно loopback B — 15 секунд. После фразы дождитесь завершения захвата B. Каждая команда `discord` рассчитана на одну попытку. Для повтора откройте новую сессию и используйте другую фразу. Ctrl+C прерывает попытку.

После последней пробы выполните на обоих ПК `Remove-Item Env:DLM_TOKEN` или закройте окно PowerShell.

B показывает результат DSP отдельно от состояния часов. При принятом совпадении и подходящих картах Core выводится экспериментальная оценка между метками выбранных WASAPI endpoints и условный интервал часов. Общая неопределённость DSP и аудиометок пока неизвестна. При разрыве, слабом или неоднозначном совпадении, невалидной карте или интервале вне 0–3000 мс оценка не выводится. Режим `discord` не создаёт WAV. После завершения обоих захватов VPS пересылает один эталон A, 1,5 с mono PCM16, через память; B сопоставляет его локально. При физическом микрофоне эталон может содержать звук до шумоподавления.

Для разбора отказа сохраните с обоих ПК строки `marker clock map`, `marker clock uncertainty` и с B строки `Combined clock interval width` и `Clock alignment status`. `Ready` означает готовность локальной карты. `CombinedWidthExceeded` означает, что сумма ширин интервалов проекций двух маркеров превышает 100 мс. Медианный RTT описывает обмены с VPS, а ширина проекции зависит от совместных ограничений всех принятых обменов. При `SenderClockUnavailable` конкретная причина находится в строке `A marker clock map` на A. Для исследования отрицательного `Read age` сохраните также формат, период движка, строки первого и последнего пакетов с `qpc100ns` и `readQpcNs`, флаги и счётчики непрерывности. Из вывода исключите токен и приглашение.

- На A строки `A capture`, `A source activity` и `A reference` показывают длительность PCM, пик, оценку фона, время активности, самый длинный активный участок и границы эталона от начала записи. `InsufficientSourceActivity` означает, что ни одно окно не набрало требуемую активность. `SourceActivityTooBrief` и `FragmentActivityTooSparse` указывают на слишком короткий непрерывный участок и неравномерное покрытие трёх третей соответственно. `InsufficientSpectralVariation` означает недостаточно меняющихся полос, `NoContinuousSourceTimestamps` — отсутствие непрерывных опор для подходящего фрагмента.
- На B `DSP log-band ZNCC v0` печатает вычисленные score и margin с порогами, `DSP subwindows` — результаты трёх локальных проверок. `WeakSubwindow` означает, что хотя бы одна треть не набрала 0,65. `Ambiguous` указывает на близкий конкурирующий пик. Подавление или обрезание части сигнала может ухудшить эти метрики. По самим метрикам установить конкретную обработку Discord нельзя.

## Сравнение NVIDIA Broadcast

1. **Микрофон A.** В Broadcast выберите тот же физический микрофон и включите требуемый эффект. В Discord укажите вход `Microphone (NVIDIA Broadcast)`. Команду на A оставьте с тем же `$mic`.
2. **Выход B, если нужен его эффект.** В Broadcast выберите те же конечные наушники или колонки. В Discord укажите выход `Speakers (NVIDIA Broadcast)`. Команда на B по-прежнему использует `$out` конечных наушников или колонок.
3. **Сравнение.** Сначала изменяйте один эффект за раз. Для теста на том же виртуальном маршруте выключите эффекты в Broadcast и повторите. Для прямого обхода выберите физический вход и выход в Discord и запишите такой режим отдельной серией. Сохраняйте границы захвата, настройки Discord и уровень. Отдельно запишите принятые пробы и отказы. Сильно изменённый сигнал может получить `WeakMatch`, `Ambiguous` или другой отказ. [Руководство NVIDIA Broadcast](https://www.nvidia.com/en-gb/geforce/guides/broadcast-app-setup-guide/)

После настройки маршрута Broadcast повторите команды с теми же физическими устройствами и новым приглашением:

```powershell
# ПК A
& $meter discord a $mic --consent

# ПК B, в отдельном окне с настроенными DLM_SERVER и DLM_TOKEN
$invite = Read-Host 'Новое приглашение от A' -AsSecureString
$env:DLM_INVITE = [System.Net.NetworkCredential]::new('', $invite).Password
& $meter discord b $out --consent
Remove-Item Env:DLM_INVITE
```

Контрольная проба с выключенной передачей A в Discord должна дать отказ на B. Сохраняйте для истории режимы и диагностические строки. Голосовые записи, токены и приглашения храните отдельно от репозитория.
