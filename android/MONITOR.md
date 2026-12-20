# Shamash Monitor

A small Android app for the family. It keeps an always-visible red notification showing whether the Shamash setup
(grandfather's PC and his kiosk phone) is healthy, and tapping it opens a stats page. It reads
`GET <server>/status.json` from the home server's UI address (default `https://shamash.fort.backslasher.net`), which
is protected by a client certificate.

## Install the client certificate

1. Get the certificate file (`.p12` / `.pfx`) and its password from the owner, and put it on the phone.
2. Settings > Security (or Security & privacy) > Encryption & credentials > Install a certificate >
   **VPN & app user certificate**, pick the file and enter the password.
3. Open Shamash Monitor. On first run it asks which certificate to use; pick the family one. You can change it any
   time with the "Choose certificate" button. Allow notifications when asked.

## Install and update with Obtainium

Add the app from this repository's GitHub URL, then in the app's settings:

- Filter release titles by regex: `^Shamash Monitor` (this field matches the release title, not the tag)
- APK filter (regex): `shamash-monitor-.*\.apk`

Monitor releases are tagged `monitor-v<version>` and are never marked "latest", so they do not affect the kiosk
app's own updates.

## Starting and stopping

The app never starts by itself: not after a reboot and not after an update. Open it to bring the notification
back. Force stop removes it until the next time you open the app.

## What the notification means

Red, always there, one line (tap for details, "Refresh" to check now). It refreshes every 5 minutes, when the
screen turns on, and when you open the app. Problems come first:

- `Phone ✓ 87% charging · PC ✓ · last turn 14:02` all good
- `Phone offline 2 h · PC ✓` the phone has not reported for 15+ minutes
- `Phone not charging 41%` the phone is off its charger
- `PC offline since 09:12` the PC has not reported for 15+ minutes
- `PC awake but phone disconnected 7 min today` the phone and PC lost touch while the PC was in use
- `Can't reach Athena: <reason>` this phone could not get the status (no certificate, certificate rejected, no
  internet, server error); the stats page explains in plain words.

## Building (maintainers)

`./build.sh :monitor:testDebugUnitTest :monitor:assembleDebug`. Release: `tools/release-monitor.sh [--publish]` with
`SHAMASH_MONITOR_VERSION_NAME/CODE` (its own version line, separate from `SHAMASH_VERSION_*`). Debug builds also
trust user-installed CAs (for emulator tests with a private CA); release builds trust only system CAs.
