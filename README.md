# Miracast AutoConnect

**Press a TV remote button to mirror your Windows desktop.** The Android TV companion opens your TV’s Miracast receiver and asks the Windows app to connect. The PC can stay in the tray. You can leave Win + K closed.

[**Download for Windows x64**](https://github.com/DenysSepta/Miracast-AutoConnect/releases/latest/download/MiracastAutoConnect-win-x64.zip) · [Android TV APK](https://github.com/DenysSepta/Miracast-AutoConnect/releases/latest/download/MiracastAutoConnect.apk) · [Checksums](https://github.com/DenysSepta/Miracast-AutoConnect/releases/latest/download/SHA256SUMS.txt) · [Website](https://denyssepta.github.io/Miracast-AutoConnect/) · [Release notes](https://github.com/DenysSepta/Miracast-AutoConnect/releases/latest)

The portable Windows ZIP includes the desktop executable, both PowerShell scripts and the signed APK. Download the APK separately only for manual installation. The EXE is unsigned. [Verify the archive](docs/build.md#check-downloaded-assets) before running it.

![Quick Setup in Windows showing the remote button step](docs/assets/quick-setup.png)

## Before you start

- **PC** — Windows 10 version 1809 or later or Windows 11, x64, Windows PowerShell 5.1, a Miracast-capable Wi-Fi adapter and graphics driver. Keep Wi-Fi enabled.
- **TV** — Android TV or Google TV with a working Miracast receiver. The APK targets devices running Android 6.0 or later. Available features depend on firmware. Chromecast support alone is insufficient.
- **Network** — use a trusted private network. The PC and TV need to reach each other for setup and local triggers. No service account is required.
- **Check compatibility first** — open the TV’s wireless display receiver and try connecting manually from Win + K. If Windows cannot mirror to the TV, resolve that first.

## Quick start

1. Extract the **whole ZIP** into a permanent folder. Open `MiracastAutoConnect.exe`. Quick Setup starts on first use. You can skip it or reopen it to add another TV.
2. Check the included APK and Android Platform Tools. The wizard can download ADB from Google. On the TV, enable developer options and debugging, then connect or pair the PC. Approve only the PC you recognize.
3. Install the TV companion from the wizard. For remote shortcuts, enable **Miracast AutoConnect** under Android Accessibility and let the wizard verify it.
4. Choose a spare button. Start capture, wait for **Ready**, press once and sync the mapping. You can change shortcuts later without reinstalling. Some manufacturer keys never reach Android Accessibility.
5. Select the TV’s receiver app. Open its waiting screen, search for displays, and confirm the exact Windows display name. Choose the PC address reachable from the TV.
6. Start the listener. If prompted, review the private-network firewall rule. Choose whether to launch at Windows sign-in, then press the mapped button and check the TV for your desktop.

At Windows sign-in, AutoConnect can start saved listeners in the tray. The separate manual launch setting controls whether listeners start when you open the app yourself. Both options are in **Settings → Startup**. For background startup, approve any required firewall rules from **Projection** first.

You can also open the configured companion from the TV launcher. ADB is used for setup and changes. You can turn debugging off between changes. Keep the Windows app running in the tray for button requests.

## What happens when you press the button

The TV sends a short local UDP request. The listener calls the Windows projection API for the selected receiver. Notifications show discovery, connection, confirmation and session detection. A previous session adds a disconnection step. Windows may hide banners while duplicating your screen. Check the TV for the actual picture.

Each TV has a saved profile and a separate listener port. Windows handles one projection at a time. **Fast reconnect** is experimental and off by default. In **Projection**, stop the listener, select **Try fast reconnect for this TV**, then start it again. It attempts targeted release only when the previous session and TV identity can be checked. Otherwise it waits or stops safely.

## Upgrading

- **Old PowerShell listener** — stop its scheduled task before starting a desktop listener on the same port. Check its trigger at sign-in to avoid conflicts after reboot. See [Windows setup](docs/windows-setup.md).
- **Older or self-built APK** — Android requires a compatible signing certificate for in-place updates. If the signer differs, record your settings first. Removing the old companion erases its data and requires setup and Accessibility approval again. Do not remove the TV’s receiver.
- **Desktop updates** — exit from the tray, extract the new package into its own folder and review the sign-in entry if the path changed. Profiles live under `%LOCALAPPDATA%\DenysSepta\MiracastAutoConnect`.

## Troubleshooting

| Symptom | First check |
| --- | --- |
| TV missing in setup | Choose **Find TVs** to retry saved ADB addresses after a reboot. If the address changed, check the TV’s current IP, debugging port and pairing prompt. |
| No button captured | Check Accessibility, wait for Ready and try a spare key. Some system and OEM keys are reserved. |
| Port busy | Check for a second listener or legacy task. Each saved TV needs its own UDP port. |
| Trigger received, no picture | Keep the receiver open, confirm the exact display in Projection and check manual Win + K. |
| Reconnect waits | Windows may need up to a minute to release the old session. Leave the receiver open. |

## Privacy and security

The local trigger is unauthenticated. A device on the network may request projection of your desktop. Keep the firewall limited to the private subnet, avoid shared networks and never expose the ports to the internet. Android Accessibility can observe remote key events. During capture, key metadata is written to the TV log for a limited time. Review diagnostics before sharing. [Network protocol](docs/network-protocol.md) · [Security policy](SECURITY.md)

## Development

- [Build, test and package](docs/build.md) · [Android TV emulator lab](tests/AndroidTvLab/README.md)
- [Windows desktop](src/MiracastAutoConnect.Desktop) · [TV companion](android-companion) · [Windows scripts](scripts/windows)
- [Contributing](CONTRIBUTING.md) · [Report a bug](https://github.com/DenysSepta/Miracast-AutoConnect/issues/new/choose) · [MIT license](LICENSE)

Maintained by [Denys Septa](https://github.com/DenysSepta).
