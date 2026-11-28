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
# Host ports (EMU_HOST_PORTS, set by emu.sh): rootless podman's pasta gives the container no way to reach
# host services, and the emulator's 10.0.2.2 is this container's loopback while the host's LAN address (what
# the phone's pairing record holds) is this container's own address. So listen on those ports on all container
# addresses and forward to the host through pasta's gateway mapping (host.containers.internal).
# (pasta's own -T cannot do this: it binds [::]:<port> on the namespace loopback, which then blocks any
# listener on the container's LAN address for the same port.)
if [ -n "${EMU_HOST_PORTS:-}" ]; then
  cat > /tmp/Fwd.java <<'JAVA'
import java.net.*;
public class Fwd {
  public static void main(String[] a) throws Exception {
    for (String s : a) {
      int port = Integer.parseInt(s);
      ServerSocket ss = new ServerSocket(port, 50, InetAddress.getByName("0.0.0.0"));
      new Thread(() -> { while (true) { try { Socket c = ss.accept(); Socket u = new Socket("host.containers.internal", port);
        pipe(c, u); pipe(u, c); } catch (Exception e) {} } }).start();
    }
  }
  static void pipe(Socket i, Socket o) { new Thread(() -> { try { i.getInputStream().transferTo(o.getOutputStream()); }
    catch (Exception e) {} finally { try { i.close(); o.close(); } catch (Exception e) {} } }).start(); }
}
JAVA
  # shellcheck disable=SC2086
  java /tmp/Fwd.java $EMU_HOST_PORTS &
  echo ">> forwarding container ports {$EMU_HOST_PORTS} to the host"
fi
adb start-server
exec emulator -avd "$NAME" -no-window -no-audio -no-boot-anim -no-snapshot -gpu swiftshader_indirect \
  -accel on -netdelay none -netspeed full -memory 2048 -cores 2 -no-metrics
