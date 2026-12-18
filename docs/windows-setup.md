# Windows setup and troubleshooting

First open the TV’s Miracast receiver and connect manually with **Win + K**. If that works, follow [Quick start](../README.md#quick-start).

## Start the listener

1. In **Devices**, choose the TV and select **Sync to TV**. Version 1.3 needs a separate key for each TV. Update the APK first if you used 1.2.
2. In **Projection**, choose the exact wireless display name. Start the listener and review the firewall prompt. Allow its UDP port only on the private local subnet.
3. In **Settings → Startup**, enable listeners at sign-in to start in the tray. Check the startup entry again after moving the app folder.

Stop any older scheduled task called `MiracastAutoConnect` in Task Scheduler and disable its sign-in trigger before switching. The desktop now supplies the pairing key. The standalone `-Install` mode is retired.

## Check display discovery

Run this from the source checkout or extracted ZIP in your Windows desktop session. Replace YOUR TV NAME with the exact Windows display name.

```powershell
powershell.exe -NoProfile -File ".\scripts\windows\miracast_connect.ps1" -Diag -TargetDeviceName "YOUR TV NAME"
```

To request a real projection, replace `-Diag` with `-TestNow`. This can show your desktop on the TV. Verify the picture on the TV.

## If the shortcut stops working

- Check that both apps use the same release. Set both clocks automatically and sync again after PC address or port changes.
- Check Accessibility on the TV. ADB can be off between configuration changes.
- Check for a second listener using the port. Each TV needs its own UDP port.
- Keep the receiver open while Windows releases an earlier session. Some TVs leave the local network during projection.
- Look in the profile’s `logs` directory. The listener ignores unverified packets without displaying a connection notification.

[Pairing and UDP protocol](network-protocol.md)
