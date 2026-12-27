# Home link protocol (PC service -> home server)

The PC service "dials home" to a small server on the owner's always-on machine. Outbound HTTPS only; his PC needs
no inbound path. Nothing in a voice turn waits on this link: every call is fire-and-forget with local buffering.

## Identity

- On first run the PC generates an ECDSA P-256 key pair (`%LocalAppData%\Shamash\home-key.pem`, PKCS#8 PEM, file
  ACL: user only). The public key is sent once at registration; the private key never leaves the PC.
- Registration needs the shared **enrolment token** (`homeEnrolToken` in config.json). It only guards registration;
  every later call is authenticated by signature, not by the token.
- The server assigns a `clientId` (opaque string, e.g. `c_7f3a…`). The PC stores it next to the key
  (`home-client.json`: `{ "clientId": "...", "registeredAt": "..." }`).

## Signing

Every call except `register` carries:

```
X-Shamash-Client: <clientId>
X-Shamash-Timestamp: <unix seconds, UTC>
X-Shamash-Signature: <base64 of the DER-encoded ECDSA-SHA256 signature>
```

The signed message is the UTF-8 bytes of `"<timestamp>\n<lowercase hex SHA-256 of the request body>"` (body may be
empty: hash of zero bytes). The server rejects timestamps more than 300 s from its clock, unknown or revoked clients,
and bad signatures with `401`. Replays inside the window are accepted (calls are idempotent).

The `401` body says why, as JSON `{"error": ...}`:

- `"unknown client"`: no such clientId. The client registers again.
- `"revoked"`: the client was revoked. The client registers again.
- `"bad signature"`: the signature does not verify against the registered key (or the timestamp is not an integer).
- `"stale timestamp"`: the signature is valid but the timestamp is outside the window. This body also carries
  `"serverTime": "<ISO 8601 UTC>"` and `"serverUnix": <int>`. The server checks the signature first, so only the key
  holder ever sees this answer.

A client with a wrong clock must not break the link: on a `401` with `serverUnix` it keeps the offset
(`serverUnix` minus its own unix time), signs with `now + offset` from then on, and retries the same request once
without re-registering. Clients may also take the offset from `serverTime` in any successful heartbeat reply. Only a
`401` without `serverUnix` calls for re-registration.

## Endpoints (JSON, `Content-Type: application/json`)

### `POST /api/register`

Request: `{ "enrolToken": "...", "publicKeyPem": "-----BEGIN PUBLIC KEY-----…", "name": "<machine name>",
"version": "<service version>", "test": true }`
`test` is optional (boolean, default false; any other type is `400`): `true` marks the client as a test machine, which the
UI hides by default together with its phones, turns and logs. Registering again with the same key and `test: true` also
sets the flag; the flag is never cleared through the API (only the UI button does).
Response `200`: `{ "clientId": "..." }`. `403` on a wrong token. Registering again with the same public key returns
the same `clientId` (idempotent); a new key under an existing name creates a new client (the old one stays until
revoked in the UI).

### `POST /api/heartbeat` (signed)

Request:
```json
{
  "version": "0.1.21+sha",
  "uptimeSeconds": 12345,
  "health": "idle|busy|error|starting",
  "lastTurnAt": "2026-11-27T13:07:30Z" | null,
  "turnsToday": 7,
  "usageToday": { "calls": 21, "input": 9000, "cacheWrite": 0, "cacheRead": 120000, "output": 2100 } | null,
  "lastError": { "at": "...", "stage": "llm", "message": "..." } | null,
  "phone": { "lastSeenAt": "...", "batteryLevel": 71, "charging": true } | null,
  "machine": { "name": "...", "os": "Windows 11 ...", "officeInstalled": true, "indexOk": true,
              "display": { "office": { "c2rProducts": "O365ProPlusRetail", "c2rVersion": "16.0.17928.20156", "c2rChannel": "492350f6-3a01-4f97-b9c0-c7c6ddf67d60", "platform": "x64", "outlookExeVersion": "16.0.17928.20156", "msiOffice": false, "uiTheme": 4, "outlookGeneral": { "ReadingPane": 1 } },
                           "reader": { "installs": [ { "key": "DC", "exeVersion": "25.1.20467.0" } ], "prefs": { "DC": { "originals": { "iAccessColorPolicy": 2, "bAccessOverrideDocColors": 0, "cAccessTextColor": { "iAccessRed": 255 } }, "access": { "bOverrideLineArtColors": 1 } } } } } } | null,
  "update": "0.1.36 downloaded, waiting for the 03:00-05:00 window",
  "pendingUpdate": "0.1.36" | null,
  "test": true
}
```
`machine.anthropicKeyHint` is the last 4 characters of the Anthropic key the PC is running with, or `null` (PC 0.1.44 or later); the client page shows it as "Anthropic key on the PC: ...abcd".
`machine.indexOk` is the cached result of the PC's Windows Search probe (a one-row index query every 5 minutes and after each document search): `true` if the index answered, `false` if it failed, `null` before the first probe.
`machine.display` is an optional, read-only probe of display settings (Office Click-to-Run version/channel, Outlook `UI Theme` and every value of `Options\General`, Adobe Reader/Acrobat accessibility colour preferences and exe versions) recomputed at most every 6 hours on Windows and omitted elsewhere; absent items are `null`, strings are cut to 100 characters, binary values appear as `{"binaryLength": n}`, and no file paths are sent.
`test` is optional (boolean, any other type is `400`) and sent only by test machines (`homeTest`): `true` sets the
client's test flag on the server, absent or `false` changes nothing, so a flag can only be removed in the UI. Phones have
no flag of their own: a phone counts as a test phone while its PC is a test client.
Response `200`:
```json
{ "serverTime": "2026-11-27T13:08:00Z", "desiredVersion": "0.1.21" | null, "hold": false,
  "commands": [ { "id": "k_1a2b3c4d", "type": "check_update" | "restart" | "set_anthropic_key", "args": {} } ] }
```
Steering, set per client in the UI (the front page's global desired version and hold apply too; `hold` is true if
either is set):

- `update` (PC heartbeat): the PC's update state text, as in its status window. `pendingUpdate`: the version downloaded
  and waiting to be applied, or null.
- `hold`: the PC skips its periodic update checks while it is true.
- `desiredVersion`: recorded by the PC and shown in the status window. Pinning is not implemented: Velopack still
  updates to the latest GitHub release.
- `commands`: one-shot. The server clears the queue when it sends the reply, so a command is delivered once (there is
  no acknowledgement). Command types: `check_update` (check for an update now) and `restart` (restart the service;
  a PC without a restart path logs a warning and ignores it). `set_anthropic_key` (PC 0.1.44 or later) carries `args: {"key": "sk-ant-..."}`, queued from the client page's "Replace Anthropic API key" form (the server only accepts a trimmed value starting with `sk-ant-` and without whitespace, never renders it back and deletes it from the queue when the reply is sent). The PC checks the key with `GET https://api.anthropic.com/v1/models`: HTTP 401/403 keeps the current key; a network error or other status still saves it. It sets `anthropicApiKey` in `config.json` (other fields kept), then exits cleanly so the scheduled-task watchdog starts it again within 5 minutes with the new key (if the `ANTHROPIC_API_KEY` environment variable is set it would override the file, so the PC only warns and does not restart). Only the last 4 characters are ever logged. A PC ignores types it does not know.

### `POST /api/turns` (signed)

Request:
```json
{ "turns": [ { "turnId": "pclink-20261127-130730", "time": "2026-11-27T13:07:30Z", "record": { "...": "the per-turn JSON" } } ] }
```
A finished background job (docs/link-protocol.md, "Notify") uploads one more record of this kind, `turnId` `pclink-<time>-job<N>` (not written under `pclink/`), with `"kind":"job"`, `transcript` `job N: <tool>` and `reply` the spoken notify text so the server's turn pages show it unchanged, plus `job` (`id`, `tool`, `input`, `seconds`, `resultChars`, `resultPrefix`, `notifyId`), `timingsMs.total` (job runtime), `ttsBytes`, empty `toolCalls`, `usage` of the summary call and `done`. The log lines `job N: ...` and `notify N: ...` are uploaded with the other turn lines.

At most 200 per call (the PC sends up to 50). `turnId` is the base name of the file the PC writes under `pclink/`
and is unique per client; `record` is that file's content as is (it carries, among others, `audioMs`: milliseconds of microphone
audio the PC received for the turn, 16 kHz mono 16-bit, so a double tap (~400) reads differently from a silent 6 s turn). Items whose `(client, turnId)` already exist are
ignored, so retries are safe. Response `200`: `{ "accepted": N, "duplicates": M }`. `400` on a malformed body or more
than 200 turns. The PC queues turns in memory only (500 at most, oldest dropped): a restart or a long outage loses the
unsent ones.

### `POST /api/logs` (signed)

Request: `{ "lines": [ { "time": "2026-11-27T13:07:30Z", "level": "Warning", "message": "..." } ] }`, at most 500 per
call. Response `200`: `{ "accepted": N }`. `400` on a malformed body or more than 500 lines. The PC sends Warning and
above, plus Information lines starting `turn:`, `tool:`, `llm usage:` or `missing feature:`.

## Pairing the phone with the PC (relay)

The phone never carries a compiled-in PC address. The PC reports where it listens in every heartbeat, the owner pairs
the phone with that PC once by scanning a QR code, and the phone then reads the PC's current link record from the
server. One household may hold several PCs; a phone is paired with exactly one.

### What the PC reports: `link` in the heartbeat

The heartbeat body gains one object (omitted while the link server is not running):

```json
"link": { "addresses": ["192.168.1.50", "10.8.0.3"], "port": 8777,
          "certSha256": "<lowercase hex SHA-256 of the DER certificate>", "token": "<link token>" }
```

- `addresses`: the PC's IPv4 unicast addresses on interfaces that are up, loopback and 169.254/16 excluded, the
  address that routes to the default gateway first. The phone tries them in order.
- `certSha256`: the self-signed TLS certificate the link server presents (see link-protocol.md). The phone pins it;
  there is no hostname check.
- `token`: the shared secret the phone must send in its `hello`. The server stores the whole `link` object as the
  client's current record and shows addresses, port and the fingerprint in the UI (the token is masked).

### `POST /api/pairing` (signed by the PC)

Request: `{}`. Response `200`: `{ "code": "<8 upper-case letters/digits, no 0/O/1/I>", "expiresAt": "<ISO 8601 UTC>" }`.
A code is valid for 10 minutes and for one registration. Asking again replaces the PC's outstanding code. The PC
shows the QR code and the code as text (manual entry fallback) in its status window.

QR payload: `shamash://pair?home=<home API base URL, URL-encoded>&pc=<clientId>&code=<code>`.

### `POST /api/phones/register`

Request: `{ "code": "...", "publicKeyPem": "-----BEGIN PUBLIC KEY-----…", "name": "<phone model>", "version": "<app version>" }`
Response `200`: `{ "phoneId": "p_…", "pcClientId": "c_…", "pcName": "..." }`. `403` `{"error": "bad code"}` on an
unknown, expired or used code. A phone whose public key is already registered keeps its `phoneId` and is re-bound to
the code's PC (re-pairing after a PC reinstall or a second PC). The phone stores `phoneId`, `pcClientId` and the home
URL next to its key. Phone ids start with `p_`, PC ids with `c_`; the signing scheme and headers are the same as for
PCs, and the server resolves `X-Shamash-Client` in the phones table when the id starts with `p_`.

### `GET /api/phones/me/pc` (signed by the phone)

Response `200`:
```json
{ "serverTime": "...", "pcClientId": "c_…", "pcName": "...", "pcLastSeenAt": "..." | null,
  "link": { "addresses": [...], "port": 8777, "certSha256": "...", "token": "..." } | null }
```
`link` is null until the PC has sent a heartbeat with one. `401` as for any signed call (`"unknown client"` /
`"revoked"` also apply to phones: the phone then shows "not paired" and the owner scans again). A revoked PC gives
`410` `{"error": "pc revoked"}`.

The phone asks at app start, every 10 minutes, and right after a failed connection to the PC. It keeps the last
answer on disk and uses it whenever the server cannot be reached. A turn never waits on this call: if the cached
record fails the turn fails (grey error) and the refresh runs in the background for the next press.

### `POST /api/phones/heartbeat` (signed by the phone)

Request: `{ "version": "0.1.26", "uptimeSeconds": 123, "battery": { "level": 71, "charging": true, "chargingNotWell": true } | null,  // chargingNotWell only when set
"lastError": { "at": "...", "stage": "link|home|audio", "message": "..." } | null,
"update": "idle|downloaded <v>|installed <v> at <ISO time>|failed <why>" }`
Response `200`: `{ "serverTime": "..." }`. Every 5 minutes and at start. This is how the owner sees the phone's
battery while nobody presses the button (the per-turn report in the link `hello` stays). `update` is the phone's self-update state (optional; the server ignores fields it does not know and does not store this one yet).

## Status samples (from 0.1.42)

Heartbeats say how a device is now; they cannot say, for a past afternoon, whether the PC was awake while the phone
could not reach it. Samples do: both the PC and the phone record one small status sample every 60 s, keep it in a
bounded on-disk queue, and upload the queue to the home server. A sample that could not be sent while home was
unreachable is sent later, so a missing minute on the server means the device was not running (PC asleep, off or the
service dead; phone off or app dead), never "the internet was down".

### `POST /api/samples` (signed, by a PC or a phone)

Request: `{ "samples": [ { "at": "2026-12-18T15:22:00Z", ... }, ... ] }`, at most 500 per call, oldest first.
The server resolves the device from `X-Shamash-Client` (`c_` PC, `p_` phone) and stores each sample as is, keyed by
`(device, at)`; a sample whose key already exists is ignored, so retries are safe. Response `200`:
`{ "accepted": N, "duplicates": M }`. `400` on a malformed body, more than 500 samples, or a sample without a string
`at`. Samples are kept `HOME_SAMPLE_RETENTION_DAYS` days (default 35), independent of `HOME_RETENTION_DAYS`.

Client rules (both sides):

- Take a sample every 60 s while running (first one at start). `at` is UTC, to the second, using the clock offset the
  client already keeps for signing.
- Append to a local queue file (one JSON object per line). Cap it at 20160 samples (14 days); drop the oldest beyond.
  The queue survives restarts.
- After every heartbeat attempt that reached the server (any HTTP answer), send the oldest pending samples in
  batches of up to 500 until the queue is empty or a call fails; remove a batch from the file only after its `200`.
  Samples never delay a turn and never reach the screen.

### PC sample

```json
{ "at": "...", "v": "0.1.42", "health": "idle|busy|error|starting",
  "linkListening": true, "addresses": ["10.0.0.4"],
  "listeners": 1, "listenOpens": 0, "listenCloses": 0, "turnHellos": 0, "badTokens": 0,
  "lastPhoneAt": "..." | null, "homeOk": true }
```

- `linkListening`: the link server is accepting connections. `addresses`: as in the heartbeat `link` (no token, no
  cert hash: samples never carry secrets).
- `listeners`: phones holding a `listen` socket right now. `listenOpens` / `listenCloses` / `turnHellos` / `badTokens`:
  counts since the previous sample.
- `lastPhoneAt`: the last time any phone connection (listen or turn) said `hello` successfully.
- `homeOk`: whether the most recent home call succeeded (false while the PC cannot reach the home server).
- A gap of more than 120 s between two samples is how sleep shows: the PC writes no samples while asleep.

### Phone sample

```json
{ "at": "...", "v": "0.1.42",
  "pc": "up|down|unpaired", "pcAddr": "10.0.0.4" | null, "pcError": "..." | null, "pcUpSince": "..." | null,
  "wifi": { "connected": true, "ssid": "..." | null, "ip": "10.0.0.7" | null },
  "screen": "idle|listening|working|speaking|error|...", "errorKind": "no_network|..." | null, "screenSince": "...",
  "battery": 71, "charging": true, "charge": "charging", "currentAvg": 412000 | null, "dischargeSign": -1 | null,
  "homeOk": true }
```

- `charge`: `charging`, `charging_not_well`, `not_charging` or `full`. `charging_not_well` = plugged in (so `charging` is
  still true) but the battery has been draining: BATTERY_PROPERTY_CURRENT_NOW averaged over 5 s windows showed net
  current out of the battery for 60 s (typically a phone sitting slightly off its Qi coil). It clears after 60 s of
  zero/inward current, never sooner than 2 minutes after it began, and never applies when the battery is full or
  at 99% or more. `currentAvg`: the last 5 s average in raw device units (usually microamps), sign as the device reports
  it, null when the device has no current reading. `dischargeSign`: the sign (1 or -1) the device reports while
  unplugged, learned automatically (null until learned; from 6 unplugged windows of one sign, or while plugged from
  6 windows of one sign during which the level rose a point; the first value wins). `charging_not_well` is never
  reported while it is null.

- `pc`: whether the phone's long-lived `listen` socket to the PC is open at sample time (`unpaired` with no PC record).
  `pcAddr`: the address it is connected to, or the last one tried. `pcError`: the last connect failure since the previous
  sample (null if none), at most 200 chars. `pcUpSince`: when the socket last opened, null while down.
- `wifi`: the active Wi-Fi network, SSID if readable, the phone's IPv4 on it.
- `screen`: the session state shown (lower-case enum name); `errorKind` when `screen` is `error`; `screenSince`: when
  that state began. A grey screen stays until tapped, so `screen` alone does not say the PC is unreachable; `pc` does.

### Phone heartbeat history

From 0.1.42 the server also keeps every phone heartbeat (`phone_heartbeats`, same retention as PC heartbeats) and stores
its `update` field, besides the latest-value columns on the phone row.

### Timeline UI

The client page links a **Timeline** (`/timeline/<clientId>?day=YYYY-MM-DD`, default today, Asia/Jerusalem days): one
row of 1440 minute cells per lane, PC lanes from the PC's samples (sample present = awake, link listening, a phone
listener held) and phone lanes from each paired phone's samples (sample present = app running, PC link up, Wi-Fi
connected, screen grey, charging, charging poorly), hover shows the minute and the raw values. Below it, **Disconnects while awake**:
every run of 3 or more minutes where the PC has a sample with `linkListening` true and the phone has a sample with `pc`
not `up`, with start, end, duration, the phone's `pcError` and Wi-Fi at the time; and a summary line for the day
(minutes PC awake, minutes phone up, minutes both up and linked, minutes of disconnect while awake).

## Status for the monitor app (home server, 2026-12-20)

`GET /status.json` on the **UI** listener (so behind the household client certificate, like every UI page; no
signature). Read-only, no secrets (no tokens, keys, link records, turn content or mail). Test clients and their phones
are left out unless `?test=1`. Times are ISO 8601 UTC; "today" is the Asia/Jerusalem day.

```json
{ "serverTime": "...",
  "pcs": [ {
    "id": "c_…", "name": "DESKTOP-…", "lastSeenAt": "...", "version": "0.1.43", "health": "idle",
    "update": "up to date", "uptimeSeconds": 7356, "lastError": { "at": "...", "stage": "...", "message": "..." } | null,
    "lastTurnAt": "..." | null, "turnsToday": 3, "costToday": 0.12 | null,
    "lastSampleAt": "..." | null, "linkListening": true | null, "phoneListeners": 1 | null,
    "uncleanExitsToday": 0,
    "today": { "pcAwakeMin": 412, "phoneUpMin": 600, "linkedMin": 400, "disconnectAwakeMin": 7,
               "disconnects": [ { "start": "...", "end": "...", "minutes": 7, "pcError": "..." } ] },
    "phones": [ { "id": "p_…", "name": "Pixel 7 Pro", "lastSeenAt": "...", "version": "0.1.42",
                  "battery": 35, "charging": true, "update": "downloaded 0.1.43",
                  "charge": "charging|charging_not_well|not_charging|full" | null,   // latest sample
                  "lastError": { ... } | null, "lastSampleAt": "..." | null, "pc": "up|down|unpaired" | null,
                  "screen": "idle" | null } ]
  } ] }
```

- `lastSampleAt`, `linkListening`, `phoneListeners`, `pc`, `screen`: from the newest status sample of that device.
- `uncleanExitsToday`: PC log lines today starting `service: previous run`.
- `today`: the same numbers and runs as the Timeline page for today (one phone: the first paired phone; the
  `disconnects` list is per PC with that phone).
- `costToday`: as on the front page, null if unknown.

## Pairing UI

The PC's page lists its paired phones (name, version, last seen, battery, revoke) and the outstanding pairing code
if any. The front page shows each phone's battery and charging state next to its PC.

## Server side

- Two listeners in one container: the **API** (`/api/*`, public site, Let's Encrypt) and the **UI** (`/`, behind the
  owner's house client certificate). Data in SQLite under `/data`. Retention: one year (nightly cleanup).
- The UI shows: clients (last seen, version, revoke), today's token cost, errors, phone battery/charging, global update
  controls (desired version, hold), and per client: the last 50 turns (full record on its own page), the last 300 log
  lines with a level filter, hold / desired version, and buttons that queue `check_update` and `restart`. A
  "missing features" page lists turns that called `report_missing_feature`. Turns and logs are kept for the retention
  window.

## PC side

- Heartbeat every `homeHeartbeatMinutes` (default 5) and right after startup; registration happens lazily when
  `homeUrl` and `homeEnrolToken` are set and no `home-client.json` exists. Failures are logged once per state change and
  retried with backoff (max 30 min). Settings: `homeUrl`, `homeEnrolToken`, `homeHeartbeatMinutes` (config.json or
  `SHAMASH_HOME_URL`, `SHAMASH_HOME_ENROL_TOKEN`, `SHAMASH_HOME_HEARTBEAT_MINUTES`). `homeTest` / `SHAMASH_HOME_TEST=1`
adds `"test": true` to the register body and every heartbeat (omitted when off).
