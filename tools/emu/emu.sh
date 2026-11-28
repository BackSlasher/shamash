#!/usr/bin/env bash
# Disposable Android emulator (API 34, google_apis x86_64) in rootless podman.
# EMU_POSTER=<png> emu.sh start   puts the png on the virtual scene camera's wall (back camera becomes virtualscene).
# Usage: emu.sh start|stop|destroy|adb ...|install <apk>|screenshot <png>|
#        power ac on|off | power capacity <n> | power status not-charging | logcat [args] | status
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
state="${SHAMASH_EMU_DIR:-$HOME/vm/shamash-emu}"
name="shamash-emu"
image="localhost/shamash-emu:$(cat "$here/Containerfile" "$here/entry.sh" | sha256sum | cut -c1-12)"

# Host TCP ports the emulator may reach (README "Reaching the host"). A change recreates the container.
host_ports="${EMU_HOST_PORTS:-8777 18000}"
netspec="host-ports:$host_ports"   # recorded as a container label; a change recreates the container

running() { [ "$(podman inspect -f '{{.State.Running}}' "$name" 2>/dev/null)" = true ]; }
exists() { podman container exists "$name"; }
adb_() { podman exec "$name" adb -s emulator-5554 "$@"; }
need() { running || { echo "emulator container not running; run: $0 start" >&2; exit 1; }; }

cmd="${1:-}"; [ $# -gt 0 ] && shift
case "$cmd" in
  start)
    podman image exists "$image" || podman build -t "$image" -f "$here/Containerfile" "$here"
    mkdir -p "$state/sdk" "$state/avd"
    if exists && [ "$(podman inspect -f '{{index .Config.Labels "shamash.emu.net"}}' "$name")" != "$netspec" ]; then
      echo ">> network ports changed ($host_ports); recreating the container (AVD and SDK are kept)" >&2
      podman rm -f "$name" >/dev/null
    fi
    # EMU_POSTER=<png on the host>: show it on the virtual scene camera's wall (e.g. a QR code to scan; see README "Camera").
    # The emulator reads posters only from its SDK resources dir (an Toren1BD.posters in the AVD dir is ignored), so
    # patch poster.png and Toren1BD.posters there (originals kept as *.orig) and switch the back camera to virtualscene.
    if [ -n "${EMU_POSTER:-}" ] && [ -d "$state/sdk/emulator/resources" ] && [ -d "$state/avd/shamash.avd" ]; then
      res="$state/sdk/emulator/resources"
      for f in poster.png Toren1BD.posters; do [ -f "$res/$f.orig" ] || cp "$res/$f" "$res/$f.orig"; done
      cp "$EMU_POSTER" "$res/poster.png"
      # Camera at the origin looking down -z; +x is screen right. These values frame a 1000 px square QR in the scanner box.
      cat > "$res/Toren1BD.posters" <<POSTERS
poster wall
size ${EMU_POSTER_SIZE:-0.75 0.75}
position ${EMU_POSTER_POS:-0.24 -0.18 -1.5}
rotation ${EMU_POSTER_ROT:-0 0 0}
default poster.png
POSTERS
      sed -i 's/^hw.camera.back *=.*/hw.camera.back = virtualscene/' "$state/avd/shamash.avd/config.ini"
    fi
    if ! exists; then
      podman run -d --name "$name" --device /dev/kvm \
        --label "shamash.emu.net=$netspec" -e "EMU_HOST_PORTS=$host_ports" \
        -v "$state/sdk:/sdk" -v "$state/avd:/avd" "$image" >/dev/null
    elif ! running; then
      podman start "$name" >/dev/null
    fi
    echo ">> waiting for boot (first start downloads ~1.5 GB of SDK)" >&2
    t0=$(date +%s)
    until running && [ "$(podman exec "$name" adb -s emulator-5554 shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = 1 ]; do
      running || { echo "container exited:" >&2; podman logs --tail 30 "$name" >&2; exit 1; }
      [ $(( $(date +%s) - t0 )) -gt 1500 ] && { echo "boot timeout" >&2; exit 1; }
      sleep 3
    done
    echo "booted in $(( $(date +%s) - t0 ))s" >&2 ;;
  stop) podman stop -t 10 "$name" >/dev/null 2>&1 || true ;;
  destroy)
    podman rm -f "$name" >/dev/null 2>&1 || true
    rm -rf "$state/avd"   # keeps the SDK cache; rm -rf "$state" to drop that too
    ;;
  adb) need; adb_ "$@" ;;
  install) need; apk="${1:?apk path}"
    podman cp "$apk" "$name:/tmp/install.apk"
    adb_ install -t -r /tmp/install.apk ;;
  screenshot) need; out="${1:?output png}"
    adb_ exec-out screencap -p > "$out"; echo "$out" ;;
  power) need
    case "${1:-}" in
      ac) adb_ emu power ac "${2:?on|off}" ;;
      capacity) adb_ emu power capacity "${2:?0-100}" ;;
      status) adb_ emu power status "${2:?charging|discharging|not-charging|full}" ;;
      *) echo "power ac on|off | power capacity <n>" >&2; exit 2 ;;
    esac ;;
  logcat) need; adb_ logcat "$@" ;;
  status) running && echo running || echo stopped ;;
  *) sed -n '2,4p' "$0" >&2; exit 2 ;;
esac
