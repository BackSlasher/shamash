# Phone-to-PC link protocol (v2: `wss://` with a pinned certificate and a shared token, LAN only)

One WebSocket connection per conversation turn, opened by the phone to `wss://<pc>:8777/`. Besides those, an idle phone keeps one long-lived `listen` socket to the same URL, on which the PC pushes `notify` (see "Notify: finished background jobs").

## Transport and authentication (v2)

- The PC listens with TLS only. On first run it generates a self-signed certificate (ECDSA P-256, CN `shamash-pc`,
  valid 20 years) and stores it as `%LocalAppData%\Shamash\link-cert.pfx` (user-only ACL). Its SHA-256 fingerprint
  (lowercase hex over the DER certificate) is what clients pin; there is no hostname check and no CA. The fingerprint
  reaches the phone through the home server (docs/home-protocol.md, "Pairing"). A client that cannot verify the pin
  must not connect.
- A **link token** (32 random bytes, base64url) is generated once into `%LocalAppData%\Shamash\link.json`
  (`{ "token": "...", "certSha256": "..." }`) unless the setting `linkToken` (config.json key, or `SHAMASH_LINK_TOKEN`)
  provides one; the test VM sets it from `.env` so the test client knows it. The token is reported to the home server
  in the heartbeat `link` object and shown to nobody else. Every first message on a socket (`hello`, `tool`, `reset`)
  must carry `"token": "<link token>"`; otherwise the PC answers `{"type":"error","stage":"auth","message":"bad token"}`
  and closes without reading anything else. Plain `ws://` is not accepted; the port stays 8777 (`SHAMASH_LINK_PORT`).
- Test client: `tools/pclink/client.sh wss://127.0.0.1:8777/ --insecure --token <t> ...` (or `--pin <sha256>`; the
  token may also come from `SHAMASH_LINK_TOKEN` in the environment, which `client.sh` reads from `.env` without
  printing it). The scenario suite (`tools/winvm/scenarios/run.sh`) uses `wss://` with `--insecure` and the `.env` token.
Text frames are JSON objects with a `type` field. Binary frames carry audio. Unknown text
types are ignored by both sides. The PC is the only side that talks to ElevenLabs and Claude.

## Phone → PC

| type | fields | when |
|---|---|---|
| `hello` | `token` (the link token, required), `sampleRate` (16000), `device` (model string), `mode`: `"conversation"` or absent/`"probe"`, `seconds` (probe only), `battery` (optional, conversation hello, see below) | first message after connect |
| binary | 4-byte big-endian uint32 `seq`, 8-byte big-endian int64 phone send time (ms since epoch), then raw 16-bit mono little-endian PCM at `sampleRate` (3200 bytes = 100 ms) | while the phone is listening |
| `end` | – | the user stopped talking (tap again or max duration); no more audio follows |
| `cancel` | – | the user tapped while the PC was thinking or speaking; the PC stops the pipeline and sends nothing more, then closes |
| `notify_ack` | `id` (the notify's id) | listen socket only: the phone played (or dismissed) that notify; the PC forgets it |

Battery report: the conversation `hello` carries `"battery": {"level": 0-100, "charging": true|false}` when the phone knows it (`charging` is true while any power source is plugged, `level` is the battery percent). The phone sends no other periodic status message, so the PC learns the battery state once per turn (each turn opens a new socket and sends a new `hello`). The PC ignores a missing or malformed `battery`; it logs `phone: battery 71%, not charging` only when level or charging changed since the last report, shows it in the Status window and passes it on in the home heartbeat (`phone.batteryLevel`, `phone.charging`).

Test aid, text turns: a conversation `hello` may also carry `"text": "<transcript>"`. When it does AND
the PC setting `allowTextTurns` is true (config.json key, or `SHAMASH_ALLOW_TEXT_TURNS=1`; default false), the PC
skips speech-to-text and uses the text as the transcript. The phone then sends `end` as usual (no audio is needed;
audio frames before `end` are ignored) and the PC answers as in any turn: `transcript` (the given text), `reply`,
audio, `done`. With the setting off the `text` field is ignored. The phone app never sends it; `tools/pclink/client.py --text` does.
A text `hello` may also carry `"noTts": true` (honoured only with `allowTextTurns` on, ignored otherwise): after the model reply the PC skips TTS entirely and sends `transcript`, `reply`, `done` (no `audio_start`, audio frames or `audio_end`); the turn JSON has `ttsFirstByte`/`ttsTotal` null and `ttsBytes` 0, and one log line notes the skip. `client.py --text ... --no-tts` sets it; the scenario suite uses it to avoid paying for speech.

Test aid, direct tool call: a text message `{"type":"tool","name":"<tool name>","input":{...}}` (no `hello`
needed), accepted ONLY when `allowTextTurns` is true. The PC looks the tool up in the same list the conversation
uses, runs it with a 25 s timeout (no model, STT or TTS) and answers with one text message, then closes:
`{"type":"tool_result","name":"...","ms":N,"result":"<the tool's string>"}`. A tool that throws gives
`{"type":"tool_result","name":"...","ms":N,"error":"<message>"}`; an unknown name gives
`{"type":"tool_result","error":"unknown tool X"}`. With `allowTextTurns` off the tool is not run and the PC answers
`error` ("direct tool calls are disabled") and closes. One log line per call. `tools/pclink/client.py --tool <name> '<json>'`
sends it (exit 0 result, 2 error, 3 unknown tool).

Test aid, history reset: a text message `{"type":"reset"}` (no `hello` needed), accepted ONLY when `allowTextTurns` is
true. The PC clears the conversation history the pipeline keeps (and every pending notify), answers `{"type":"reset_ok"}` and closes. With
`allowTextTurns` off nothing is cleared and the PC answers `{"type":"reset_error","error":"..."}` and closes. One log
line per call. `tools/pclink/client.py --reset` (or `client.sh <url> --reset`) sends it (exit 0 `reset_ok`, 2 error).

Frames shorter than 12 bytes are ignored. Messages over 1 MB close the socket.

## PC → phone

Probe mode (no `mode` or `mode: "probe"`): unchanged from the probe server. Each binary frame is
answered with `{"type":"ack","seq":S,"tPhone":T,"tServerMs":<unix ms>}`; after `end` or close the PC
sends `{"type":"summary","frames":N,"bytes":N,"seconds":S,"gaps":N}`, writes a WAV, and closes.

Conversation mode, in order after `end`:

| type | fields | meaning |
|---|---|---|
| `transcript` | `text` (string, may be empty) | batch speech-to-text of everything received. Empty text means nothing usable was heard: the PC then sends `done` and skips the reply. |
| `working` | `stage`: `tool` / `llm`, `name` (the tool's name, `""` for `llm`), `ms` (ms since that stage began) | keep-alive, see below; zero or more, only between `transcript` and `reply` |
| `reply` | `text` | the assistant's answer as text, sent before any audio |
| `audio_start` | `sampleRate` (16000) | reply audio follows as binary frames of raw 16-bit mono little-endian PCM (no header; chunk size arbitrary) |
| binary | PCM bytes | play as they arrive |
| `audio_end` | – | no more audio |
| `done` | – | turn complete; the PC closes the socket after sending it |
| `error` | `stage`: `stt` / `llm` / `tts` / `internal`, `message` | the turn failed; the phone shows its error state. The PC closes after sending it. |

Keep-alive: while a turn is between `transcript` and `reply`, and a tool call or a model call has been running for 5 s or more, the PC sends `{"type":"working","stage":"tool","name":"find_duplicates","ms":15000}` every 5 s (a constant, not a setting). `stage` is `tool` while a tool runs (`name` is the tool) or `llm` while the model is thinking (`name` is `""`); `ms` is the time since that call began. A tool or model call shorter than 5 s sends nothing. The messages go through the same one-frame-at-a-time writer as the rest of the turn, so a text frame never splits a binary audio frame, and none is sent after `reply`, `done` or `error`, or after a cancel. The phone resets its reply timer on every message from the PC, so a long tool does not look like a dead connection; clients must ignore message types they do not know, and `working` is one a client may ignore entirely.

The PC never sends `ack` in conversation mode. A `cancel` from the phone may cross any of the above;
the PC stops at the next opportunity and closes without `done`.

## Notify: finished background jobs

A tool that is still running 15 s after it started (`SHAMASH_JOB_PROMOTE_SECONDS`, config key `jobPromoteSeconds`, default 15) is promoted to a **background job**, provided it is one of the long-capable tools (`find_duplicates`, `apply_plan`, `undo_plan`, `translate_document`, `wait_for_test`). The tool call then returns to the model `still running as job N; tell him you will report back`, the model says in Hebrew that it is still working, and the turn ends normally: `reply`, audio, `done`, nothing special on the wire (the turn record shows the call with result `promoted to job N`). The same tool with the same arguments asked again while that job runs starts nothing: the model gets `job N still running`.

When the job finishes the PC waits until no turn is running, appends to the shared history a user-role note (`[הודעת מערכת, לא מהמשתמש] המשימה ברקע מספר N (<tool>) הסתיימה אחרי S שניות. תוצאת הכלי: ...`) and the assistant's spoken summary (one more model call, tools off, same conversation, so "מה מצאת?" works), synthesises the summary like a reply, and queues a notify.

The phone gets notifies on a **listen socket**: it opens `wss://<pc>:8777/` and sends `{"type":"hello","token":"<link token>","mode":"listen","device":"<model>"}` as its first message (same authentication as any socket) and keeps the socket open while the app runs, reconnecting when it drops (5 s, then 15, 30, 60 s while the PC is unreachable). The PC sends nothing on it except notifies, and ignores everything except `notify_ack`. Pings every 30 s (both sides) detect a dead peer.

PC to phone, on the listen socket:

```json
{"type":"notify","id":7,"jobId":2,"text":"סיימתי: מצאתי 12 כפילויות, התוכנית פתוחה על המסך","sampleRate":16000,"audio":"<base64 of raw 16-bit mono little-endian PCM>"}
```

`id` is unique per PC process (1, 2, ...); `jobId` is the job number the model was told; `text` is the spoken summary (also shown on the green reply screen); `audio` and `sampleRate` are absent when synthesis failed or was skipped (a `noTts` text turn skips it too), and the phone then only shows the text. Phone to PC, once the notify has been played, or dismissed by a tap, or could not be played: `{"type":"notify_ack","id":7}`.

Delivery rules:

- The phone speaks a notify only when the screen is idle: never while recording (`LISTENING`), waiting (`WORKING`), speaking a reply or showing an error. It queues them (in order) and plays the next one as soon as the screen is idle again. A tap while a notify is spoken silences it, acks it, and leaves its text on the idle screen.
- The PC keeps a notify until it is acked. Every listener (every new listen socket) gets all pending notifies at connect and each new one as it is queued; a socket that fails mid-send keeps the notify pending for the next connection. A phone that sees an `id` it already acked acks it again and does not replay it (lost ack). Up to 20 pending notifies are kept, the oldest dropped; they live in memory only (a PC restart loses them, as it loses the jobs).
- A job that finishes while no phone is connected, or while the phone is busy, therefore costs nothing: the notify waits.

## Timing expectations

- The phone waits up to 90 s after `end` for `transcript` (batch STT of up to 120 s of audio).
- `reply` should follow `transcript` within the LLM latency; the phone shows an amber "thinking" state meanwhile. While a tool or the model takes longer than 5 s the PC sends `working` every 5 s, so the phone's reply timeout counts from the last message of any kind, not from `transcript`.
- The first audio frame should follow `reply` within about a second (TTS first-byte latency measured at 480 ms from the phone).

## Conversation memory

The PC keeps one running conversation in memory for the life of the process (owner decision: one
very long conversation rather than sessions). Each turn appends the user transcript and the
assistant reply.

## Not in v2

Partial transcripts, barge-in while speaking, device-owner APK push. The link is LAN-only. v1 (plain `ws://`, no
token) is gone: a phone that has not been paired shows "not paired" and sends nothing.
