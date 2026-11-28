#!/usr/bin/env bash
# Container entrypoint: ensure SDK + AVD exist, then run the emulator in the foreground.
set -euo pipefail
API="${EMU_API:-34}"
PKG="system-images;android-$API;google_apis;x86_64"
NAME="shamash"
if [ ! -x /sdk/cmdline-tools/latest/bin/sdkmanager ]; then
  echo ">> downloading cmdline-tools"
  mkdir -p /sdk/cmdline-tools
  curl -fsSL -o /tmp/ct.zip https://dl.google.com/android/repository/commandlinetools-linux-11076708_latest.zip
  unzip -q /tmp/ct.zip -d /sdk/cmdline-tools && mv /sdk/cmdline-tools/cmdline-tools /sdk/cmdline-tools/latest
fi
if [ ! -d /sdk/emulator ] || [ ! -d "/sdk/system-images/android-$API/google_apis/x86_64" ]; then
  echo ">> installing SDK packages"
  yes | sdkmanager --licenses >/dev/null || true
  sdkmanager "platform-tools" "emulator" "$PKG"
fi
if [ ! -d "/avd/$NAME.avd" ]; then
  echo ">> creating AVD"
  echo no | avdmanager create avd -n "$NAME" -k "$PKG" -d pixel_7_pro --force
  cfg="/avd/$NAME.avd/config.ini"
  sed -i '/^hw.ramSize/d;/^hw.lcd.width/d;/^hw.lcd.height/d;/^hw.lcd.density/d;/^disk.dataPartition.size/d' "$cfg"
  cat >> "$cfg" <<CFG
hw.ramSize=2048
hw.lcd.width=1080
hw.lcd.height=2340
hw.lcd.density=420
disk.dataPartition.size=4G
hw.keyboard=yes
CFG
fi
adb start-server
exec emulator -avd "$NAME" -no-window -no-audio -no-boot-anim -no-snapshot -gpu swiftshader_indirect \
  -accel on -netdelay none -netspeed full -memory 2048 -cores 2 -no-metrics
