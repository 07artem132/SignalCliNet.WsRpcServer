# Журнал змін

Усі помітні зміни цього проєкту документуються в цьому файлі.

Формат базується на [Keep a Changelog](https://keepachangelog.com/uk/1.1.0/),
а нумерація версій дотримується [семантичного версіонування](https://semver.org/lang/uk/).

## [Unreleased]

## [2.7.0] — 2026-12-23

### Added

- **Надсилання зображень: `sendImageMessage`.** Одне повідомлення з текстом, діапазонами стилів і 1–2 зображеннями
  (PNG або JPEG, до 1 MiB кожне, base64 у параметрі `images`) групі або користувачам. Відмова до передачі в
  signal-cli має код `-32602` і `error.data: {"reason": "…", "handoff": false}`: повідомлення не надіслано. Втрачена
  відповідь signal-cli дає `-32011`: повідомлення могло дійти, автоматичного повтору немає. Запит цього методу може
  мати до 3 MiB; для решти методів `Server:MaxMessageSizeBytes` діє як раніше.

### Security

- **Сирі рядки signal-cli не потрапляють у логи.** Відповідь після таймауту або нерозібраний рядок SignalCli.NET
  писав у лог цілком, разом з отримувачами й group-id. Тепер на рівнях вище `Trace` лишаються тільки назва події,
  id запиту, код помилки, позиція помилки розбору й довжина рядка.

## [2.6.0] — 2026-12-13

Автоматичний реліз (`scripts/auto-release.sh`): conventional-commit bump із комітів після попереднього тегу.

- feat(rpc): accept text styles in sendTextMessage (#35) (14d2766)

## [2.5.0] — 2026-11-06

### Added

- **Автоподовження прив'язок груп** (`add-binding-auto-renew`). Прив'язка групи (per-identity і командний alias)
  більше не спливає мовчки через 30 днів, поки anchor досі в групі: фоновий `GroupBindingRenewalService` щогодини
  поновлює прив'язки, що спливають протягом `Server:GroupClaim:BindingRenewWindowHours` (дефолт 7 днів), до
  `now + BindingTtlHours`. Anchor вийшов → прив'язку не поновлено (send-gate відкличе її, як і раніше). Запис
  умовний: паралельний revoke чи перепривʼязка виграє. Вимкнути: `Server:GroupClaim:AutoRenewBindings=false`.
  Wire-протокол і схема БД без змін.

## [2.4.1] — 2026-11-06

### Changed

- **SDK і Roslyn на latest.** `global.json` пінить **SDK 10.0.403** (`rollForward: latestFeature`), `JSON-RPC.NET`
  2.9.0 → **2.10.0** (source generator на `Microsoft.CodeAnalysis.CSharp` 5.9.0). Для збірки з вихідників потрібен
  SDK **10.0.4xx+**: старіший компілятор пропускає генератор з `CS9057`. Docker-образ `sdk:10.0` і CI
  (`setup-dotnet 10.0.x`) уже на 10.0.4xx; SessionStart-хук ставить SDK через `dotnet-install.sh --jsonfile global.json`.
  Поведінка й wire-протокол без змін.

## [2.4.0] — 2026-11-06

### Added

- **Автоматичні релізи на кожен merge у `main`** (модель PRC). `auto-release.yml` + `scripts/auto-release.sh`
  ставлять тег `v*` і запускають `release.yml` на нього. Якщо PR сам підняв версію, тегується вона. Інакше
  conventional-commit bump (`feat` → minor, `!` → major, решта → patch) комітом `release: X.Y.Z`, і заповнений
  `[Unreleased]` стає секцією релізу. Merge, що змінює лише docs, тести чи CI, релізу не створює.

### Changed

- **Залежності на останніх stable-лініях.** `JSON-RPC.NET` 2.8.1 → **2.9.0**, `SignalCli.NET` 4.10.4 → **4.11.0**
  (System.Reactive 7), `MessagePack` 2.5.307 → **3.1.12** (сервер і `AdminCli`), `SQLitePCLRaw.bundle_e_sqlite3`
  2.1.14 → **3.0.5** (нативний SQLite на linux-x64/arm64 і win-x64 у publish на місці), тести на **xunit v3**
  (`xunit.v3.mtp-off` 4.0.2 на VSTest-хості, `xunit.runner.visualstudio` 4.0.1; тести передають
  `TestContext.Current.CancellationToken`). Поведінка й wire-протокол без змін;
  580/580 тестів.
- `release.yml` визначає версію й створює GitHub Release за типом ref (тег), а не за подією, тож працює і з
  dispatch від авто-релізу.

## [2.3.4] — 2026-11-06

### Added

- **Шлюз сповіщень однією командою** (`deploy/quickstart/`). `install.sh --domain … --extension-id … --team …`
  ставить Docker за потреби, збирає образ із релізного бандла `linux-{x64,arm64}-bundle` (SHA-256 з
  `SHA256SUMS`; без .NET SDK і токена до GitHub Packages), показує QR для привʼязки номера бота, піднімає
  шлюз за Caddy з Let's Encrypt і видає інвайт першого team-admin. У образі: `signal-link` (привʼязка з QR у
  терміналі) і `wsrpc-admin` (клієнт mTLS admin-порту: команди, інвайти, ролі, revoke). Номер привʼязується
  до старту шлюзу напряму через signal-cli, тож він без власника в сторі — спільний бот, через який шлють
  команди. Налаштування — `gateway.json` (auth, admission, group-claim, `AllowedOrigins` з
  `chrome-extension://<id>`). CI-воркфлоу `quickstart.yml` збирає образ і проганяє admin-сценарій.

### Fixed

- **Відправка у власну Signal-групу більше не падає з `-32602 Malformed recipient`.** Валідатор
  recipient'ів пропускав base64 group-id лише в gated shared-bot режимі (group-claim), а у звичайному
  `sendTextMessage` проганяв його як user-id і відхиляв. Тепер валідний group-id у recipients проходить і
  поза shared-bot режимом: акаунт уже звірено з principal (anti-IDOR не послаблено), членство в групі
  перевіряє signal-cli. Знайдено на інтеграції Home Assistant (сповіщення в групу «дому»).

## [2.3.3] — 2026-11-05

### Changed

- **Оновлено залежності.** `JSON-RPC.NET` 2.8.0 → **2.8.1** (MessagePack 2.5.307, StreamJsonRpc 2.26.150),
  `SignalCli.NET` 4.10.3 → **4.10.4** (Microsoft.Extensions 10.0.14), `StreamJsonRpc` 2.25.29 → **2.26.150**
  (сам тягне MessagePack 2.5.307; пін лишається нижньою межею), `Microsoft.Extensions.*`, `Microsoft.Data.Sqlite`,
  `System.IO.Hashing` → **10.0.14**, `SQLitePCLRaw.bundle_e_sqlite3` 2.1.12 → **2.1.14** (лінія 2.1.x), тестовий
  тулінг (`Microsoft.NET.Test.Sdk` 18.11.0, `coverlet.collector` 10.1.0, `Moq` 4.21.0). Поведінка й wire-протокол
  без змін.
- **Docker: Temurin JDK 25+36 → 25.0.5+8** (`deploy/Dockerfile`, `deploy/Dockerfile.from-source`) — образ
  більше не сидить на GA-збірці вересня 2025 без security-апдейтів. Архів тепер перевіряється SHA-256
  (`TEMURIN_SHA256`) перед розпакуванням, `curl -f` падає на HTTP-помилці замість розпакування сторінки помилки.

## [2.3.2] — 2026-11-05

### Added

- **Онбординг для не-браузерних клієнтів.** Клієнт без токена (не браузер) отримував `HTTP 401` ще до
  upgrade, тож pre-auth `redeemInvite` з 2.3.1 був доступний лише браузеру. Тепер такий клієнт пропонує
  зарезервований субпротокол **`wsrpc-onboarding`** і проходить на pre-auth сокет під auth-таймером;
  далі той самий шлях, що й у браузера: `redeemInvite` → ack `{identityId, token}` → `pop.challenge` →
  `pop.prove`. Без токена й без цього субпротоколу — як і раніше `401`. Потрібно, зокрема, для
  Home Assistant-інтеграції `ha-signal-wsrpc`.
- **Release: all-in-one Linux-бандли** `SignalCliNet.WsRpcServer-<ver>-linux-{x64,arm64}-bundle.tar.gz`
  (self-contained сервер + Temurin JRE 25 + для arm64 `libsignal_jni` aarch64) і `SHA256SUMS`;
  додано publish `linux-arm64` (`deploy/bundle-linux.sh`). Лише glibc — libsignal не має musl-збірок.

### Fixed

- Pre-auth `redeemInvite` приймається лише в стані `AwaitingAuthenticate` і лише зі скалярним `id`
  (рядок/число): кадр після close або з `id`-об'єктом/масивом/`null` більше не витрачає одноразовий
  інвайт (→ `4401`).

### Docs

- `docs/self-host.md`: receive-mode приведено у відповідність до коду (дефолт `on-start`,
  `SignalCli:ContinuousReceive`; `GroupClaim:Enabled=false` receive не вимикає; manual-режим отримує
  вхідні, поки є WS-підписка); `AuthTimeoutSeconds` діє і на onboarding-сокет.

## [2.3.1] — 2026-11-05

### Fixed

- **`redeemInvite` недосяжний при `Server:Auth:Enabled=true`.** Новий пристрій ще не має токена, а
  pre-auth стан приймав лише `authenticate`, тож онбординг через інвайт закривав з'єднання `4401`.
  Тепер браузерний клієнт без токена може першим кадром надіслати `redeemInvite`: отримує
  `{identityId, token}` і одразу `pop.challenge` на виданий токен (той самий PoP-шлях). Одна спроба на
  з'єднання, відмова → error-кадр і close `4401 invalid`. Код, ключ і токен не логуються.

## [2.3.0] — 2026-11-05

### Added

- **Команди й сповіщення за alias (`add-team-notify`).** Команда — набір identity, що шлють у спільні чати
  через shared-bot. Адмін шлюзу: `createTeam`, `listTeams` (видно команди без team-admin),
  `adminSetTeamRole`, `createInvite(teamId, teamRole, maxRedemptions)`. Team-admin: `createTeamInvite`
  (multi-use, лише у свою команду), `listTeamMembers`, `setTeamRole`, `removeTeamMember`,
  `listTeamBindings`, `revokeTeamBinding`.
- **Alias-адресати** `alias:all|admin|dir:<id>|login:<id>` у `sendTextMessage`. Прив'язка — через
  `requestGroupClaim(alias)` (той самий claim-флоу й anchor-модель). Alias резолвиться лише в команду
  виклику; чужий/неіснуючий → `-32007` (anti-oracle).
- **Coalescing за чатом:** `Notify:CoalesceWindowSeconds` (дефолт 300, `0` вимикає). Перше повідомлення —
  одразу, наступні у вікні — одним у кінці вікна. Поставлене в чергу повертає `results: []`, `timestamp: 0`.
  Нова мітка метрики `wsrpc.app.sends{result="coalesced"}`.
- Новий код помилки **`-32013`** — команда мусить зберегти хоча б одного team-admin.

### Changed

- **Dedup групових send'ів — за чатом:** для send у рівно одну групу ключ `(groupId, messageId)` замість
  `(identity, messageId)`; рядки чистяться за `Notify:DedupTtlHours` (дефолт 72). Per-identity dedup решти
  send'ів незмінний.
- Інвайти: `max_redemptions` (дефолт 1 — one-time поведінка незмінна) з атомарним інкрементом погашень.
- Міграція durable-схеми **v8**: таблиці `teams`, `team_members`, `team_bindings`; колонки
  `invites.team_id/team_role/max_redemptions/redemptions`, `group_claims.alias`. Наявні дані не змінюються.

## [2.2.0] — 2026-07-17

### Changed

- **Вхідні повідомлення знову працюють — бандл піднято до signal-cli `0.14.6`.**
  `SignalCli.NET` `4.10.2` → `4.10.3`, `SignalCli.Runtime` `0.14.3.1` → `0.14.6.1`
  (signal-cli `0.14.3` → `0.14.6`). Причина — upstream
  [signal-cli#2059](https://github.com/AsamK/signal-cli/issues/2059): приблизно з 10 червня 2026
  Signal-сервер перестав слати `serverGuid` у частині **sealed-sender** конвертів, і signal-cli
  ≤0.14.4.1 дропав **ВСІ** такі вхідні повідомлення з `NullPointerException` у
  `SignalServiceContent.createFromProto` (надсилання не зачеплене). Проявилось на живому сервері
  після переходу на `on-start` (2.1.0): дренаж офлайн-беклогу дав 120×`getServerGuid must not be
  null`. Фікс приземлився в signal-cli 0.14.5; беремо 0.14.6 (latest). JDK-вимога незмінна — **25**.
  Додатково `SignalCli.NET 4.10.3` робить receive-диспетчер стійким до порожніх нотіфікацій
  (лог-і-скіп замість NRE-спаму).

## [2.1.0] — 2026-07-17

### Changed

- **Receive-mode за замовчуванням — `on-start` (безперервний auto-receive), розв'язаний із GroupClaim.**
  Раніше демон стартував у `--receive-mode=manual`, доки не ввімкнено `Server:GroupClaim:Enabled`.
  Manual тримає authenticated receive-websocket до Signal-серверів відкритим лише поки клієнт активно
  підписаний (`subscribeReceive`); у проміжках без підписника акаунт **офлайн для вхідних** і Signal-
  протокол деградує: виснаження one-time prekey (нові контакти не можуть встановити сесію), відсутні
  delivery/read-receipts, вхідна черга на сервері не спорожнюється, а linked-device (вторинний пристрій)
  не синкає групи/контакти/sent-транскрипти. Тепер `on-start` — дефолт: демон тримає receive-websocket
  неперервно від старту, незалежно від наявності підписаних клієнтів і від GroupClaim.

### Added

- **`SignalCli:ContinuousReceive`** (bool, дефолт `true`) — явний перемикач receive-mode:
  `true` ⇒ `--receive-mode=on-start`, `false` ⇒ opt-in send-only (`--receive-mode=manual`).
  `Server:GroupClaim:Enabled` і далі **форсує** continuous попри цей ключ (сканеру claim-кодів потрібен
  вхідний потік, R3.1). Ключ читається у `Program.ApplySignalCliConfig` (пінить `ReceiveModeConfigTests`).

## [2.0.1] — 2026-07-17

### Added

- **Admin per-binding revoke** — `revokeBinding(identityId, bindingId)` (admin RPC, mTLS-порт):
  хірургічно анулює ОДИН group-binding чужої identity (на відміну від `revokeIdentity`, що нукає всю
  identity). Ownership-guard: binding мусить належати вказаній identity, інакше `InvalidParams`
  (анти-oracle); подія `admin_binding_revoked` у tamper-evident audit-trail. Закриває опційний
  пункт `add-invites-admin` task 2.4.

## [2.0.0] — 2026-07-17

Хвиля безпеки Фази 2/3: із loopback-only мосту (Фаза 1) сервер стає придатним для
**shared-bot** розгортання (кілька identity за одним привʼязаним номером) — з default-deny
авторизацією, автентифікацією, admission-контролем та durable-станом на шифрованому томі.

> **Сумісність за замовчуванням.** Усі нові поверхні **gated і вимкнені за замовчуванням**
> (`Server:Auth:Enabled`, `Server:Admission:Enabled`, `Server:GroupClaim:Enabled` = `false`).
> За дефолтної конфігурації поведінка Фази 1 — **loopback, full-access — незмінна**.
> Винятки: `Server:Heartbeat` (адитивні нотіфи, увімкнено) і mTLS admin-порт `Server:Admin`
> (loopback-only `127.0.0.1:9443`). Про увімкнення shared-bot-фіч — `docs/self-host.md`,
> `docs/shared-bot.md`, `deploy/DEPLOYMENT.md`.

### Added

- **Авторизація — default-deny chokepoint** (`add-authz-chokepoint`, capability `authz-isolation`).
  Pre-dispatch фільтр `AuthorizingSignalJsonRpc` із декларативним реєстром політик
  (`Public` / `IdentityOnboarding` / `AccountCommand` / `AccountQuery`); метод без явної політики →
  `-32601` ще до виконання. `SignalPrincipal` виводить набір дозволених акаунтів з identity, ніколи
  з аргументів (анти-IDOR); outbound `ReadOutputFilter` fail-closed (виняток → error, ніколи raw);
  `RecipientValidator` (нормалізація E.164/group-ID на chokepoint); `RpcErrorSanitizer` (generic-текст
  клієнту, деталі — лише в серверний лог); `apiVersion` + capability-negotiation у handshake.
- **Secure-deploy та durable-persistence** (`add-secure-deploy-persistence`, capability `secure-persistence`).
  G1 exclusive data-dir lockfile (другий процес на тому ж томі не стартує); авто-генерація й
  persist-once (CSPRNG, `0600`) TLS CA + server-cert + admin-cert + пепперів на first-boot; durable
  SQLite-стор (WAL, `integrity_check` на старті, `PRAGMA user_version` міграції, шифрований
  backup/restore); D4 fail-closed startup (відмова стартувати на не-loopback без auth/TLS,
  `[OptionsValidator]` + `ValidateOnStart`); публічна експозиція — через reverse-proxy з TLS 1.3.
- **Автентифікація — opaque-токен + Proof-of-Possession** (`add-authn-token-pop`, capability `authn`).
  Opaque bearer `ptzh_<pepperVer>_…_<checksum>` (≥256-bit CSPRNG; at-rest `HMAC-SHA256` з окремим
  пеппером; серверний стор — єдине джерело правди, жодних claims у токені); PoP device-ключем
  ECDSA P-256 (nonce bound до conn-id) раз на зʼєднання; bearer у handshake через
  `Sec-WebSocket-Protocol`-субпротокол + fallback `authenticate`; in-band close `4401`
  (`invalid`/`expired`/`revoked`) та `4408` (auth-timeout); T5 token-renewal через PoP;
  enrollment device-pubkey (TOFU під one-time інвайтом).
- **Admission-контроль і rate-limits** (`add-admission-rate-limits`, capability `admission-control`).
  Єдина admission-функція на chokepoint (global-pause → per-user floor → new-recipient window →
  aggregate budget, short-circuit на першому deny); бот-бюджет reserve-then-send із durable-резервацією
  блоками (zero over-send, форфейт залишку на рестарті); per-connection msg-rate й in-flight cap,
  per-identity connection cap, idle-timeout, server-wide gate до signal-cli; відмови **in-band**
  `-32005` (`retry_after`) / WS close `4429`.
- **Link-сесії** (`add-link-sessions`, capability `account-linking`). Link-session state-machine
  (256-bit `sessionId`, TTL 120с, one-time, rate-limit 3/хв/identity); атомарний anti-griefing consume
  (гашення лише якщо identity ініціатора збіглася); takeover-захист (target = спільний бот → лише
  admin); приватний bind нового власного номера до caller (R3.5).
- **Інвайти та admin-поверхня** (`add-invites-admin`, capability `admin-and-invites`). Інвайти
  (≥96-bit код, per-code attempt cap G12 з атомарним інкрементом); admin bootstrap (перша identity →
  `role=admin`, ідемпотентно; pre-existing Phase-1 акаунт bind-иться до admin, не orphan);
  **окремий mTLS admin-порт** (client-cert = креденшел, дефолт `wss://127.0.0.1:9443`);
  admin-поверхня (`createInvite` / `revokeIdentity` каскад / `listAccounts` all — read-only нагляд);
  tamper-evident audit hash-chain (без токенів/номерів). Reference-клієнт — `example/AdminCli`.
- **Group-claim та per-account receive** (`add-group-claim-receive`, capability `group-claim`).
  Per-account receive-роутер (S11, R3.5-ізоляція: own-linked incoming → лише власнику, shared-bot-потік →
  лише сканеру); group-claim флоу (`requestGroupClaim` → one-time код TTL ~10 хв → вставлення в чат →
  атомарний consume-and-bind; anchor-модель T2: перевірка `anchorAci ∈ members(G)` на кожен send);
  безперервний авто-receive за прапорцем; send-gate групових повідомлень по активному binding.
- **Ops та observability** (`add-ops-observability`, capability `operations`). App-`Meter`
  (`AppDiagnostics`, tag-allowlist без identity/recipient); V10 catch-матриця
  (`RateLimitException` → `-5`, `CaptchaRequiredException` → `-6`, `UntrustedIdentityException` → `-4`,
  + non-RPC Timeout/OperationCanceled/…); реактивний global-pause бота на `-5`/`-6` (живить
  admission-gate); server-heartbeat нотіфи `{seq, timestamp, paused}` `<25с`; durable idempotency-dedup
  (ключ `(identityId, messageId)`, канон **at-most-once**, dedup-lookup ПЕРЕД admission-функцією).

### Changed

#### ⚠️ BREAKING (wire-протокол)

- **`finishLink`** тепер приймає `{ sessionId, deviceName }` замість `{ deviceLinkUri, deviceName }`:
  клієнт передає one-time `sessionId`, отриманий зі `startLink`, а **не** сирий device-link URI. Сирий
  URI живе лише в серверному сторі (in-memory, TTL 120с) і ніколи не логується.
- **`startLink`** тепер повертає `{ sessionId, deviceLinkUri }` (раніше — лише `{ deviceLinkUri }`) і
  приймає опційний `targetAccount` (takeover-guard: лінк на вже привʼязаний спільний бот → лише admin).
- Handshake несе клієнтський **`apiVersion`**; version-mismatch → типізована «upgrade required»,
  а не тихий `-32601` чи мовчазний behavioral-break.

#### Інше

- Усі нові фічі gated і **вимкнені за замовчуванням** (`Server:Auth`, `Server:Admission`,
  `Server:GroupClaim` = `Enabled:false`) — Фаза-1 loopback-full-access за дефолту незмінна. Винятки:
  `Server:Heartbeat:Enabled = true` (адитивні нотіфи, send-поведінка незмінна) і mTLS admin-порт
  `Server:Admin:Enabled = true`, обмежений loopback (`127.0.0.1:9443`, client-cert).
- `Server:MaxMessageSizeBytes` дефолт — **64KB** (замість framework-default 100MB; менша стеля пам'яті
  на кадр, кадр понад ліміт → close `1009`).
- Durable-стан живе у `Persistence:DataDirectory` (дефолт `data/`, у контейнері `/data`) і **МУСИТЬ**
  бути на платформно-шифрованому томі (R3.7) — at-rest шифрування є відповідальністю платформи, не застосунку.
- Секрети більше не передаються через env — авто-провіжняться на томі (`0600`, persist-once на first-boot).

### Dependencies

- **SignalCli.NET** 4.10.1 → **4.10.2**.
- **JSON-RPC.NET** 2.7.0 → **2.8.0**.
- Додано (durable-стор, токен-checksum, options-валідатори): `Microsoft.Data.Sqlite` 10.0.10,
  `SQLitePCLRaw.bundle_e_sqlite3` 2.1.12 (explicit override транзитиву — GHSA-2m69-gcr7-jv3q),
  `System.IO.Hashing` 10.0.10, `Microsoft.Extensions.Options` / `Microsoft.Extensions.Configuration.Binder` 10.0.9.
- **SignalCli.Runtime** 0.14.3.1 і вимога **JDK 25** (signal-cli 0.14.3) — без змін.

## [1.1.0] — Фаза 1 (baseline, as-built)

Базовий стан до хвилі безпеки: loopback-only WebSocket JSON-RPC 2.0 міст між **SignalCli.NET**
(supervised `signal-cli`) і клієнтами. Керування акаунтами/групами, лінкування пристрою
(`startLink`/`finishLink` зі старою `deviceLinkUri`-сигнатурою), надсилання text/attachment/sticker,
підписка на події, health-check і авто-рестарт `signal-cli`. Bind — тільки `127.0.0.1` (D4);
без auth/admission/persistence-шарів (див. `## [2.0.0]`).

[2.0.0]: https://github.com/07artem132/SignalCliNet.WsRpcServer/releases/tag/v2.0.0
[1.1.0]: https://github.com/07artem132/SignalCliNet.WsRpcServer/releases/tag/v1.1.0
