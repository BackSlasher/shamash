# Disposable Android emulator (rootless podman)

`tools/emu/emu.sh start|stop|destroy|adb ...|install <apk>|screenshot <png>|power ac on|off|power capacity <n>|power status <s>|logcat [args]|status`

- Image: our own `Containerfile` (temurin JDK 17 + emulator runtime libs); the SDK (cmdline-tools, platform-tools, emulator, `system-images;android-34;google_apis;x86_64`) is downloaded on first `start` into `~/vm/shamash-emu/sdk` (~5 GB, reused). AVD data is `~/vm/shamash-emu/avd`; `destroy` removes the container and the AVD but keeps the SDK.
- Chosen over Google's container-scripts / budtmo images: no registry dependency or multi-GB prebuilt image, and the exact system image (google_apis, not playstore, so `dpm set-device-owner` works) is explicit.
- KVM: `--device /dev/kvm` (the node is world-writable here). Headless: `-no-window -gpu swiftshader_indirect -no-snapshot`, 2 GB RAM, 2 cores, 1080x2340 @420dpi. Cold boot ~30 s after the first download.
- adb runs inside the container only (`podman exec`); nothing is exposed on the network, so it cannot reach a real phone.

## Gotchas
- `power ac off` alone leaves `dumpsys battery` at `status: 2` (charging). Also run `power status not-charging` (status 4) to match an unplugged/not-charging phone.
- First launch shows the "Viewing full screen" hint and a RECORD_AUDIO prompt until the app is device owner (then permissions are granted by policy).
- Device owner works with no accounts on a fresh AVD: `emu.sh adb shell dpm set-device-owner net.backslasher.shamash/.kiosk.ShamashAdminReceiver`. Reinstall afterwards so policies apply in `onCreate`.
- No snapshots: every `start` of an existing container cold-boots; `destroy` for a clean device.
- Emulator is x86_64: the APK must contain x86_64 libs (or none).
