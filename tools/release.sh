#!/usr/bin/env bash
# Build the signed release APKs (kiosk app and Shamash Monitor, same version) and print (or with --publish, run) the `gh release create` command.
#
# Required env: SHAMASH_KEYSTORE_FILE, SHAMASH_KEYSTORE_PASSWORD, SHAMASH_KEY_ALIAS,
#               SHAMASH_KEY_PASSWORD, SHAMASH_VERSION_NAME, SHAMASH_VERSION_CODE
# Always sign with the same keystore, or Obtainium/Android will refuse the update.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# Like build.sh: the signing variables live in <repo>/.env (git-ignored, never printed).
if [ -f .env ]; then
  set -a
  # shellcheck disable=SC1091
  . ./.env
  set +a
fi

for v in SHAMASH_KEYSTORE_FILE SHAMASH_KEYSTORE_PASSWORD SHAMASH_KEY_ALIAS SHAMASH_KEY_PASSWORD \
         SHAMASH_VERSION_NAME SHAMASH_VERSION_CODE; do
  [ -n "${!v:-}" ] || { echo "missing env var $v" >&2; exit 1; }
done

# Refuse to release uncommitted work (jj has no staging area: any diff in @ is uncommitted).
if [ -n "$(jj diff --summary)" ]; then
  echo "working copy has uncommitted changes; run 'jj commit' first" >&2
  exit 1
fi

export SHAMASH_VERSION_NAME SHAMASH_VERSION_CODE SHAMASH_KEYSTORE_FILE
./build.sh :app:assembleRelease :monitor:assembleRelease

built=android/app/build/outputs/apk/release/app-release.apk
[ -f "$built" ] || { echo "no signed APK at $built (signing config not applied?)" >&2; exit 1; }
apk="android/app/build/outputs/apk/release/shamash-$SHAMASH_VERSION_NAME.apk"
cp "$built" "$apk"

# The kiosk self-updater picks exactly shamash-<version>.apk, so the monitor's name must not match that.
mbuilt=android/monitor/build/outputs/apk/release/monitor-release.apk
[ -f "$mbuilt" ] || { echo "no signed monitor APK at $mbuilt" >&2; exit 1; }
mapk="android/monitor/build/outputs/apk/release/shamash-monitor-$SHAMASH_VERSION_NAME.apk"
cp "$mbuilt" "$mapk"

cmd=(gh release create "v$SHAMASH_VERSION_NAME" "$apk" "$mapk"
     --title "Shamash $SHAMASH_VERSION_NAME" --notes "Shamash $SHAMASH_VERSION_NAME (versionCode $SHAMASH_VERSION_CODE)")
if [ "${1:-}" = "--publish" ]; then
  "${cmd[@]}"
else
  printf '%q ' "${cmd[@]}"; echo
fi
