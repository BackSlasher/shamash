# Shamash

Voice-assistant button for one person. See `brief.md` for the full brief. This repository holds the phone half (Android kiosk app). The PC half comes later.

## Verified facts (checked against official docs on 2026-11-24)

These were read from the live documentation, not from memory. Re-verify before relying on them in a year.

### ElevenLabs speech-to-text

Source: `elevenlabs.io/docs/api-reference/speech-to-text/convert`, `.../v-1-speech-to-text-realtime`, `.../docs/overview/models`, `.../docs/capabilities/speech-to-text`.

- **Auth:** header `xi-api-key: <key>` on both REST and the WebSocket handshake. Alternative for untrusted clients: a single-use `token` query parameter. We use the header for the POC because the key is compiled in anyway.
- **Hebrew:** the docs' language list writes `heb` (ISO 639-3). The parameter accepts 639-1 or 639-3. We send `heb`. Scribe v2 lists Hebrew in the "Good (10-20% WER)" tier.
- **Models:** `scribe_v3` is now the batch model ("successor to scribe_v2"); `scribe_v3_live` is the realtime model ("successor to scribe_v2_realtime"). The brief names v2; both v2 ids still work. The app defaults to v3 and keeps the ids in one config object. Realtime default if omitted is `scribe_v2_realtime`, so always pass `model_id`.

**Batch:** `POST https://api.elevenlabs.io/v1/speech-to-text`, `multipart/form-data`.

| field | value |
|---|---|
| `model_id` | `scribe_v3` (required) |
| `file` | the audio; WAV is accepted; minimum 100 ms, max 5 GB |
| `language_code` | `heb` |
| `file_format` | `pcm_s16le_16` for raw 16-bit 16 kHz mono LE (lower latency), or `other` (default) for a WAV container |
| `timestamps_granularity` | `word` / `character` / `none` |
| `tag_audio_events`, `diarize` | booleans, default off |

Response: `{ "language_code", "language_probability", "text", "words": [ { "text", "type": "word|spacing|audio_event", "start", "end", "logprob", "speaker_id" } ] }`. Errors come back as `422` with `detail`.

**Realtime:** `wss://api.elevenlabs.io/v1/speech-to-text/realtime` with query parameters:

| param | value |
|---|---|
| `model_id` | `scribe_v3_live` |
| `language_code` | `heb` |
| `audio_format` | `pcm_16000` (16-bit LE mono, the recommended rate; default) |
| `commit_strategy` | `manual` (default) / `vad` / `turn_prediction` |
| `include_timestamps` | `true` to also get `committed_transcript_with_timestamps` |
| `keepalive_interval_ms` | 500-10000, off by default |

Client sends only one message type:

```json
{"message_type":"input_audio_chunk","audio_base_64":"<base64 PCM>","commit":false,"sample_rate":16000}
```

Send 0.1-1 s per chunk. To finish: send `{"message_type":"input_audio_chunk","audio_base_64":"","commit":true,"sample_rate":16000}` and wait for `committed_transcript`. With manual commits the server auto-commits after about 36 s of audio, so commit every 20-30 s on long utterances. The server closes the socket after 15 s without any client message.

Server messages, all keyed by `message_type`:

- `session_started` `{ "session_id", "config": {...} }`
- `partial_transcript` `{ "text" }`
- `committed_transcript` `{ "text" }`
- `committed_transcript_with_timestamps` `{ "text", "language_code", "words": [...] }` (only with `include_timestamps`)
- `warning` `{ "warning" }`
- Errors: `{ "message_type": "<type>", "error": "<text>" }` where type is one of `error`, `auth_error`, `quota_exceeded`, `commit_throttled`, `unaccepted_terms`, `rate_limited`, `queue_overflow`, `resource_exhausted`, `session_time_limit_exceeded`, `input_error`, `invalid_request`, `chunk_size_exceeded`, `insufficient_audio_activity`, `transcriber_error`. An error is sent before the socket closes.

Observed live (2026-11-25):

- **Partials are cumulative.** Each `partial_transcript` carries the full text of the current segment so far: replace, never append. The app concatenates committed segments (space-separated) in front of the running partial.
- **The client must close the socket.** The server does not close after `committed_transcript`; the app closes with code 1000. Scribe returns `session_started` about 0.3 s after connect and the first partial about 0.5 s after audio starts.

Realtime concurrency on the Free plan is 6 sessions; irrelevant for one phone.

### ElevenLabs text-to-speech

Checked 2026-11-25 against `elevenlabs.io/docs/api-reference/text-to-speech/convert-as-stream` and `elevenlabs.io/docs/models`, then against the live API with the project key.

- **Endpoint:** `POST https://api.elevenlabs.io/v1/text-to-speech/{voice_id}/stream`, header `xi-api-key`, JSON body `{"text", "model_id", "language_code"}`. Response is streamed audio.
- **`output_format`** (query, default `mp3_44100_128`): `pcm_8000/16000/22050/24000/32000/44100/48000`, `mp3_*`, `opus_48000_*`, `ulaw_8000`, `alaw_8000`. We use `pcm_16000` (raw 16-bit mono LE, no decoder needed).
- **`language_code`:** ISO 639-1, so `he` (not `heb`, unlike speech-to-text). Ignored by models that do not support it; the API actually answers 400 `unsupported_language`.
- **Hebrew models (differs from what the brief expected):** the models page lists Hebrew only for `eleven_v3`, `eleven_v4` and `eleven_v4_turbo`. `eleven_flash_v2_5` and `eleven_multilingual_v2` do NOT support Hebrew; the live API rejects them with `Model '...' does not support language_code 'he'`.
- **Measured** (curl, `pcm_16000`, 30-character Hebrew sentence, time to first byte): `eleven_v3` 1.6 s, `eleven_v4` 0.9 s, `eleven_v4_turbo` 0.3 s. The docs give `eleven_v4_turbo` ~100 ms median model latency. Default: `eleven_v4_turbo`.
- **Voice:** the project key has no `voices_read` (or `models_read`) permission, so `GET /v1/voices` and `/v1/models` answer 401 and no voice could be checked for Hebrew labels. Default is the premade George voice from the docs sample, `JBFqnCBsd6RMkjVDRZzb`, which was verified to speak Hebrew with `eleven_v3` and `eleven_v4_turbo`. To browse voices, enable `voices_read` on the key (or pick in the web UI) and set `ttsVoiceId`.

### Android device owner and kiosk

Sources: `developer.android.com/work/dpc/dedicated-devices/{lock-task-mode,cookbook}`, `.../reference/android/app/admin/DevicePolicyManager`, `.../reference/android/R.attr#lockTaskMode`, `.../guide/topics/manifest/application-element`.

- **Set device owner:** factory reset, skip adding any Google account, enable developer options and USB debugging, install the APK, then
  `adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver`.
  Precondition in the docs: no accounts on the device.
- **Remove device owner (development):** `android:testOnly="true"` marks an APK as installable only via adb (`adb install -t`). `adb shell dpm remove-active-admin <component>` removes an active admin, including device owner, only for a `testOnly` app. The dpm help text on the device is the authority for this; the developer site does not document the command. Debug builds set `testOnly`; release builds do not, so a release build can only be removed by factory reset (or by the app itself calling `clearDeviceOwnerApp`, which the docs mark test-only).
- **Lock task:** device owner calls `setLockTaskPackages(admin, arrayOf(pkg))` and `setLockTaskFeatures(admin, LOCK_TASK_FEATURE_GLOBAL_ACTIONS)`; the activity declares `android:lockTaskMode="if_whitelisted"` and calls `startLockTask()`. In lock task mode the status bar is blank, Home and Overview are hidden, other apps cannot start activities, and the keyguard is disabled. `LOCK_TASK_FEATURE_GLOBAL_ACTIONS` (the power menu) is the only feature enabled, and it is also the default when `setLockTaskFeatures` is not called. From API 34 packages and features are one bundled policy.
- **Home app:** `addPersistentPreferredActivity(admin, IntentFilter(MAIN + HOME + DEFAULT), component)`; the activity needs `MAIN`/`HOME`/`DEFAULT` in its intent filter, `launchMode="singleInstance"` recommended.
- **Screen never off:** `setGlobalSetting(admin, STAY_ON_WHILE_PLUGGED_IN, (BATTERY_PLUGGED_AC or USB or WIRELESS).toString())` is still permitted for device owners, but only if `setMaximumTimeToLock` is not used. Plus `FLAG_KEEP_SCREEN_ON` on the window. `setMaximumTimeToLock(admin, 0)` means "no restriction", not "never lock", so we do not use it.
- **ADB stays on:** `setGlobalSetting(admin, ADB_ENABLED, "1")` is still permitted for device owners. Do not add `DISALLOW_DEBUGGING_FEATURES`.
- **Microphone pre-grant:** `setPermissionGrantState(admin, pkg, RECORD_AUDIO, PERMISSION_GRANT_STATE_GRANTED)`. On Android 12+ sensor permissions (RECORD_AUDIO, CAMERA, location...) are restricted, but "a device owner, by default, may continue granting these permissions" unless provisioning opted out with `EXTRA_PROVISIONING_SENSORS_PERMISSION_GRANT_OPT_OUT`. adb provisioning does not opt out. With `targetSdk >= 35` a disallowed grant throws `SecurityException` instead of failing silently, so wrap it and check `canAdminGrantSensorsPermissions()` first.
- **Quick Settings never show in lock task mode.** `LOCK_TASK_FEATURE_NOTIFICATIONS` only enables the notification shade (and requires `LOCK_TASK_FEATURE_HOME`); the docs say the Quick Settings panel remains disabled. So joining a new Wi-Fi from the phone needs lock task off, which is why `ShamashConfig.lockTask` defaults to false. With `android:lockTaskMode="if_whitelisted"` in the manifest, a task is locked automatically whenever the package is in the allowlist, so lock task off also means an empty `setLockTaskPackages`.
- **Useful user restrictions** for a kiosk: `DISALLOW_FACTORY_RESET`, `DISALLOW_ADD_USER`, `DISALLOW_SYSTEM_ERROR_DIALOGS` (API 28+). Do not add `DISALLOW_ADJUST_VOLUME`; the hearing aids need it. `DISALLOW_SAFE_BOOT` is deliberately not set (see Escape hatches).
- **Battery optimisation:** not a device-owner API. The app is always in the foreground, so it is moot; if needed, `adb shell dumpsys deviceidle whitelist +net.backslasher.shamash`.
- **Android versions:** Android 16 is API 36. Pixel 7 gets five years of OS updates from October 2022, so it is current through 2027. `minSdk 33` per the brief, `compileSdk`/`targetSdk 37`.

### Owner decisions since the brief (2026-11-24)

- Offline or any API failure is a complete fail: grey Error, nothing recorded, no partial results. This replaces done-criterion 5 ("the audio is still saved").
- The screen must never turn off; enforced by device-owner policy.
- The POC is an audio test, not a UX test; the owner is present when it is used.
- Maximum listening duration is configurable (default 120 s), not hard-coded.
- Releases go out as a signed APK on GitHub Releases for Obtainium.

### Owner decisions (2026-11-25)

- Trigger mode: tap to toggle.
- Transcript text size: keep the 24-64 sp auto-size.
- Maximum listening duration: 120 s.
- Power button: the app re-wakes the screen (`ScreenKeeper`, wake lock on `ACTION_SCREEN_OFF`), so the phone never sits dark.
- Not charging: if the phone is unplugged for more than 3 minutes (`ChargingWatchdog.GRACE_MINUTES`) a large yellow banner "הטלפון לא בטעינה, בדוק את הכבל" with the battery percent shows over every screen until power returns, and the bundled clip `res/raw/not_charging.mp3` (made by `tools/phone-clips/gen.sh`) plays once per outage at the current media volume. The hello message also reports battery level and charging to the PC (`docs/link-protocol.md`). Not yet tried on a phone.
- Charging poorly: the phone reads `BATTERY_PROPERTY_CURRENT_NOW` every second (5 s averages). Plugged in with net current out of the battery for 60 s (`ChargeQualityDetector`; not at 99% or FULL) shows the same banner with "הטלפון על המטען אבל לא נטען כמו שצריך, הזז אותו כך שיונח ישר על המטען" (banner only, no speech for now). It clears after 60 s of zero/inward current (minimum 2 min in the state) or on unplug/full. The state is never entered until the device's discharge sign is known: learned while unplugged, or while plugged from a consistent current sign over 6 windows with the level rising by a point (first value wins; stored as `dischargeSign`); the dead-band is 50 mA (50 000 once a reading of 20 000 or more shows the device uses µA). Samples carry `charge`, `currentAvg`, `dischargeSign`.
- Nothing heard: in link mode, when a turn comes back with an empty transcript (a double tap, a hold, silence) the screen shows the grey error "לא שמעתי, נסה שוב" for 3 s and the bundled clip `res/raw/nothing_heard.mp3` (`tools/phone-clips/gen.sh nothing_heard.mp3`) says it, then the phone returns to idle.
- Regular app, not lock task (midday): the owner will carry the phone to another house and join its Wi-Fi from the Quick Settings drawer, which Android never shows inside lock task. `ShamashConfig.lockTask = false` keeps the status bar enabled and the lock-task allowlist empty; device owner stays for boot-into-app, stay-awake, no keyguard and the microphone grant. To join a Wi-Fi: swipe down from the top (twice if the bar is hidden), tap the Internet tile, pick the network. Full kiosk is one flag away.

## Build

Prerequisite: `podman` only. The JDK, Android SDK and Gradle live in the build image.

```
./build.sh                  # runs testDebugUnitTest + assembleDebug
./build.sh assembleRelease  # any arguments are passed to Gradle
./build.sh assembleDebug -PfakeTranscriber=true  # debug APK that never calls ElevenLabs, for testing the mic/WAV path offline
```

The first run builds the image `localhost/shamash-android-build:<hash>` (a few minutes); Gradle caches live in the podman volume `shamash-gradle-cache`.

Outputs:

- debug: `android/app/build/outputs/apk/debug/app-debug.apk` (`testOnly`, debug-signed)
- release: `android/app/build/outputs/apk/release/app-release.apk` when signed, `app-release-unsigned.apk` without a keystore (R8 minification is on; rules in `android/app/proguard-rules.pro`)

### API key

The build fails unless the ElevenLabs key is provided, either as

- `ELEVENLABS_KEY=...` in `<repo>/.env` (`build.sh` sources it and passes it into the container), or
- `elevenlabs.key=...` in `android/local.properties`.

Both are git-ignored. The key is compiled into `BuildConfig.ELEVENLABS_KEY`; never print or commit it.

### Live API test and tools

Unit tests never touch the network. One opt-in live test streams `tools/fixtures/hebrew_v3.wav` through the realtime and batch APIs (needs the key in `.env`):

```
./build.sh testDebugUnitTest -PliveApi=true --tests '*ElevenLabsLiveTest*'
```

`tools/rt_smoke.py` is a Python realtime smoke test (needs the `websockets` package): `set -a; . .env; set +a; python3 tools/rt_smoke.py tools/fixtures/hebrew_v3.wav`. See `tools/fixtures/README.md`.

Build with `-PfakeTranscriber=true` for UI or microphone work without network. Logs use tag `Shamash`.

## Spoken reply (TTS spike)

Reserved green "Speaking" state. `SessionController.speak(text)` works only from idle, shows the text, streams ElevenLabs PCM into an `AudioTrack` (media usage, speech content type, bottom speaker) and returns to idle keeping the text. A tap while speaking cuts the sound and returns to idle. Defaults in `ShamashConfig`: `ttsModelId = eleven_v4_turbo`, `ttsVoiceId = JBFqnCBsd6RMkjVDRZzb` (George, premade), `ttsLanguageCode = he`. Fake builds (`-PfakeTranscriber=true`) use a silent `FakeSpeaker`.

Debug builds only, with the app open:

```
adb shell "am broadcast -a net.backslasher.shamash.SPEAK -p net.backslasher.shamash --es text 'שלום, זאת בדיקה'"
```

This still works in the link-mode debug build (checked 2026-11-26 23:22 over Wi-Fi adb: first audio after 503 ms); it uses the phone's own ElevenLabs TTS, not the PC, so it tests the speaker path and the voice, not the link. Keep the whole command in one quoted string, with the text in single quotes inside it. `adb shell` joins separate arguments with plain spaces, so `--es text "two words"` reaches `am` as two arguments and the broadcast is dropped silently (`Broadcast completed: result=0` either way, and nothing in the log). Success looks like `tts: SPEAK received` followed by `tts: first audio after N ms` in `adb logcat -s Shamash`.

Debug builds also have a text turn over the PC link, with no microphone and no speech-to-text: `adb shell "am broadcast -a net.backslasher.shamash.TURN -p net.backslasher.shamash --es text 'תחכה בבקשה 70 שניות'"` (same quoting rule as above). The phone sends the PC a conversation `hello` carrying the text, then `end`, and runs the normal reply path (working screen, reply, audio, idle and hard-cap timers). It needs a paired phone, the app open and idle, and `allowTextTurns` on the PC. Log: `turn: TURN received`.

Latency: `adb logcat -s Shamash | grep tts:` prints `tts: first audio after N ms, total M ms, bytes B`. "First audio" is request start to first PCM bytes (add a few ms for the track to start). Desk measurement with the live test: 386 ms first audio, 660 ms total, for a 3 s sentence. Live test: `./build.sh testDebugUnitTest -PliveApi=true --tests '*Live*'`.

On the phone (2026-11-25 13:05, Wi-Fi): a 57-character sentence gave first audio after 480 ms and 4.8 s of speech drained in 5.3 s, green while speaking, back to Idle with the text afterwards. A tap 2 s into a 9.6 s sentence cut the sound and returned to Idle. The first build sat on the green screen for 60 s after every sentence: `AudioTrackSink.finish()` waited for `playbackHeadPosition` to reach the written frame count after calling `stop()`, and on this phone the head position stops advancing at `stop()`. It now drains first and stops after. Owner listened 2026-11-25 13:50: playback works from the bottom speaker once the media volume was raised from the phone's own volume UI (`cmd media_session volume --stream 3 --set N` did not change the audible level). Open: whether George is the right voice; the shared voice library has native Israeli Hebrew voices (Nimrod `ZiofZHcEBTn5sRySe5h8`, Itamar `l7Q9rbdCC6j3J5dNlOOg`, Danit `s0T0DT6EAPeX57MQpn3I`), but adding one to the account needs the `voices_write` key permission or the website. The project key lacks `voices_read`, so voices cannot be listed with it.

## Install for development (ordinary app)

The debug APK is `testOnly`, so it needs `-t`:

```
adb install -t -r android/app/build/outputs/apk/debug/app-debug.apk
```

Without device owner the app is an ordinary app: it hides the system bars (immersive) but never calls `startLockTask()`, so there is no screen-pinning dialog. The first run asks for the microphone.

## Provision a fresh phone as kiosk

1. Factory reset the phone.
2. In the setup wizard connect to Wi-Fi (the app needs it) but do **not** add a Google account; skip everything else.
3. Settings > About phone: tap Build number 7 times. Then Developer options > enable USB debugging.
4. Connect USB, run `adb devices`, accept the RSA (Rivest-Shamir-Adleman) key prompt on the phone **and tick "Always allow from this computer"**; the device must show as `device`, not `unauthorized`. Then `adb reboot` once and confirm it still shows as `device`. A one-time approval is forgotten on reboot, and once the phone is in lock task mode the approval dialog may not be reachable, which locks you out of adb (this happened on 2026-11-25).
5. `adb install -t -r android/app/build/outputs/apk/debug/app-debug.apk`
   Then make the power button useful and the assistant gone (Pixel default: press-and-hold power opens the Google assistant, which is worse than useless here; done on the test phone 2026-11-27):
   ```
   adb shell settings put global power_button_long_press 1      # 1 = power menu (Power off / Restart / Emergency)
   adb shell pm disable-user --user 0 com.google.android.googlequicksearchbox   # the Google app = the assistant
   ```
   Verify with `adb shell input keyevent --longpress KEYCODE_POWER`: the power menu must appear (dismiss with `input keyevent KEYCODE_BACK`). The device-owner app cannot set these itself (`setGlobalSetting` allows only a short list of keys), so they are a provisioning step. `pm enable com.google.android.googlequicksearchbox` undoes the second line.
6. `adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver`
   Expected output:
   ```
   Success: Device owner set to package ComponentInfo{net.backslasher.shamash/net.backslasher.shamash.kiosk.ShamashAdminReceiver}
   Active admin set to component {net.backslasher.shamash/net.backslasher.shamash.kiosk.ShamashAdminReceiver}
   ```
   If it fails with `Not allowed to set the device owner because there are already some accounts on the device`, remove the account (Settings > Passwords & accounts) or factory reset again and skip account setup.
7. The policies are applied in the app's `onCreate`, so the app process must start fresh after step 6. `am force-stop` and `am crash` do not stop a device-owner process; either reinstall (`adb install -t -r ...`, which kills it) or `adb reboot`, then `adb shell am start -n net.backslasher.shamash/.MainActivity`. Expected in `adb logcat -s Shamash`: `setKeyguardDisabled returned true`, `setStatusBarDisabled returned true`, `RECORD_AUDIO grant applied`, `lock task mode entering`. `adb shell dumpsys activity activities | grep mLockTaskModeState` must say `LOCKED` (`PINNED` means screen pinning, i.e. the allowlist was not applied yet).
8. `adb reboot` and confirm the phone comes up directly in the app.

`adb shell dpm` prints its own help; it documents that `remove-active-admin` only works for `testOnly` apps. `adb shell dpm` is the authority if this README drifts.

### Escape hatches

Lock task blocks the "Allow USB debugging?" dialog and the app has no other way out, so there are three ways back in, in order of preference. Long-pressing the power button shows the power menu (Power off / Restart) even while pinned; the three-finger 5 s hold (maintenance menu, "Leave kiosk") remains the way to unpin.

When the app is device owner, the preferred way out for good is the maintenance menu's **Release device owner** (red button, shown only while owner, behind a confirmation page): it re-enables the keyguard and status bar, empties the lock-task allowlist, clears the three user restrictions and the persistent HOME preference, calls `clearDeviceOwnerApp`, logs `kiosk: device owner released` and relaunches the app as an ordinary one. `ADB_ENABLED` is left on. It works on release builds, where `dpm remove-active-admin` refuses. After it, `adb uninstall` works; to become owner again run `dpm set-device-owner` over adb while no account is on the phone.

1. **Maintenance menu (three-finger hold).** Hold three or more fingers on the screen for 5 seconds. The phone buzzes and the full-screen maintenance menu opens (see "Maintenance menu" below); an ordinary tap never opens it. "Leave kiosk" in that menu (only shown while lock task is active, asks to confirm) stops lock task and shows "maintenance mode - kiosk unlocked" at the bottom. Then unplug and replug USB so the "Allow USB debugging" dialog appears, and tick "Always allow from this computer". The app stays unlocked until the process restarts (reinstall or reboot re-locks).
2. **Safe mode.** Reboot: hold Power + Volume Down for about 10-20 s until Fastboot Mode shows, choose "Start" (or power off and on). While the boot animation runs, hold Volume Down until "Safe mode" shows in the corner. Third-party apps, including Shamash, are disabled there, so Settings and adb work. Reboot normally afterwards.
3. **Factory reset from recovery (last resort).** Hold Power + Volume Down until Fastboot Mode shows, use the volume keys to select "Recovery Mode", press Power. At "No command" hold Power and press Volume Up once. Pick "Wipe data/factory reset", confirm, then "Reboot system now".

### Keeping adb for later visits

Three one-time commands, run over adb on the visit while it is connected:

```
adb shell settings put global adb_allowed_connection_time 0
adb shell pm grant net.backslasher.shamash android.permission.WRITE_SECURE_SETTINGS
adb shell cmd notification allow_listener net.backslasher.shamash/net.backslasher.shamash.update.UpdateNoticeCleaner
```

- `adb_allowed_connection_time 0` turns off Android's 7-day authorisation timeout (the "Disable adb authorization timeout" developer option), so a laptop that has been authorised stays authorised until the phone is reset.
- `WRITE_SECURE_SETTINGS` lets the app switch wireless debugging back on at every start (`adb: wireless debugging turned on` in the log). The device-owner API cannot do that, and Android turns it off at every reboot. The app also re-asserts the setting whenever Wi-Fi connects, so it survives the boot order (the app starts before Wi-Fi is up, and Android reverts the setting while there is no Wi-Fi). The grant survives reboots and updates; it is not needed for the device-owner policies and the app starts fine without it.
- `allow_listener` gives the app notification access so that its `UpdateNoticeCleaner` dismisses the system's "Shamash updated by your device owner" notification right after each self-update (`notice: dismissed ...` in the log). The app cannot give itself this access (writing `enabled_notification_listeners` is ignored on Android 14+, tested on the emulator). The grant survives reboots and self-updates (tested). Without it everything works and the notification just stays until swiped away; the log says `notice: no notification access` at every start.

A later visit, on the house Wi-Fi: Maintenance, **Wireless debugging**, **Open pairing page** (Android's Developer options: scroll to Wireless debugging and tap it). That page shows the IP address and port, and, under "Pair device with pairing code", a one-time code. Then on the laptop:

```
adb pair <ip:port of the pairing dialog> <code>   # once per laptop
adb mdns services                                  # finds the phone's connect port
adb connect <ip:port>
```

The connect port changes on every boot (and when wireless debugging is toggled), so look it up again each visit. The first time on a new Wi-Fi network Android asks on the phone "Allow wireless debugging on this network?" (tick "Always allow"); until someone taps Allow the setting is switched straight back off. The maintenance menu's Wireless debugging page and the Status page show on / off / not permitted.

### Visit checklist: making the release build device owner (2026-12-05)

Prepared for the first visit after install day. Everything here runs from the laptop over adb; the phone needs nothing prepared, and no Google account may be on it. The releases involved: v0.1.32 (self-update, "Release device owner", wireless-debugging screen) and v0.1.33, an identical build that exists only so "Update now" has something to install while the owner watches.

Before leaving the house:

```
gh release download v0.1.32 -p 'shamash-0.1.32.apk' -D ~/Downloads
```

At the phone, in this order. Stop at the first step whose output differs from the expected one.

1. **Wi-Fi adb** (the Pixel's USB port holds a cable badly; USB is the fallback). Laptop on the house Wi-Fi. On the phone: three-finger hold → Android settings → System → Developer options → Wireless debugging: switch it on (if asked "Allow wireless debugging on this network?", tick "Always allow", Allow), note the IP:port at the top, tap "Pair device with pairing code". Laptop:
   ```
   adb pair <ip:port under the code> <code>
   adb connect <ip:port at the top of the page>
   adb devices
   ```
   The phone must be listed as `device`. The pairing is per laptop and survives reboots; only the connect port changes. Fallback: USB cable, `adb devices`, accept the dialog on the phone with "Always allow from this computer".
2. **State before.** `adb shell dumpsys package net.backslasher.shamash | grep -E 'versionName|installerPackageName|updateOwner'` (note the version and whether an `updateOwner` line exists); `adb shell dumpsys account | grep -c 'Account {'` must print `0`.
3. **Install the new release over adb**, not through Obtainium, so no other installer holds update ownership: `adb install -r ~/Downloads/shamash-0.1.32.apk`. Expected `Success`. The app restarts by itself (it is the HOME app); if the screen is not the big button after 10 s, `adb shell am start -n net.backslasher.shamash/.MainActivity`.
4. **Three one-time settings** (README "Keeping adb for later visits"):
   ```
   adb shell settings put global adb_allowed_connection_time 0
   adb shell pm grant net.backslasher.shamash android.permission.WRITE_SECURE_SETTINGS
   adb shell cmd notification allow_listener net.backslasher.shamash/net.backslasher.shamash.update.UpdateNoticeCleaner
   ```
5. **Device owner.** `adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver`. Expected the two `Success` / `Active admin set` lines. Then `adb reboot`; the Wi-Fi adb connection drops, and the app must come up as the only screen. Wait a minute, then reconnect: `adb mdns services` lists the phone with a new port (or read it from Developer options), `adb connect <ip:port>`; the new build has turned wireless debugging back on by itself. Check: `adb shell dumpsys device_policy | grep -A2 -i 'Device Owner'` names the package; `adb logcat -d -s Shamash | grep -E 'kiosk:|adb:|update:' | tail -20` shows the policy steps, `RECORD_AUDIO grant applied`, and `adb: wireless debugging ...`.
6. **Wireless debugging from the menu.** Three-finger hold → Wireless debugging: the page must read "Wireless debugging: on" (the app re-asserted it after the reboot). Check "Open pairing page" lands on Developer options. Nothing to pair: step 1 did that. On later visits: `adb mdns services` finds the phone and its port; `adb connect <ip:port>`.
7. **Prove the silent update.** Three-finger hold → "Update now" (the label changed from "Check for updates" because the app is owner). Expected notice "Installing 0.1.33 ..." then the app disappears for a few seconds and comes back; Status shows version 0.1.33 and `Update: installed 0.1.33 at ...`. If instead `failed needs user action`, an update owner blocks it: check step 2's `updateOwner` line; the way out is `adb uninstall net.backslasher.shamash` (the pairing is lost), reinstall from step 3, pair the phone again from the PC's "Pair phone..." dialog.
8. **Obtainium.** Open it from the app drawer is no longer possible (HOME is the app), so: `adb shell am start -n dev.imranr.obtainium/.MainActivity`, Settings → turn off background update checks; or simply `adb uninstall dev.imranr.obtainium`. Either way it must not fight the self-update.
9. **One real turn** with the button, and look at `adb logcat -d -s Shamash | tail -5` for errors.
10. **Heartbeat.** On the home server UI the phone's heartbeat version reads 0.1.33 within five minutes.

Way back, any time: three-finger hold → "Release device owner" (confirmation page), then the phone is an ordinary one again and `adb uninstall` works. Factory reset from recovery remains the last resort.

## Pull recordings

```
adb pull /sdcard/Android/data/net.backslasher.shamash/files/recordings ./recordings
```

Each session writes `<yyyyMMdd-HHmmss>.wav` (16 kHz mono 16-bit PCM) and a `.json` sidecar. Nothing is deleted automatically. On first launch the app also writes `device-info.json` (model, Android release, SDK_INT, app version, device-owner and lock-task flags, and whether the on-device recogniser offers `he-IL`; informational only).

Sidecar fields (`storage/SessionRecord.kt`):

| field | meaning |
|---|---|
| `timestamp` | session start, ISO-8601 with UTC offset |
| `durationMs` | length of the captured audio in milliseconds |
| `partials[]` | live partials as `{tMs, text}`; `tMs` is time since start, `text` is the cumulative text at that moment |
| `realtimeFinal` | final text from the realtime stream (committed segments), or null |
| `batchText` | final text from the batch API, or null |
| `batchRaw` | raw JSON of the batch response, kept for analysis |
| `latency.firstPartialMs` | start to first partial, or null |
| `latency.stopToFinalMs` | stop tap to final text, or null |
| `appVersion` | `versionName` of the build |
| `config.languageCode` / `realtimeModelId` / `batchModelId` / `sampleRate` | the settings used for the session |
| `error` | human-readable error, or null |
| `errorType` | machine-readable error (`network`, `timeout`, `auth_error`, `http_422`, ...), or null |

## Remove device owner / leave kiosk (debug builds only)

```
adb shell dpm remove-active-admin net.backslasher.shamash/.kiosk.ShamashAdminReceiver
adb shell am force-stop net.backslasher.shamash
adb uninstall net.backslasher.shamash      # optional
```

If the lock task is still active after this, press Home or run `force-stop` again. The persistent HOME preference is cleared together with the owner; the phone then asks for a launcher again. Policies applied while owner (status bar, keyguard, restrictions, stay-awake) are lifted when the owner is removed.

A release build is not `testOnly`, so `remove-active-admin` refuses it. Its way out is the maintenance menu's "Release device owner" (see Escape hatches); without that, only a factory reset. The app sets `DISALLOW_FACTORY_RESET`, which blocks the Settings route; the recovery-menu route (Power + Volume Down into the bootloader, Recovery, "Wipe data/factory reset") still works with that restriction set, verified during the 2026-11-25 lockout. Use the debug build while iterating.

## Release and updates (Obtainium)

Releases are signed APKs on GitHub Releases at <https://github.com/BackSlasher/shamash/releases>, installed and updated by Obtainium. The repository is public, so Obtainium needs no token.

The signing keystore lives outside the repo at `~/.config/shamash/release.jks` (generated 2026-11-25, RSA 4096, alias `shamash`, DN `CN=Shamash, O=Shamash`, certificate SHA-256 `10dc7b56…b16091`). Its four variables (`SHAMASH_KEYSTORE_FILE`, `SHAMASH_KEYSTORE_PASSWORD`, `SHAMASH_KEY_ALIAS`, `SHAMASH_KEY_PASSWORD`) sit in the git-ignored `.env`, which both `build.sh` and `tools/release.sh` read. Back up the `.jks` and those lines: a device-owner app cannot be replaced by a differently signed build without a factory reset.

```
SHAMASH_VERSION_NAME=0.2.0 SHAMASH_VERSION_CODE=2 tools/release.sh             # builds, prints the `gh release create` command
SHAMASH_VERSION_NAME=0.2.0 SHAMASH_VERSION_CODE=2 tools/release.sh --publish   # also runs it
```

The script refuses to run when `jj diff` shows uncommitted changes. `SHAMASH_VERSION_CODE` must increase with every release. Push `main` first: the tag is created on the default branch's head on GitHub.

### Self-update under device owner

When the app is device owner it updates itself through `PackageInstaller`, no tap needed (`update/` package).

- It reads GitHub Releases (`/repos/BackSlasher/shamash/releases/latest`, the `shamash-<version>.apk` asset) at start (after a minute) and every 6 hours, and downloads a newer version once into `cacheDir/updates/` (older files are deleted).
- **Gate.** It installs only when: the app is device owner; the APK's versionCode is above the running one; the APK's signing certificate equals the running app's own (a debug build only ever installs debug builds, the release key is never swapped); the local time is 03:00-05:00; the session is idle (nothing recording, working or speaking; the error screen counts as idle). A downloaded candidate is re-checked every 15 minutes so the night window is hit. The menu's **Update now** skips only the window. Hard rule: a version first seen 48 hours ago or more (recorded on first download and kept across restarts) installs at the next idle moment whatever the window; the permanent refusals still apply.
- After the install the system kills the process; a `MY_PACKAGE_REPLACED` receiver starts the app again (device owner only) and the new version reports `installed <v> at <time>`. Without that receiver the launcher stays in front (seen on the emulator).
- **Logs and state.** Every step logs one line `update: ...` with tag `Shamash` (`adb logcat -s Shamash | grep update:`). The state (`idle` / `downloaded <v>` / `installed <v> at <time>` / `failed <why>`) is the Status page's "Update" row and the `update` field of the phone heartbeat (`docs/home-protocol.md`). GitHub unreachable or rate limited is `failed <why>`; the next period retries. Without device owner the install is refused (`update: failed not device owner`, or `needs user action (not device owner)` from the installer); nothing ever shows on the grandfather's screen.
- **Debug feed.** `./build.sh assembleDebug -PupdateFeedUrl=http://10.0.2.2:18000/latest.json -PtestOnly=false` (env `SHAMASH_UPDATE_FEED_URL`) reads the feed from the host instead of GitHub; the JSON needs `tag_name` (`v9.0.2`) and an asset `shamash-9.0.2.apk` with `browser_download_url`. Release builds ignore the property and refuse any non-`https://` feed or APK URL.
- **UPDATE broadcast (debug builds).** `adb shell am broadcast -a net.backslasher.shamash.UPDATE -p net.backslasher.shamash` runs "Update now" and logs `update: UPDATE result: ...`.

Published so far:

| Tag | versionCode | APK | Notes |
|---|---|---|---|
| v0.1.0 (2026-11-25) | 1 | `shamash-0.1.0.apk`, 1.7 MB, R8-minified | First signed release. Built and signature-verified, not yet run on the phone. Also carries the PC scaffold (`Shamash.Pc-win-Setup.exe` and Velopack assets, see `pc/README.md`). |
| v0.1.1, v0.1.2, v0.1.3 (2026-11-25) | 2, 3, 4 | same APK code | Cut to exercise the PC self-update in the Windows test VM (`pc/README.md`, "Verified on Windows 11"). No phone-side change. |
| v0.1.4 (2026-11-26) | 5 | same APK code | PC side gains the phone-link server. Verified end to end: phone probe over Wi-Fi into the self-updated Windows VM. |
| v0.1.5 (2026-11-26) | 6 | same APK code | Used to prove the night window: held, then applied by itself at the first poll after the window opened. |
| v0.1.6 (2026-11-26) | 7 | link mode (off by default) | First conversation-capable PC build (`docs/link-protocol.md`). The release APK still runs standalone; link mode needs `-PpcLinkUrl` at build time. |
| v0.1.7 (2026-11-26) | 8 | full media volume on resume (`mediaVolume`) | PC installer now registers the logon task itself and uninstall removes it; single-instance guard. Installed on the VM from the published Setup.exe, service up through the task with the Claude config. |

### Link mode (phone to PC)

The phone streams the microphone to the PC service over `wss://` and plays the PC's spoken reply. It has no compiled-in PC address: it is **paired** with one PC through the home server, which relays the PC's current addresses, port, certificate fingerprint and link token (`docs/home-protocol.md` "Pairing the phone with the PC (relay)", `docs/link-protocol.md` "Transport and authentication (v2)"; phone-side notes in `android/LINK-MODE.md`, PC side in `pc/README.md`).

How it works on the phone:

- Identity: an ECDSA P-256 key in the AndroidKeyStore (alias `shamash-home`, never leaves the phone). Calls to the home server are signed (`X-Shamash-Client` / `-Timestamp` / `-Signature`); a wrong phone clock is corrected from the server's answer.
- The pairing lives in `filesDir/pairing.json` (home URL, phone id, PC id and name, the last link record, when it was fetched, last home contact and error). No file means unpaired.
- Each turn reads the cached record and tries the PC's addresses in order (`wss://<addr>:<port>/`, 3 s each), trusting exactly one certificate (the pinned SHA-256, no hostname check) and sending the token in `hello`. If every address fails or the PC answers `error` stage `auth`, the turn fails into the grey error screen and a background refresh of the PC record starts; a turn never waits on the home server.
- Background sync: the PC record is refreshed at app start, every 10 minutes and after a link failure (the cached one is replaced only on success); a phone heartbeat (version, uptime, battery, last error) goes out every 5 minutes. Failures are logged and kept as "last home error" in the Status page; the grandfather never sees them.
- An unpaired phone shows a large Hebrew notice "הטלפון לא מחובר למחשב" and the button does nothing. (A `-Pstandalone=true` build falls back to the old ElevenLabs-on-phone mode while unpaired.)

**Background jobs.** A long folder tool (the PC promotes any promotable tool still running after 15 s) does not keep him in front of the yellow pulse: the PC answers "אני עדיין עובד על זה, אדווח כשאסיים" like any reply and the screen returns to idle. When the job ends the PC pushes a `notify` (text plus audio) on a long-lived `listen` socket the phone keeps open (`link/NotifyChannel.kt`, started with the app, reconnecting after drops). `SessionController.onNotify` speaks it on the green reply screen only when the screen is IDLE; while listening, working, speaking or showing an error it queues the notify and plays it once the screen is idle (in order), then acks it (`notify_ack`) so the PC can forget it. A tap while it speaks silences it and acks it; its text stays on screen. A PC notify that arrives while the phone is off the network waits on the PC and is delivered when the socket reconnects. Details: `docs/link-protocol.md`, "Notify".

**Pairing (owner):**

1. On the PC: tray icon, "Pair phone...". The window shows a QR code and, under it, the code as text.
2. On the phone: hold three fingers for 5 seconds, tap "Pair with PC", then "Scan QR code" (camera permission is pre-granted when the app is device owner; otherwise allow it once). Without a camera, type the home server URL (prefilled from the `homeUrl` build flag, if one was set) and the code.
3. The menu says "Paired with <PC name>"; "Status" shows the addresses and the first 8 characters of the pinned fingerprint. If the PC has not reported an address yet, "Refresh PC address" fetches it once the PC service is running.

Re-pairing (a reinstalled PC, a second PC) is the same steps; the phone keeps its id and is re-bound. "Unpair" forgets the PC; the key stays.

#### Maintenance menu

Three fingers for 5 seconds on the main screen. Owner-facing, English, large buttons, in this order:

| Item | Does |
|---|---|
| Wi-Fi & internet | Android's internet panel (falls back to the Wi-Fi settings) |
| Pair with PC | scan the QR code, or enter home URL and code |
| Refresh PC address | fetches the PC record now and shows the result inline |
| Status | app version, paired PC name and id, addresses, port, first 8 characters of the pin, record age, last home contact and error, battery and charging, device-owner and lock-task flags, the update state, Wi-Fi name if Android lets the app read it |
| Test speaker | plays the bundled "not charging" clip at the current media volume |
| Check for updates | starts Obtainium (`dev.imranr.obtainium`) if installed, else says so. While the app is device owner it reads **Update now** instead: checks GitHub, downloads and installs a newer release at once (no night window) and shows the result inline |
| Android settings | the system Settings app |
| Wireless debugging | a page with the state (on / off / not permitted, with the `pm grant` command), USB debugging on/off, **Turn on** (writes `adb_wifi_enabled`, needs the grant) and **Open pairing page** (Android's Developer options, where the port and the pairing code are shown) |
| Unpair | after confirmation, deletes `pairing.json` and the cached record |
| Leave kiosk | after confirmation, stops lock task (only while it is active) |
| Release device owner | only while the app is device owner; after confirmation, undoes the kiosk policies and gives up device owner (see Escape hatches), then the app relaunches as an ordinary app |
| Restart app | relaunches the app in a fresh process |
| Close | back to the main screen |

With `ShamashConfig.lockTask = true` the lock-task allowlist also contains `com.android.settings` (without it the Wi-Fi panel and Settings silently do not open) and Obtainium; the default (`lockTask = false`) leaves the allowlist empty. The device-owner policy also pre-grants CAMERA next to RECORD_AUDIO.

#### Debug override

Debug builds only (release builds blank these): `./build.sh assembleDebug -PpcLinkUrl=wss://<host>:8777/ -PpcLinkToken=<token>` (env `SHAMASH_PC_LINK_URL`, `SHAMASH_LINK_TOKEN`) talks to that PC regardless of the pairing. Add `-PpcLinkPin=<sha256 hex of the certificate>` to pin it; without a pin the debug build trusts any certificate and logs a loud warning. Resolution order per turn: debug override, then paired record, then unpaired.

#### Build flags

| Flag (env) | Meaning |
|---|---|
| `-PhomeUrl` (`SHAMASH_HOME_URL`) | default home server URL in the manual pairing form; may be empty (a public hostname, not a secret; never commit one) |
| `-Pstandalone=true` | an unpaired phone uses ElevenLabs directly (needs `ELEVENLABS_KEY`); otherwise the key is not needed |
| `-PpcLinkUrl`, `-PpcLinkToken`, `-PpcLinkPin` (`SHAMASH_PC_LINK_URL`, `SHAMASH_LINK_TOKEN`, `SHAMASH_LINK_PIN`) | debug override, see above |
| `-PfakeTranscriber=true` | debug APK that never calls ElevenLabs |
| `-PupdateFeedUrl` (`SHAMASH_UPDATE_FEED_URL`) | debug only: the self-update feed (GitHub "latest release" JSON shape); empty means GitHub. Release builds blank it |
| `-PtestOnly=false` (`SHAMASH_TEST_ONLY`) | debug only: build the debug APK without `android:testOnly`, which the self-updater needs (the system refuses to install a testOnly APK from a session) |
| `SHAMASH_VERSION_NAME`, `SHAMASH_VERSION_CODE`, `SHAMASH_KEYSTORE_*` | release versioning and signing |

Earlier verification notes (2026-11-26/27, plain `ws://` era): the Windows VM round trip, the first real Claude turns and the Obtainium install test on the Pixel 7 Pro are recorded in `pc/README.md` and `docs/tasks.md`. The phone was put back on the debug build and is **not** device owner at the moment; Obtainium is still installed and tracking the repo. The pairing, signing, pinning and maintenance menu described here are tested by unit tests only, not yet on a phone.

One release carries both halves. Order matters: `tools/release.sh --publish` first (it uses `gh release create`, which refuses an existing tag), then `SHAMASH_VERSION_NAME=<same> pc/build.sh publish pack upload`, whose `vpk upload --merge` adds the Windows assets to that release.

### Switching the phone from the debug build to releases

The phone currently runs the debug build as device owner. Release and debug signatures differ, so the switch is one manual round over adb, with the phone on and connected:

```
adb shell dpm remove-active-admin net.backslasher.shamash/.kiosk.ShamashAdminReceiver   # allowed: debug is testOnly
adb uninstall net.backslasher.shamash
adb install -r shamash-0.1.0.apk                                                       # no -t: release is not testOnly
adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver
```

Then check the device checklist items that matter (boot to app, mic grant, a short session) because R8 minification only runs in release builds. After this, `remove-active-admin` no longer works; a bad release is fixed by shipping a good one, and the only way back to the debug build is a factory reset.

### Obtainium

1. Install Obtainium itself from its releases, <https://github.com/ImranR98/Obtainium/releases> (`adb install app-release.apk`), or from F-Droid.
2. In Obtainium, Add App, source URL `https://github.com/BackSlasher/shamash`. It tracks GitHub Releases and picks the APK asset.
3. Grant Obtainium "Install unknown apps" when asked.
4. In Obtainium settings turn on background update checks.

Two things to know before the first Obtainium install (seen 2026-11-27, "failureConflict [Shamash]"):
- A debug build loaded over adb is signed with the debug key; the release APK with the release key. Android refuses to update one with the other, so uninstall the debug build once (`adb uninstall net.backslasher.shamash`) before the first Obtainium install. After that Obtainium updates cleanly.
- The release build only talks to a PC if `SHAMASH_PC_LINK_URL` (a `wss://` address) was set in `.env` when `tools/release.sh` ran; without it the APK is the standalone speech-to-text demo. For VM testing keep the debug link build (`./build.sh assembleDebug -PpcLinkUrl=ws://<host>:8777/`), which is the only one that may use plain `ws://`.

Obtainium cannot install silently on a stock phone: without Shizuku or root it downloads the APK and shows a notification, and someone taps Install. That is acceptable for the POC phone. Prompt-free updates come from the app itself once it is device owner (next section); Obtainium then stays as the fallback for a phone that is not owner.

## Device test checklist

Maps to brief section 7 "Done means".

Debug-build screen preview (emulator): `adb shell am broadcast -a net.backslasher.shamash.SHOW -p net.backslasher.shamash --es state SPEAKING --es transcript "..." --es reply "..."` (state IDLE, LISTENING, WORKING or SPEAKING; stays until the next tap; no-op in release).

Status as of 2026-11-25 09:30, Pixel 7 Pro, Android 16 (API 36), debug build, device owner set, phone on the owner's main Wi-Fi (after a factory reset and re-provisioning that morning):

- [x] 1. After `adb reboot` the phone shows the Idle button with no user action. Verified 09:20: app in front, lock task `LOCKED`, awake, Wi-Fi joined, adb still authorised.
- [x] 2. Tap: red pulsing screen; realtime session ready 330 ms after the tap. *Spoken Hebrew not yet tested on the device; only ambient sound.*
- [x] 3. Tap again: amber, then the final transcript, then Idle. Final text 1.2 s after the stop tap for a 7 s clip.
- [x] 4. WAV (16 kHz mono 16-bit, correct duration) and JSON per session; `adb pull` works.
- [x] 5. No network, tap: grey Error ("אין חיבור") within 13 ms, nothing recorded.
- [x] 6. Home, Back, Recents, swipe from top, swipe from bottom: focus stays in the app, lock task state `LOCKED`. `remove-active-admin` exercised 09:24: lock task went to `NONE`; `set-device-owner` again plus a reinstall brought it back to `LOCKED`.
- [x] 7. `.env` and `local.properties` are untracked; the key is only in `BuildConfig`.
- [x] 8. Provisioning steps worked end to end on the second attempt; README updated with what was learned.
- [x] 2026-11-25: after a reboot the lock task blocked the USB-debugging dialog, adb stayed `unauthorized` and a factory reset was needed. This is why the escape hatches exist (three-finger hold, safe boot allowed).
- [x] Three-finger hold verified by the owner at 09:17 from inside the kiosk: lock task `LOCKED` → `NONE`, label shown, app stayed in front. (Once, the label also appeared at the top of the screen as well as the bottom; not reproduced.)
- [ ] Long PC tool (link mode): with the PC sending `working` every 5 s, the phone keeps the orange "working" screen for 90 s of tool time and plays the reply; a turn over 5 minutes shows "זה לוקח יותר מדי זמן"; 60 s of silence from the PC still shows "אין חיבור". Unit-tested; not yet run on a device.
- [x] Long sessions on the current build, silent room, driven by `adb shell input tap`: 30 s session had its periodic commit at 25.8 s, final commit answered in 188 ms, batch 7.6 s; the 120 s session auto-stopped at 120.0 s after four periodic commits, batch 3.4 s, stop-to-final 3.6 s. Both WAVs the right length, transcripts empty (silence).

Also seen:

- The power button turns the screen off (`Dozing`). The app re-wakes it on `ACTION_SCREEN_OFF` (3 s wake lock, receiver held for the activity's whole lifetime, since a start/stop-scoped one is unregistered before the broadcast arrives). Verified 2026-11-25 09:48 over adb: back to `Awake` within 1 s, twice in a row.
- A 120 s session on the first build timed out in the final step ("Timed out waiting for the final transcript (20000 ms)"); the batch timeout is now 90 s and the long-session case needs a re-test.
- A swipe no longer counts as a tap (touch-slop check added 2026-11-25 12:17): with the status bar enabled, the swipe that opens Quick Settings reached the app and started a session. Verified: two swipes from the top opened the drawer with 0 sessions started; a real tap still starts one.
- Regular-app mode (`ShamashConfig.lockTask = false`, 2026-11-25 12:18, after a reboot): boots into the app, lock task `NONE`, no pinning dialog, Quick Settings drawer with the Internet tile reachable by swiping from the top. Note: switching the flag on a running provisioned phone without a reboot left the task in screen-pinning (`PINNED`, "App is pinned" dialog) because the task had launched allowlisted; `adb shell am task lock stop` or a reboot clears it.
- The on-device recogniser does not offer Hebrew (`he-IL: supported=[]`), as the brief expected.
- The start tone is captured in the first ~150 ms of the WAV. Batch now sends `tag_audio_events=false` so it is not labelled; whether it harms recognition of the first word needs a listening test.

Still to check with a person present:

- [x] Spoken Hebrew: live partials appear while speaking, final transcript correct. Field test 2026-11-25 12:20–12:41 at the grandfather's home, see below.
- [ ] Start and stop tones play from the bottom speaker, at a usable volume.
- [ ] Haptic feedback present or absent (note which).
- [ ] Hebrew text size and legibility from the stand; mixed Hebrew/English order.
- [x] A session longer than 25 s (periodic commit) and the full 120 s auto-stop, on the current build (silent room; see above).
- [x] `adb shell dpm remove-active-admin ...` then re-provision.

### Field test with the user (2026-11-25, another house, its Wi-Fi)

Owner's report: worked very well once the user was told to press again when done. Two UX findings: he did not know to stop talking / press again, and other people's speech in the room was picked up. Recordings pulled afterwards (seven sessions):

| Session | Length | First partial | Stop → final | Result |
|---|---|---|---|---|
| 12:20:52 | 18 s | 1.5 s | 1.2 s | "שלום. זו בדיקה. מה שלומך?" realtime and batch identical |
| 12:21:28 | 120 s auto-stop | — | — | Nobody addressed the phone. Batch failed: `Unable to resolve host api.elevenlabs.io` (Wi-Fi reconnected 12:23:33–12:24:50 per logcat); WAV saved |
| 12:36:02 | 21 s | 2.2 s | 4.9 s | User's request plus the owner's instruction, both transcribed; batch slightly cleaner than realtime |
| 12:36:30 | 4 s | 1.3 s | 2.8 s | "שנה את הרווח בין השורות לאחד וחצי." clean |
| 12:40:50 | 4 s | 4.3 s | 1.9 s | Empty transcripts (no speech) |
| 12:40:56 | 0.1 s | — | — | Double tap: batch HTTP 400 "File is corrupted" (fixed: sessions under `minBatchAudioMs` skip the upload) |

What the recordings show:

- **Realtime hallucinates on crosstalk; batch does not.** For the 120 s session the live stream produced 130 partials of fluent-looking but meaningless Hebrew from faint background speech. Batch `scribe_v3` on the same WAV (plain and with `diarize=true`) found 7 words in total, a snippet of someone's phone call at 41.6–44.2 s, and nothing else. The PC side must treat realtime text as display only and trust the batch result.
- **Diarization works on this mic.** The 21 s session separates the user (speaker 0: "שנה לי את הרווח בין השורות לאחד וחצי. אז הוא משנה?") from the owner (speaker 1: "לא. … וכשאתה מסיים אתה צריך ללחוץ עוד פעם") cleanly with word timestamps. A later "keep the first speaker" rule is feasible.
- **Transient network loss** mid-session hits the batch step while the already-open realtime socket survives. The hard-fail policy held: grey error, WAV kept.
- Stop-to-final was 1.2–4.9 s on real speech, first partial 1.3–2.2 s.

Open UX decision: auto-stop after N seconds of silence (behind a config value) so a forgotten second tap still ends the session, versus waiting for the PC side's spoken reply to make turn-taking obvious.

## PC side

- `pc/` is the Windows service (`pc/README.md`): link server, speech-to-text, Claude, text-to-speech, self-update.
- `docs/link-protocol.md` is the phone-to-PC contract; `docs/tasks.md` is the owner-maintained list of what the agent must be able to do on the computer (fill in the environment table first: Windows and Office editions, email client, where documents live).
- `tools/winvm/` runs a Windows 11 test VM; `tools/winvm/snapshot.sh` saves and restores whole-VM snapshots so a test can always start from the clean `win11-base` image and install Shamash fresh.

## PC-link spike (2026-11-25)

Beyond the POC: a measurement of the future phone → PC audio path, using `tools/pclink/` (podman WebSocket server) and the debug-only probe in the app (`tools/pclink/README.md`). Each probe streams real microphone audio as 100 ms PCM frames; the server acks every frame and writes a WAV.

| Path | Frames / acks | Gaps | RTT ms min / median / max / p95 | Server inter-arrival ms min / median / max |
|---|---|---|---|---|
| USB (`adb reverse`), 10 s | 100 / 100 | 0 | 8 / 12 / 15 / 14 | 93 / 100 / 107 |
| Main Wi-Fi, 10 s | 100 / 100 | 0 | 11 / 17 / 72 / 24 | 57 / 100 / 154 |
| Main Wi-Fi, 30 s | 299 / 299 | 0 | 10 / 17 / 275 / 28 | (not captured) |

Findings:

- The owner's guest Wi-Fi isolates clients from the LAN: the phone could ping its gateway but every connection to the PC was refused (no firewall on the PC). The phone is now on the main Wi-Fi, which works. The real system needs the phone on the main network, or USB.
- USB through `adb reverse` is a usable transport and would suit a cabled dock: lowest and steadiest latency, no Wi-Fi power-save spikes.
- Wi-Fi is fine for 100 ms frames (no gaps, median 17 ms) but has occasional spikes of 70–275 ms, consistent with the 50–130 ms ping times seen from the phone.
- Plain `ws://` is blocked by Android's default network security policy. Debug builds now carry `src/debug/res/xml/network_security_config.xml` allowing cleartext; release builds do not, so the real link must be `wss://` (or a VPN/pinned TLS, as the brief's end state already says).
- The received WAVs are correct 16 kHz mono files of the right length.

### Open questions for the owner

All four were answered on 2026-11-25 (see owner decisions).
