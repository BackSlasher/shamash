#!/usr/bin/env bash
# Synthesise a multi-finger hold on the emulator touchscreen (Linux multitouch protocol B via sendevent).
# Usage: three-finger.sh [hold_seconds=6] [fingers=3] [device=/dev/input/event2]
# The emulator exposes several virtio_input_multi_touch_N devices (one per display); _1 (event2) is the main screen.
# This device is stylus-capable (BTN_TOOL_PEN/BTN_STYLUS, no BTN_TOUCH): a finger is down only when ABS_MT_PRESSURE (58) > 0,
# otherwise Android sees hover. Coordinates are in the device range 0..32767 (not pixels). fingers=1 is a plain long press (negative control).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
hold="${1:-6}"; n="${2:-3}"; dev="${3:-/dev/input/event2}"
xs=(10000 16000 22000 16000); ys=(16000 16000 16000 22000)
down=""
for ((i = 0; i < n; i++)); do
  down+=" sendevent $dev 3 47 $i; sendevent $dev 3 57 $((100 + i)); sendevent $dev 3 53 ${xs[$i]}; sendevent $dev 3 54 ${ys[$i]}; sendevent $dev 3 58 500;"
done
down+=" sendevent $dev 0 0 0"
up=""
for ((i = 0; i < n; i++)); do up+="sendevent $dev 3 47 $i; sendevent $dev 3 58 0; sendevent $dev 3 57 -1; "; done
up+="sendevent $dev 0 0 0"
# sendevent needs root (google_apis image: adb root; the emulator drops it on every boot)
"$here/emu.sh" adb root >/dev/null 2>&1 || true; sleep 1
"$here/emu.sh" adb shell "$down"
sleep "$hold"
"$here/emu.sh" adb shell "$up"
