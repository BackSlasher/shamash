# Disposable Android emulator (rootless podman)

`tools/emu/emu.sh start|stop|destroy|adb ...|install <apk>|screenshot <png>|power ac on|off|power capacity <n>|power status <s>|logcat [args]|status`

- Image: our own `Containerfile` (temurin JDK 17 + emulator runtime libs); the SDK (cmdline-tools, platform-tools, emulator, `system-images;android-34;google_apis;x86_64`) is downloaded on first `start` into `~/vm/shamash-emu/sdk` (~5 GB, reused). AVD data is `~/vm/shamash-emu/avd`; `destroy` removes the container and the AVD but keeps the SDK.
- Chosen over Google's container-scripts / budtmo images: no registry dependency or multi-GB prebuilt image, and the exact system image (google_apis, not playstore, so `dpm set-device-owner` works) is explicit.
- KVM: `--device /dev/kvm` (the node is world-writable here). Headless: `-no-window -gpu swiftshader_indirect -no-snapshot`, 2 GB RAM, 2 cores, 1080x2340 @420dpi. Cold boot ~30 s after the first download.
- adb runs inside the container only (`podman exec`); nothing is exposed on the network, so it cannot reach a real phone.

## Reaching the host
Rootless podman uses pasta, so by default the container (and the emulator inside it) cannot reach host services: inside the emulator `10.0.2.2` is the *container's* loopback, and the host's LAN address seen from inside the container is the container's own address.
- `entry.sh` starts a tiny Java forwarder (the JDK is already in the image) that listens on `0.0.0.0:<port>` in the container for every port in `EMU_HOST_PORTS` (default `8777 18000`: the PC link on the host-published VM port, and a local home server) and relays to `host.containers.internal`. So both `10.0.2.2:<port>` and `<host LAN address>:<port>` (what the phone's pairing record holds, e.g. `192.168.1.138:8777`) work from the emulator.
- Why not pasta's `-T/--tcp-ns` (`--network pasta:-T,<port>`)? It does forward container-to-host, but it only listens on the namespace's loopback (it binds `[::]:<port>` on `lo`; an address prefix such as `0.0.0.0/<port>` is rejected), so connections to the container's own LAN address are refused, and the wildcard bind also blocks a forwarder from listening on that address for the same port. A forwarder alone covers both addresses.
- The host service must listen on 0.0.0.0 (or at least be reachable through pasta's gateway mapping); one bound to the host's loopback only may not be.
- `EMU_HOST_PORTS="8777 18000 9000" emu.sh start` makes `start` recreate the container when the port list differs from the one the container was created with (labelled `shamash.emu.net`). The AVD and SDK live in `~/vm/shamash-emu` and survive; only `destroy` deletes the AVD (never the SDK).

## Gotchas
- `power ac off` alone leaves `dumpsys battery` at `status: 2` (charging). Also run `power status not-charging` (status 4) to match an unplugged/not-charging phone.
- First launch shows the "Viewing full screen" hint and a RECORD_AUDIO prompt until the app is device owner (then permissions are granted by policy).
- Device owner works with no accounts on a fresh AVD: `emu.sh adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver`. Reinstall afterwards so policies apply in `onCreate`.
- No snapshots: every `start` of an existing container cold-boots; `destroy` for a clean device.
- Emulator is x86_64: the APK must contain x86_64 libs (or none).

## Input and camera
- `tools/emu/three-finger.sh [hold_s=6] [fingers=3]` synthesises a multi-finger hold with `sendevent` (needs `adb root`, done by the script). The touchscreen is `/dev/input/event2` (`virtio_input_multi_touch_1`; the other `_N` devices belong to extra displays). It is stylus-capable (no BTN_TOUCH), so a finger is "down" only while `ABS_MT_PRESSURE` > 0; without it Android sees hover only. Coordinates are 0..32767, not pixels.
- Camera: `EMU_POSTER=<png> emu.sh start` puts the image on the virtual scene camera's view (back camera = virtualscene). Use it to scan a QR shown by the PC: crop the dialog to the QR with its quiet zone and scale to ~1000 px. The poster appears mirrored to the scanner and still decodes. The emulator only reads `Toren1BD.posters` from the SDK `resources` dir, so `start` patches it there (originals kept as `*.orig`). Position/size tune with `EMU_POSTER_POS/SIZE/ROT`. The camera cannot be moved headless (the scene ignores the orientation sensor), so the poster is placed in front of the fixed start pose.
