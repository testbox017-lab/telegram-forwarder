# Telegram-пересылка на C# (WPF, .NET 10)

Полная замена версии на Python (`telegram-forwarder/modules`), та остаётся рабочей и не меняется. Тексты программы по-русски, простыми словами.

**Никогда не читать, не выводить и не коммитить:** `settings.json`, `telegram.session`, `state.json`(`.bak`), `chats_cache.json`, `media_seen.json`, `reply_map.tsv`, `forwarder.log`, а также `config.ini` и `*.session` версии на Python.

## Устройство
- `Core` (net10.0, без окон): `Engine*.cs` — пересылка; `ITelegram`/`TelegramConnection` — WTelegramClient; `State` — прогресс (формат как у Python); `PythonImport`, `PythonLink` — перенос и блокировка той версии.
- `App` (WPF, окна собираются в коде): `Program` (Main, одна копия, `--auto`, `--selftest файл`), `Shell` (подключение, одно действие за раз), `MainWindow`, `Dialogs`, `SettingsDialog`, `Windows` (DPAPI, Планировщик, трей).
- `Tests` — xUnit с поддельным Telegram, идут и на Linux. `Shots` — снимки всех окон с выдуманными данными.

## Правила, которые нельзя сломать
- `random_id` создаётся один раз на отправку и повторяется при повторе; `RANDOM_ID_DUPLICATE` = уже доставлено.
- Прогресс пишется после каждой порции; «Стоп» ждёт ответа на уже ушедший запрос.
- Файлы версии на Python только читать. Имя задачи Планировщика «Telegram forwarder» общее с ней, чтобы новая заменяла старую.
- Чаты с запретом пересылки пропускаются, обхода нет.

## Сборка
```
dotnet test Tests
dotnet publish App -c Release -p:PublishSingleFile=true -o out
```
.NET не вкладывать (решение пользователя). С вложенным (70 МБ): добавить `--self-contained -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`.

Проверка на Linux: `.exe` запускается в Wine 9 с чистым окружением (`env -i`, Xvfb), нужны шрифты под именами Segoe UI/Arial/Consolas и файлы .NET из пакетов `microsoft.*.app.runtime.win-x64` в `C:\Program Files\dotnet`. `dotnet publish Shots -o shots`, затем `Shots.exe папка`.

## Выпуск новой версии
Поднять `<Version>` в `App.csproj`, загрузить исходники в `main`, затем `bash csharp/release.sh`: тесты, сборка, проверка и загрузка в ветку `updates` (`update.json` и `.exe`). Оттуда программа обновляется сама (`Core/Updater.cs`, `App/Install.cs`): скачанная версия ждёт закрытия прежней и становится на её место. Ветка открыта всем: ничего, кроме этих файлов, туда не класть.
Проверка обновления без GitHub: переменная среды `FORWARDER_UPDATE_SOURCE` с адресом папки, где лежат `update.json` и `.exe`.
