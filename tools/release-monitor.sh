#!/usr/bin/env bash
# Build the signed Shamash Monitor APK and print (or with --publish, run) the `gh release create` command.
# The monitor has its own version line and its own releases (tag monitor-v<version>), created with
# --latest=false so they never become the repo's "latest" release (the kiosk phone's self-updater and the
# PC's updater read the latest release).
#
# Required env: SHAMASH_KEYSTORE_FILE, SHAMASH_KEYSTORE_PASSWORD, SHAMASH_KEY_ALIAS,
#               SHAMASH_KEY_PASSWORD, SHAMASH_MONITOR_VERSION_NAME, SHAMASH_MONITOR_VERSION_CODE
# Always sign with the same keystore, or Obtainium/Android will refuse the update.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

if [ -f .env ]; then
  set -a
  # shellcheck disable=SC1091
  . ./.env
  set +a
fi

for v in SHAMASH_KEYSTORE_FILE SHAMASH_KEYSTORE_PASSWORD SHAMASH_KEY_ALIAS SHAMASH_KEY_PASSWORD \
         SHAMASH_MONITOR_VERSION_NAME SHAMASH_MONITOR_VERSION_CODE; do
  [ -n "${!v:-}" ] || { echo "missing env var $v" >&2; exit 1; }
done

if [ -n "$(jj diff --summary)" ]; then
  echo "working copy has uncommitted changes; run 'jj commit' first" >&2
  exit 1
fi

export SHAMASH_MONITOR_VERSION_NAME SHAMASH_MONITOR_VERSION_CODE SHAMASH_KEYSTORE_FILE
./build.sh :monitor:assembleRelease

built=android/monitor/build/outputs/apk/release/monitor-release.apk
[ -f "$built" ] || { echo "no signed APK at $built (signing config not applied?)" >&2; exit 1; }
apk="android/monitor/build/outputs/apk/release/shamash-monitor-$SHAMASH_MONITOR_VERSION_NAME.apk"
cp "$built" "$apk"

cmd=(gh release create "monitor-v$SHAMASH_MONITOR_VERSION_NAME" "$apk" --latest=false
     --title "Shamash Monitor $SHAMASH_MONITOR_VERSION_NAME"
     --notes "Shamash Monitor $SHAMASH_MONITOR_VERSION_NAME (versionCode $SHAMASH_MONITOR_VERSION_CODE)")
if [ "${1:-}" = "--publish" ]; then
  "${cmd[@]}"
else
  printf '%q ' "${cmd[@]}"; echo
fi
