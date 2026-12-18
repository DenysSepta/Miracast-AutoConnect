# Miracast AutoConnect

**Mirror your Windows desktop on Android TV with one press of your TV remote.** Set up a spare button once. Each time you press it, the TV opens its Miracast receiver and Windows connects to your saved display.

**[Download v1.3.0 for Windows x64](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.3.0/MiracastAutoConnect-win-x64.zip)** · [Setup instructions](#quick-start) · [Compatibility](#before-you-start) · [Website](https://denyssepta.github.io/Miracast-AutoConnect/)

The ZIP includes the TV app and both Windows scripts. The Windows EXE is unsigned. [Verify downloads](#verify-downloads) before running it.

## Quick Setup

![Quick Setup in Miracast AutoConnect on Windows, from connecting the TV and assigning a remote button to selecting the wireless display and saving startup preferences](docs/assets/quick-setup.gif)

[View a still screenshot](docs/assets/quick-setup.png) · [Release notes](https://github.com/DenysSepta/Miracast-AutoConnect/releases/tag/v1.3.0) · [Upgrading from 1.2](#upgrading-from-12)

## Before you start

- Open the TV’s Miracast receiver, press **Win + K** on your PC and select the TV. Check that your desktop appears, then disconnect. Both devices need Miracast. Chromecast alone won’t work.
- Use Windows 10 version 1809 or later or Windows 11 on x64, Windows PowerShell 5.1 and a compatible Wi-Fi adapter and graphics driver. Leave Wi-Fi on.
- Use Android TV or Google TV running Android 6 or later. Setup requires ADB debugging and button shortcuts need Android Accessibility. Some TV manufacturers reserve specific keys.
- Use a trusted private network. Keep the PC and TV clocks set automatically. Enable debugging only for setup and changes.

## Quick start

1. Extract the **entire ZIP** to a permanent folder. Open `MiracastAutoConnect.exe`. Quick Setup starts automatically if there are no saved TVs.
2. Check the bundled APK. The wizard can download Android Platform Tools from Google. Enable debugging on the TV, pair or connect, and approve your PC.
3. Install the TV app. Enable **Miracast AutoConnect** under Accessibility on the TV. Return to the wizard to verify access.
4. Click **Start capture**, wait for **Ready** and press a spare remote button once. Choose your TV’s Miracast app, or open it on the TV and click **Detect open app**. Check the PC address under **Network settings**, then click **Save to TV**.
5. Click **Open receiver**, then **Find displays**. Select the exact name shown on the TV and click **Use selected display**. Click **Start listening** and review the firewall prompt for your private subnet.
6. Choose whether to start listeners at sign-in and click **Save preferences**. Press the mapped button and check for your desktop on the TV.

Use **Quick setup** again to add a TV. Give each TV a separate UDP port. Change buttons under **Devices → Sync to TV** without reinstalling. You can disable debugging between changes.

## Upgrading from 1.2

Update both apps and use **Sync to TV** once. Version 1.3 rejects the old unauthenticated UDP messages.

1. Exit the old app from the tray. Stop any legacy scheduled listener.
2. Extract **all** files from the ZIP. Keep the existing installation path if you use startup at sign-in. The EXE, scripts and companion APK need to come from the same release.
3. Open **Devices**, select the saved TV, choose **Install or update**, then **Sync to TV**. The first sync pairs this TV with your PC. Your existing button assignments stay in the Windows profile.
4. Check **Projection** and restart the listener. If you moved the app, check **Settings → Startup** and re-enable startup from the new folder.

**Named profiles.** If the new folder opens a different set of buttons, exit first. Launch `MiracastAutoConnect.exe --profile <name>` with your existing profile name. The automatic match uses the exact executable path registered at sign-in. Profiles live in `%LOCALAPPDATA%\DenysSepta\MiracastAutoConnect`. Use `--default` to open the default profile explicitly.

**APK signatures.** The public v1.2.0 and v1.3.0 APKs share a signing certificate. A debug APK can have a different signer. If Android refuses an update, record your settings before removing the old companion. Uninstalling it clears its data and requires Accessibility approval again. Leave your TV’s Miracast receiver installed.

## Daily use

- **Settings → Startup** controls saved listeners at Windows sign-in and on manual launch separately. At sign-in, the app starts in the tray.
- **Projection** shows the selected target. To try experimental fast reconnect, stop the listener, select **Try fast reconnect for this TV**, then start it again. The default reconnect waits for Windows to release the previous session.
- Notifications show connection progress. Windows can hide banners during screen duplication. Confirm the picture on the TV.

## Tested

| Environment | What was verified |
| --- | --- |
| Real hardware, earlier builds | Xiaomi TV A 65 (2025), Windows 11 Home build 26300, Realtek RTL8852BE. The remote triggered desktop mirroring. The Windows listener worked after reboot. The TV service recovered after a TV restart in development testing. [Original hardware report](https://github.com/DenysSepta/Miracast-AutoConnect/blob/716fe3c/README.md). |
| Android TV API 36 emulator, [54 clean setup checks](docs/emulator-v1.3.0.json) | Quick Setup used real ADB to install the public v1.3.0 APK, verified Accessibility, captured a virtual F5, saved the settings and opened a test receiver. |
| Android TV API 36 emulator, [83 upgrade checks](docs/emulator-upgrade-v1.3.0.json) | Installed v1.3.0 over v1.2.0, confirmed that the shortcut stayed inactive until sync, cold booted the TV, used the saved shortcut and changed buttons without reinstalling. The guest verified HMAC and the destination port. |
| Windows offline checks | 303 checks passed. The Windows validator also accepted four distinct requests recorded on the emulator, rejected eight duplicates and rejected stale and wrong-key packets. |

Both emulator reports include the [published APK hash](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.3.0/SHA256SUMS.txt). The wizard ran in memory. The lab simulated sign-in, listener startup and display selection. It did not stream video, operate a physical remote or exercise real Miracast reconnection. [Run these tests](tests/AndroidTvLab/README.md).

**Version 1.3.0 still needs a hardware retest.** [Share results](https://github.com/DenysSepta/Miracast-AutoConnect/issues/new/choose) with your TV model, Windows build and adapter.

## Verify downloads

[Standalone TV APK](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.3.0/MiracastAutoConnect.apk) · [SHA256SUMS](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.3.0/SHA256SUMS.txt)

The **APK signing certificate SHA-256** is

```text
9655CF5AB57CA6ECFFBD2C5E83851EFFFBE60902E2A98B2C1A9724A43E45D96B
```

Compare it with `apksigner verify --print-certs MiracastAutoConnect.apk`. File checksums change between releases. Check [SHA256SUMS.txt](https://github.com/DenysSepta/Miracast-AutoConnect/releases/download/v1.3.0/SHA256SUMS.txt) and the [archive contents](docs/build.md#check-downloaded-assets).

Starting with 1.3, use a current GitHub CLI to verify the build provenance of the ZIP, standalone APK and extracted executable. The EXE has no Windows Authenticode signature.

```powershell
gh attestation verify MiracastAutoConnect-win-x64.zip -R DenysSepta/Miracast-AutoConnect
gh attestation verify MiracastAutoConnect.apk -R DenysSepta/Miracast-AutoConnect
gh attestation verify .\MiracastAutoConnect\MiracastAutoConnect.exe -R DenysSepta/Miracast-AutoConnect
```

Verified with GitHub CLI 2.108.0. If an older CLI reports an unsupported Sigstore key type, update the CLI and retry.

## Troubleshooting

| Symptom | First check |
| --- | --- |
| TV missing after restart | Use **Find TVs** to retry saved ADB addresses. Check the TV’s IP, debugging port and authorization prompt. |
| No button captured | Check Accessibility, wait for Ready and try another key. |
| Port busy | Stop a duplicate listener or an old scheduled task. |
| Button does nothing | Update both apps, check the clocks, PC address and firewall, then use **Sync to TV**. |
| Trigger received, no picture | Check the selected display with Win + K. Leave the receiver open while Windows releases any earlier session. |

[Windows setup](docs/windows-setup.md) · [Build and test](docs/build.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE)

## Privacy and security

Each TV has its own HMAC-SHA-256 key. Windows rejects unsigned, repeated and expired projection requests. Keep the firewall limited to the private subnet. Legacy TCP ADB can expose the key during setup. Do not forward ports to the internet. Android Accessibility sees key events. During capture, key metadata appears briefly in the TV log. Review diagnostics before sharing.

[Protocol and key storage](docs/network-protocol.md) · [Security policy](SECURITY.md) · [Maintainer](https://github.com/DenysSepta)
