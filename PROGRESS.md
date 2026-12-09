# Состояние проекта

## 2026-12-09 — этап 1 завершён и проверен через `dotnet test`

Этап 1 прошёл приёмку на Windows x64 с .NET SDK 10.0.405. В решение входят `Core` с типизированными единицами времени и эпохами и `Core.Tests` с синтетическими тестами. `global.json` задаёт `test.runner=Microsoft.Testing.Platform`. Исполняемый проект `Core.Tests` включает `UseMicrosoftTestingPlatformRunner=true` и использует xUnit v3 4.0.4. Тестовый lock-файл фиксирует Microsoft.Testing.Platform 2.5.3.

- `dotnet --info` подтвердил SDK 10.0.405, `dotnet sln DelayMeasure.slnx list` показал оба проекта.
- `dotnet restore DelayMeasure.slnx --use-lock-file` и `dotnet restore DelayMeasure.slnx --locked-mode --force-evaluate` восстановили оба проекта. SHA-256 обоих lock-файлов совпал до и после. Дополнительный locked restore с `--no-http-cache` прошёл без `NU1900`. Проверены действующие параметры `NuGetAudit=true` и `NuGetAuditMode=all`.
- `dotnet build DelayMeasure.slnx -c Release --no-restore -t:Rebuild` пересобрал оба проекта. Повторная сборка без `-t:Rebuild` также прошла. В обеих сборках 0 предупреждений и 0 ошибок.
- `dotnet test --solution DelayMeasure.slnx -c Release --no-build --minimum-expected-tests 1 --no-ansi --no-progress` обнаружил и выполнил 31 тест `Core.Tests`. Во всех трёх запусках пройден 31 тест, ошибок и пропусков нет. Проверены разные QPF, преобразования QPC и WASAPI, округление 100 нс, большие значения, знаковые разности, переполнение и границы эпох.
- `.gitattributes` задаёт LF в репозитории и CRLF в рабочей копии для `packages.lock.json`, как при восстановлении NuGet на Windows. После этой правки locked restore вновь сохранил SHA-256 обоих lock-файлов, Release-сборка и тесты прошли.

В ограниченном профиле CLI первый restore получил отказ в чтении пользовательского `NuGet.Config`, а пересборка получила отказ в перезаписи артефактов Release. Штатное расширение разрешений позволило выполнить restore, сборку и `dotnet test` с именованными каналами Windows.

Аппаратный WASAPI и Discord в этапе 1 не запускались. Следующая задача по плану — эксперимент с метками WASAPI после отдельного поручения. Этап 2 не начат.

## 2026-12-09 — повторная проверка этапа 1 в прежней среде

**Каркас и единицы времени прошли приёмочные проверки.** Решение содержит `Core` и `Core.Tests` на .NET 10. Тесты проверяют преобразования QPC и WASAPI, частоты QPF, округление 100 нс, большие значения, знаковые разности, переполнение и запрет смешения эпох. `global.json` выбирает Microsoft.Testing.Platform для `dotnet test`. Для прямого запуска через ту же платформу включён `UseMicrosoftTestingPlatformRunner` в `Core.Tests`, команды этапа уточнены в `PLAN.md`.

| Команда | Фактический результат |
|---|---|
| `dotnet --list-sdks`, `dotnet sln DelayMeasure.slnx list` | SDK 10.0.405, два проекта в решении |
| `dotnet restore DelayMeasure.slnx --use-lock-file --disable-build-servers -m:1` | Оба проекта восстановлены из кэша, код 0. NuGet вернул `NU1900` при получении данных об уязвимостях |
| `dotnet restore DelayMeasure.slnx --locked-mode --disable-build-servers -m:1` | Код 0 с `NU1900`. SHA-256 обоих lock-файлов совпал до и после |
| `dotnet build DelayMeasure.slnx -c Release --no-restore --disable-build-servers -m:1` | Оба проекта собраны, 0 ошибок, одно предупреждение `NU1900` |
| `dotnet test --solution DelayMeasure.slnx -c Release --no-build --minimum-expected-tests 1 --no-ansi --no-progress` | Сбой соединения с именованным каналом Microsoft.Testing.Platform. `System.UnauthorizedAccessException: Access to the path is denied.` |
| `dotnet run --project tests/Core.Tests/Core.Tests.csproj -c Release --no-build -- --minimum-expected-tests 1` | Прямой запуск через Microsoft.Testing.Platform. Всего 31 тест xUnit, все 31 прошли, пропусков нет, код 0 |
| `git add` | Код 128. `fatal: Unable to create 'C:/Projects/delay_measure/.git/index.lock': Permission denied` |

Текст предупреждения NuGet: `NU1900: Error occurred while getting package vulnerability data: Unable to load the service index for source https://api.nuget.org/v3/index.json.`

Фиксация этапа заблокирована правами текущей сессии. `.codex/config.toml` содержит `danger-full-access`, но действующий профиль оставляет `.git` доступным только на чтение. Коммит не создан, изменения этапа остаются в рабочем дереве. Следующая задача — зафиксировать проверенный этап 1 в сессии с правом записи в `.git`.

Проверки этапа 1 синтетические.

## 2026-12-09 — этап 1. Каркас и единицы времени

**Состояние: реализация подготовлена, приёмка заблокирована.** В Windows доступен .NET SDK 10.0.405. Начальная ревизия `32a3b79`, рабочее дерево перед изменениями чистое.

- Созданы `DelayMeasure.slnx`, `global.json`, `Directory.Packages.props`, проекты `Core` и `Core.Tests` для `net10.0`. Версии SDK и тестовых пакетов закреплены, генерация lock-файлов включена. Существующий `.gitignore` покрывает вывод сборки и тестов.
- `Core` различает позиции кадров, сырые QPC ticks, значения WASAPI в единицах по 100 нс, локальные и серверные наносекунды. Разности вычисляются в направлении «конец минус начало» внутри одной непустой эпохи. Преобразования используют `Int128`, округляют к ближайшему целому с половинами от нуля и проверяют выход за диапазон результата. Серверный интервал переводится в секунды после вычитания целых меток.
- Добавлены xUnit-тесты `TimeUnits` для разных QPF, округления, общих единиц QPC/WASAPI, больших меток, знака, переполнений и недопустимых эпох.

| Проверка | Фактический результат |
|---|---|
| `dotnet --list-sdks`, `dotnet sln DelayMeasure.slnx list` | SDK 10.0.405 найден, в решении два проекта |
| `dotnet restore DelayMeasure.slnx --use-lock-file` | `Core` восстановлен. Для `Core.Tests` ошибка NU1301, DNS не разрешает `api.nuget.org`. Пустой lock-файл, сгенерированный при неудачном восстановлении тестового проекта, удалён |
| `dotnet restore DelayMeasure.slnx --locked-mode`, `dotnet build DelayMeasure.slnx -c Release --no-restore` | Оба завершились с NU1004 на тогдашнем неполном lock-файле тестового проекта |
| `dotnet test tests/Core.Tests -c Release --no-build --filter FullyQualifiedName~TimeUnits` | Сборка тестов отсутствует вследствие ошибки восстановления. Обнаружение тестов не подтверждено |
| `dotnet restore src/Core/Core.csproj --locked-mode`, `dotnet build src/Core/Core.csproj -c Release --no-restore` | Успех. SHA-256 lock-файла не изменился. Release-сборка без предупреждений и ошибок |
| Автономная проверка собранного `Core` | 30 019 синтетических проверок прошли, включая сравнение с эталонной арифметикой `BigInteger` и граничные случаи. Эта проверка запущена вне solution, обнаружение и исполнение xUnit остаются непроверенными |

Команды сборки запускались с одним узлом MSBuild и отключёнными серверами сборки в управляемом окружении. Для завершения этапа требуется доступ к NuGet или доверенный локальный источник тех же пакетов, затем генерация `tests/Core.Tests/packages.lock.json`, повторный locked restore всего решения, Release-сборка и запуск фильтра с ненулевым числом обнаруженных тестов. Коммит этапа отложен до приёмки. В текущем профиле `.git` доступен только на чтение.

WASAPI и звонок Discord в этом этапе не запускались.

## 2026-12-09 — техническое проектирование

| Работа | Состояние и основание |
|---|---|
| Спецификация и архитектура | Подготовлены границы измерения, контракты, формулы, протокол, риски и эксперименты |
| План реализации | Семь этапов с приёмкой и условиями остановки. Первым идёт каркас и единицы времени |
| Проверка доступных инструментов | В исходном рабочем окружении `git --version` вернул 2.54.0.windows.1. `dotnet --info` показал host/runtime 10.0.16 и отсутствие SDK. Изначально Git уже инициализирован, ветка master без коммитов |
| Реализация и проверки | Исходного кода приложения пока нет. Сборка, синтетические и интеграционные тесты, аппаратный WASAPI и Discord не запускались. Данных о достигнутой точности нет |

### Решения

- Единица результата — задержка конкретного маркера между WASAPI capture A и loopback B. Отдельно доступны инженерный интервал, качество матча и статус калибровки физического тракта.
- Использовать .NET 10 LTS, WPF, ASP.NET Core из shared framework, пакетный API NAudio.Wasapi. На 9 декабря 2026 г. официальный baseline: SDK 10.0.405, runtime/ASP.NET Core 10.0.16, стабильный NAudio.Wasapi 3.3.0. API обёртки ещё предстоит проверить против закреплённого пакета. [Microsoft .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) · [Политика поддержки](https://dotnet.microsoft.com/en-us/platform/support/policy) · [NuGet](https://www.nuget.org/packages/NAudio.Wasapi/3.3.0)
- VPS даёт общую монотонную шкалу с раздельными моделями A/B, оценкой drift и условными границами асимметрии. Точность определяется наблюдениями и допусками конкретной пробы.
- Выбран многополосный поиск со строгим уточнением по форме волны. Грубый режим получает отдельный допуск на отложенных примерах. GCC-PHAT входит в обязательное сравнение.
- Передача короткого согласованного эталона A разрешается после окончания записи у обоих. Сопоставление на B. Нет непрерывной передачи звука, звуковых файлов на VPS и привязки результата к скорости доставки эталона.

### Передача следующему агенту

В исходной папке профиль доступа разрешил создать шесть Markdown-файлов, но Git получил Permission denied при создании `.git/index.lock`. Для передачи предусмотрен отдельный самодостаточный Git bundle с первоначальным коммитом. В новой рабочей папке, полученной через `git clone <путь-к-bundle> delay_measure`, проверить `git log -1 --oneline` и `git status -sb`. Перед изменениями в исходной папке отдельно убедиться, что её ветка уже содержит дизайн-коммит и разрешена запись в Git.

Выполнить только этап 1 из [PLAN.md](PLAN.md), начиная с `dotnet --list-sdks`. Если рабочее окружение осталось прежним, сначала потребуется .NET 10 SDK. После сборки и фактически обнаруженных тестов обновить этот журнал и зафиксировать этап коммитом. Самый ранний эксперимент, способный изменить архитектурное решение, — проверка пакетных меток WASAPI на этапе 2.
