# Изменения TinyOPDS (2026-12-21): IP Firewall, оптимизации производительности и ядро HTTPS/ACME (Фаза A)

Документ фиксирует изменения, выполненные до ребилда интерфейса `MainForm` (Фаза B).

---

## 1. IP Firewall (автоматическая фильтрация по чёрному списку IP)

- **Новый модуль [`TinyOPDS/Server/IpFirewall.cs`](../TinyOPDS/Server/IpFirewall.cs)** (подключён в `TinyOPDS.csproj` и `TinyOPDSCLI.csproj`):
  - Потокобезопасная проверка без блокировок через неизменяемый снимок (`volatile FirewallRuleSet`).
  - Поддержка одиночных IPv4/IPv6, диапазонов CIDR (`/24`, `/48` и др.), нормализация IPv4-mapped IPv6 (`::ffff:x.x.x.x`).
  - Безусловное исключение для `localhost` (`127.0.0.1`, `::1`).
  - Автоматическая перезагрузка `blacklist.txt` через `FileSystemWatcher` (debounce 300 мс) и троттлинг логирования (не чаще 1 записи за 5 с на IP).
  - Разбор текстовых списков (`ParseEntriesFromText`, `AppendEntriesFromText`, `ImportFromFile`): игнорирует комментарии `#`, лишние разделители для IPv4 (всё кроме цифр, `.`, `/`) и дубликаты.
- **Интеграция в [`TinyOPDS/Server/HttpServer.cs`](../TinyOPDS/Server/HttpServer.cs):**
  - В `Listen()` проверка `IpFirewall.IsBlocked(remoteIp)` выполняется сразу после `AcceptTcpClient()` до постановки в пул потоков; счётчик блокировок пишется в `ServerStatistics.FirewallBlocked`.
  - В `HttpProcessor.ProcessInternal()` добавлена дополнительная проверка по `RealClientIP` (из `X-Real-IP` / `X-Forwarded-For` от локального прокси/Caddy).
- **Настройки и UI:** `FirewallEnabled`, `FirewallBlacklistPath`, элементы управления на вкладках **Server**, **Auth** и новой вкладке **Security** (`MainForm.cs`, `MainForm.Designer.cs`, `translation.xml`).
- **Тесты:** [`tests/FirewallChecks.cs`](../tests/FirewallChecks.cs) — 7 проверок (IPv4/IPv6/CIDR, `::ffff:`, localhost, разделители, дедупликация).

---

## 2. Оптимизации производительности (выборочный перенос PR #112)

Перенесены совместимые с форком Streenger Edition оптимизации без потери форковых доработок:

- **[`TinyOPDS/Misc/Log.cs`](../TinyOPDS/Misc/Log.cs):** `new StackTrace()` вызывается только для `LogLevel.Error` (не на `Info`/`Warning`); пропущен `string.Format` при пустом `args`; сохранена пакетная запись по таймеру (`FlushIntervalSeconds` / `Flush()`).
- **[`TinyOPDS/Data/DatabaseManager.cs`](../TinyOPDS/Data/DatabaseManager.cs) и [`TinyOPDS/Data/DatabaseSchema.cs`](../TinyOPDS/Data/DatabaseSchema.cs):** переход на `PRAGMA journal_mode = WAL`, `synchronous = NORMAL`, `wal_autocheckpoint = 1000`, `cache_size = -64000`; keep-alive переведён на интервал 60 с с `SELECT 1` и `PRAGMA optimize` раз в час (с сохранением `Library.KeepWarm()`).
- **[`TinyOPDS/Data/ImagesCache.cs`](../TinyOPDS/Data/ImagesCache.cs):** `ramCoversCache` переведён с FIFO на LRU (`LinkedList`), для `thumbnailsCache` добавлен LRU-лимит **64 МБ** (`MaxThumbnailsRamBytes`).
- **[`TinyOPDS/Data/BookRepository.cs`](../TinyOPDS/Data/BookRepository.cs):**
  - удалён перезаписывающий WAL блок `pragmasOptimized`;
  - в `AddBooksBatch` переиспользуются 11 подготовленных `IDbCommand` (`Prepare()`), адаптированных под 3-параметровую схему `InsertBookSequence` и `TryResolveGenreTag`;
  - добавлен `LoadBookRelationsBatch` (чанки по 500 `IN (...)` с `ORDER BY ba.rowid` / `ORDER BY bt.rowid` для сохранения порядка авторов и переводчиков), заменены все 10 циклов N+1.
- **[`TinyOPDS/Server/HttpServer.cs`](../TinyOPDS/Server/HttpServer.cs):** убран `Thread.Sleep(10)` на EOF в `StreamReadLine`, `CloudflareRanges` вынесен в `static readonly`, `Listen()` переведён на блокирующий `AcceptTcpClient()` + `Timer` для `isIdle`.
- **[`TinyOPDS/Server/Handlers/XslTransformHandler.cs`](../TinyOPDS/Server/Handlers/XslTransformHandler.cs) и [`OPDSRequestRouter.cs`](../TinyOPDS/Server/Handlers/OPDSRequestRouter.cs):** убран `lock (xslLock)` в Release, добавлены `Utf8StringWriter`, кэш `XsltArgumentList` и кэширование `opdsStructure`.
- **[`TinyOPDS/Scanners/FileScanner.cs`](../TinyOPDS/Scanners/FileScanner.cs), [`ZipScanner.cs`](../TinyOPDS/Scanners/ZipScanner.cs) и [`Parsers/fb2Parser.cs`](../TinyOPDS/Parsers/fb2Parser.cs):**
  - сравнение расширений через `StringComparison.OrdinalIgnoreCase`, предвыделение `MemoryStream` для EPUB, прямой стриминг `.fb2` из ZIP без промежуточного `MemoryStream`;
  - в `FB2Parser` добавлен ленивый потоковый префикс (`ReadDescriptionPrefix`) с ранней остановкой на `</description>` и ленивым дочитыванием при срабатывании `Fb2Sanitizer` или `ExtractAuthorFromBodyTitle`;
  - убран $O(N^2)$ `contentBuilder.ToString()` в `ReadDescriptionBlock`, предкомпилированы `Regex`, исправлено декодирование числовых сущностей `&#38;` / `&#60;` / `&#62;`.
  - Тесты: [`tests/Stage3ParserChecks.cs`](../tests/Stage3ParserChecks.cs) (4 проверки на неперематываемых потоках).

---

## 3. Встроенный HTTPS / SSL и ACME — Фаза A (ядро)

- **Отказ от бинарника `caddy.exe` (52 МБ) в комплекте:**
  - `TinyOPDS\caddy\caddy.exe` и `TinyOPDS\caddy\LICENSE` удалены из репозитория и `.csproj`.
  - В [`TinyOPDS/Libs/`](../TinyOPDS/Libs/) добавлены и встроены через `EmbeddedResource` (и `EmbeddedDllLoader`) в `TinyOPDS.csproj` и `TinyOPDSCLI.csproj`:
    - `Certes.dll` 3.0.4 (105 КБ, MIT)
    - `Newtonsoft.Json.dll` 13.0.3 (712 КБ, MIT)
    - `BouncyCastle.Crypto.dll` 1.9.0 (3.32 МБ, MIT X11)
    - Итого **4.13 МБ** вместо 52 МБ.
  - Добавлены ссылки на `System.Security` (DPAPI) и `System.Net.Http`.
- **Хранилище сертификатов и ключей [`TinyOPDS/Server/CertificateStore.cs`](../TinyOPDS/Server/CertificateStore.cs):**
  - Раздельные каталоги `certs\staging\` и `certs\prod\`.
  - Ключ аккаунта ACME (`account.key.dpapi`) и пароли `.pfx` шифруются через DPAPI (`DataProtectionScope.CurrentUser`), без кнопки удаления ключа в UI.
  - `ValidateAndLoadManualPfx` работает с исходным `.pfx` без копирования в `certs\`, проверяет приватный ключ, срок `NotAfter` и совпадение SAN/CN с доменом.
- **ACME-менеджер [`TinyOPDS/Server/AcmeCertificateManager.cs`](../TinyOPDS/Server/AcmeCertificateManager.cs):**
  - Временный `Http01ChallengeListener` (поднимается только на время выпуска/продления сертификата на внутреннем ACME-порту, по умолчанию `3080`).
  - Полный цикл `Certes` (`NewAccount` → `NewOrder` → `Http01` → `Validate` → `Generate` → `.pfx`) с поддержкой Staging (`LetsEncryptStagingV2`, по умолчанию `True`) и Production (`LetsEncryptV2`).
  - Понятная диагностика при недоступности порта 80 (подсказка про NAT `TCP 80 -> <internal_IP>:3080` и фолбэк `.pfx`).
  - Фоновое автопродление за 30 дней до истечения с случайным jitter (1–180 мин) и backoff 6 ч при сбоях.
- **Встроенный `SslStream` в [`TinyOPDS/Server/HttpServer.cs`](../TinyOPDS/Server/HttpServer.cs):**
  - `HttpProcessor` принимает `Stream transportStream` (единая обработка HTTP и HTTPS).
  - `StartHttps(port, cert)` / `UpdateHttpsCertificate` / `StopHttps` с проверкой `IpFirewall.IsBlocked` **до** TLS-рукопожатия и `SslProtocols.None` (с откатом на `Tls12`).
  - Осознанное ограничение .NET Framework 4.8: `SslStream` не поддерживает серверный SNI callback — отдаётся один загруженный сертификат.
- **Опциональный фолбэк [`TinyOPDS/Server/CaddyManager.cs`](../TinyOPDS/Server/CaddyManager.cs):**
  - Сохранён для продвинутого режима (внешний `caddy.exe` без включения в дистрибутив); порты по умолчанию `443 -> 60443` и `80 -> 3080` (диапазон `1..65535`).
- **Настройки** (`Settings.settings`, `Settings.Designer.cs`, `app.config`): `HttpsEnabled` (`False`), `HttpsMode` (`"BuiltinAcme"`), `HttpsUseStaging` (`True`), `HttpsAcmeEmail`, `HttpsDomain`, `HttpsExternalIP`, `HttpsExternalPort` (`443`), `HttpsInternalPort` (`60443`), `HttpsAcmeExternalPort` (`80`), `HttpsAcmeInternalPort` (`3080`), `HttpsManualPfxPath`, `HttpsManualPfxPassword`, `CaddyExePath`.
- **Тесты:** [`tests/CaddyConfigChecks.cs`](../tests/CaddyConfigChecks.cs) (6 проверок), [`tests/HttpsNativeChecks.cs`](../tests/HttpsNativeChecks.cs) (6 проверок, включая реальный TLS-хендшейк + HTTP-ответ через `SslStream` и загрузку `Certes`/`Newtonsoft.Json`/`BouncyCastle.Crypto` в GUI и CLI).

---

## 4. Проверки Фазы A

- `MSBuild.exe TinyOPDS.sln /p:Configuration=Release "/p:Platform=Any CPU" /p:LangVersion=latest /m /v:minimal` — **0 ошибок** (`TinyOPDS.exe` и `TinyOPDSCLI.exe`).
- `HttpsNativeChecks.exe`, `CaddyConfigChecks.exe`, `UpstreamSafeChecks.exe`, `FirewallChecks.exe`, `Stage3ParserChecks.exe` на `TinyOPDS.exe` и `TinyOPDSCLI.exe` — **все пройдены (`Failures: 0`)**.
- `python -m unittest discover -s tests -p "test_*.py" -v` — **3/3 OK**.
- `node tests/reader_translation_check.js` — **PASS**.

## 5. Следующий этап (Фаза B — не входит в этот коммит)

- Адаптивный ребилд `MainForm` (`PerMonitorV2` в `app.manifest`, масштабируемое окно без прокрутки 8 вкладок, UI вкладки **Безопасность** для 3 режимов HTTPS, ссылка на загрузку Caddy с GitHub, пометка об отсутствии SNI на .NET 4.8, переводы в `translation.xml`).
- Ручной прогон Staging → Production на реальном домене с пробросом портов `80 -> 3080` и `443 -> 60443`.

---

## 6. Фаза B — Адаптивный ребилд UI и 3-режимный HTTPS (ветка `feat/https-rebuild-ui`, версия `4.0.0 beta`)

- **Версия:** `4.0.0.0` / `4.0.0-beta` в `AssemblyInfo.cs` (GUI и CLI), строка версии `4.0.0 beta (Streenger Edition)` в `MainForm`.
- **Адаптивность и Per-Monitor DPI:**
  - В [`TinyOPDS/app.config`](../TinyOPDS/app.config) включены `DpiAwareness=PerMonitorV2` и `EnableWindowsFormsHighDpiAutoResizing=true` (в дополнение к `PerMonitorV2` в `app.manifest`).
  - В [`TinyOPDS/MainForm.cs`](../TinyOPDS/MainForm.cs) добавлен `ConfigureAdaptiveLayout`: масштабируемое окно (`FormBorderStyle.Sizable`, `MaximizeBox = true`), динамический `MinimumSize` и стартовый размер под текущее разрешение/DPI (все 8 вкладок без стрелок прокрутки), `AutoScroll = true` на каждой вкладке и адаптивные `Anchor` для растягиваемых элементов.
- **UI вкладки «Безопасность» (`MainForm.Designer.cs`, `MainForm.cs`, `translation.xml`):**
  - При снятом чекбоксе **«Включить HTTPS»** все элементы группы HTTPS отключаются, а сервер работает по-прежнему на HTTP (`ServerPort` + опциональный UPnP).
  - Переключатель 3 режимов:
    1. **Встроенный HTTPS (Let's Encrypt)** — email, чекбокс `Staging` (по умолчанию включён), кнопка «Выпустить / обновить сертификат», отображение статуса и срока действия сертификата.
    2. **Свой `.pfx` сертификат** — выбор исходного файла (без копирования в `certs\`, с валидацией приватного ключа, срока `NotAfter` и SAN/CN) и DPAPI-шифрованием пароля.
    3. **Внешний Caddy** — ссылка на скачивание `caddy.exe` с GitHub Releases, выбор пути к `caddy.exe` и кнопка «Открыть Caddyfile».
  - Добавлена строка-предупреждение об ограничении .NET 4.8 `SslStream` (один сертификат без SNI).
  - Динамическая памятка по NAT внизу вкладки адаптируется под выбранный режим (и состояние чекбокса «Включить HTTPS»).
