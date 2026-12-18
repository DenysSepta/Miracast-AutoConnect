## Pair the TV with your PC before using the remote

Version 1.3 changes the UDP protocol. Update Windows and Android together. Old plaintext triggers no longer work.

1. Exit the old desktop app from the tray and stop any legacy listener.
2. Download **MiracastAutoConnect-win-x64.zip**, extract the entire folder and open **MiracastAutoConnect.exe**. Keep the same path for automatic profile selection at sign-in. The ZIP includes the signed Android TV APK.
3. For an existing TV, select **Devices → Install or update**, then **Sync to TV**. For a new TV, run Quick Setup. Keep both clocks set automatically.
4. Start the listener under **Projection**. Check **Settings → Startup** if you moved the app.

## Changes since 1.2.0

- Each TV gets its own HMAC-SHA-256 key. Windows rejects unsigned, stale and repeated requests. The TV sends only to the configured PC and port.
- Saved buttons load on startup. A normal EXE launch uses the matching sign-in profile when there is exactly one. Find TVs retries saved ADB addresses.
- Windows sign-in starts saved listeners in the tray. The Windows app now has a multi-size taskbar icon.
- GitHub Actions provides build attestations for the ZIP, APK and EXE. The EXE still has no Authenticode signature.

## Release checks

The public APK passed 54 clean setup checks and 83 upgrade checks on Android TV API 36. We verified in-place installation over v1.2.0, saved shortcuts after a cold boot, authenticated requests and button changes without reinstalling. The Windows validator rejected replayed packets. A test receiver stood in for real Miracast video. Hardware results for 1.3 are still welcome.

The files and SHA-256 hashes are unchanged from the tested preview. The bundled README still labels that build as a preview. See the [current guide](https://github.com/DenysSepta/Miracast-AutoConnect#upgrading-from-12) for upgrade instructions.

Use a trusted private network for ADB setup. The Windows PC and TV must support Miracast. Switching from an APK signed by another key may require a fresh install and Accessibility approval.

[Verify downloads](https://github.com/DenysSepta/Miracast-AutoConnect#verify-downloads) · [Report your hardware results](https://github.com/DenysSepta/Miracast-AutoConnect/issues/new/choose)
