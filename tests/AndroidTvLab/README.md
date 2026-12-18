# Android TV lab for Windows

Set TV_LAB_SDK to your Android SDK folder and TV_LAB_IMAGE to the Android TV API 36 x86_64 image directory containing system.img. Place a signed build in src/MiracastAutoConnect.Desktop/companion/MiracastAutoConnect.apk. The lab uses a dedicated local AVD. It is intentionally outside the offline `*Smoke` loop. Start it with **run.pyw** (Python 3.11 for Windows) or use the following command at the root of the development checkout.

```powershell
python -B tests/AndroidTvLab/lab.py run
```

The runner rebuilds a small guest receiver and a WPF console test, starts a headless AVD, updates the two lab apps, runs the checks and closes the processes it started. No desktop app, tray, PowerShell projection script, startup setting or real display is used. It does not open a window or register a scheduled task. Allow several minutes for a cold boot.

## Quick setup on a clean TV

Double-click **fresh.pyw** or run `python -B tests/AndroidTvLab/lab.py fresh` at the development checkout root. The test creates a temporary AVD folder and a blank Windows profile. The persistent AVD stays intact. The clean run installs only the mock receiver as a prerequisite. The wizard discovers the private ADB device, checks the APK with aapt and installs it. A virtual remote navigates Android TV Accessibility and confirms the exact AutoConnect prompt. The test checks the disabled state first, captures F5, detects the open receiver, saves the configuration, finishes setup and checks one real UDP burst inside the guest.

Find screenshots of each screen and the last results in `artifacts/tv-lab/fresh`. The console-free launchers write a live run.log. A complete run takes several minutes. Only one lab instance can run at a time.

## Upgrade from 1.2.0 and verify Windows authentication

Use the signed release APK in the desktop companion folder and download the [original v1.2.0 APK](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.2.0/MiracastAutoConnect.apk) separately. Run these commands from the repository root in PowerShell.

```powershell
python -B tests/AndroidTvLab/lab.py upgrade --previous-apk "C:\Downloads\MiracastAutoConnect-1.2.0.apk"
powershell.exe -NoProfile -File tests/AndroidTvLab/VerifyPackets.ps1 -Directory artifacts/tv-lab/upgrade
```

The first command verifies the old file hash and boots a disposable TV. It sets up F5 on 1.2.0, grants Accessibility through TV Settings and upgrades in place. It checks that an unpaired shortcut stays inactive, pairs it, closes the emulator and cold boots the same guest. It presses F5 before any new configuration. It then tests capture with no input, mixed keys and repeated presses, changes the binding and checks that a rejected configuration leaves the previous binding intact. The temporary TV is removed at the end of the run.

The second command passes the four captured bursts to the production Windows PowerShell validator. It uses the recorded packet time to make replay, expiry and wrong-key checks repeatable. This step never starts a Windows listener or requests projection. The public test key works only with this lab fixture. Results are in `artifacts/tv-lab/upgrade`.

## Results

- `artifacts/tv-lab/run.log` records live progress for the console-free launcher.
- `artifacts/tv-lab/results.json` contains the last completed run, timestamp, APK hash, individual assertions and any error. Check the timestamp before relying on a previous result.
- `artifacts/tv-lab/receiver.png` shows the test activity. `packets.txt` and `companion.log` contain the guest UDP observations and the companion's logcat output.
- `.local/tv-lab/emulator.log` and `adb.log` are local diagnostics.

## Isolation

The AVD name is `Miracast_DEV_TV36`. The process checks for free TCP ports 15041, 5672 and 5673 and refuses to reuse a running server or guest. A dedicated ADB server, private ADB keys and explicit `emulator-5672` targeting isolate the test from the default desktop ADB server. Both Android properties and the console must confirm the expected virtual device. This port pair is intentionally outside the default emulator scan range. The private server includes it in its own local scan.

The fixture uses 127.0.0.1 **inside Android**. It verifies three identical HMAC packets on 48761 and fails if anything arrives on legacy port 7250. ADB transports the observations back to Windows. No UDP test socket is bound on the PC. Never substitute a LAN address, the host alias 10.0.2.2 or a physical TV serial. The fixture signer and the emulator data stay under `.local/tv-lab`. Keep that directory out of version control.

## Coverage

The WPF test constructs the real views in memory and calls the wizard handlers. It uses the known AVD endpoint, verifies an installed companion and an already enabled accessibility service, and exercises the production ADB, capture, parser, settings sync and launch code. It waits for Ready and uses Android's [uinput test device](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/main/cmds/uinput/README.md) to generate key down and up events. Ordinary shell key injection moved the launcher selection without reaching the accessibility key filter on the tested image.

The persistent and upgrade tests install the companion through Python. Clean setup installs it from the wizard. All three tests drive WPF button events in memory. LAN discovery, wireless pairing, Windows dialogs, firewall prompts, sign-in, listener and Windows wireless display operations are skipped or simulated. The guest receiver is a launch target. Real streaming, reconnection, OEM key handling, Windows DPI and tray behavior still require separate testing.

## Local prerequisites

The lab was tested with Android Emulator 36.5.11 with WHPX, JDK 17, Android SDK Platform-Tools, Build-Tools 36.0.0, platform 36.1 and the local .NET 8 SDK. The script locates the SDK from adb.exe on PATH or the process variable TV_LAB_SDK. It uses the signed APK at `src/MiracastAutoConnect.Desktop/companion/MiracastAutoConnect.apk`.

Extract the official Android TV x86_64 image for API 36 revision 4 into `.local/tv-lab/sdk/system-images/android-36/android-tv/x86_64`. The Google repository's SHA-1 for the ZIP is `76ce3bce72a6834949ec880de38c3890f9b5fa11`. The AVD stores data under `.local/tv-lab/avd`. Cold boots preserve installed apps and permissions. Do not wipe this directory during ordinary runs.

For maintenance, `python -B tests/AndroidTvLab/lab.py hold` boots the guest for up to 30 minutes. From the same checkout, `python -B tests/AndroidTvLab/lab.py stop` signals only that maintenance session. On a replacement AVD, enable Miracast AutoConnect in the **guest's** Accessibility settings once. The suite deliberately fails when the permission is missing. It never writes accessibility settings on a physical device.
