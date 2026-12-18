# How the TV asks Windows to connect

Version 1.3 introduces authenticated, one-way UDP requests. They ask Windows to connect to a display already selected on the PC. The request carries no screen data, device name, shell command or pairing key. Windows handles Miracast separately.

## Pairing

1. Windows generates a random 32-byte key for each saved TV. It encrypts the key with Windows DPAPI for the current user and stores it in `pairing-<id>.bin` beside the profile settings.
2. **Sync to TV** sends the key, PC IPv4 address, port and buttons over the authorized ADB connection. The desktop pipes the configuration to ADB over stdin. The explicit Android receiver requires `android.permission.DUMP` and stores settings in private preferences with app backup disabled.
3. Android returns result 43 after committing the configuration. An old companion cannot acknowledge this operation. Update both apps and sync again after moving to another PC or Windows account.

Use a trusted private network. Prefer paired wireless debugging or USB where available. Legacy TCP ADB can expose the key to anyone monitoring setup traffic. Disable debugging after setup. Never share ADB traces, pairing files or app data. To replace a compromised key, remove the TV profile, create a new one and sync it. Stop any previous listener first.

## Wire format

Each press sends three identical ASCII datagrams 100 ms apart to the configured PC port (default 8888). There is no broadcast fallback or extra packet on port 7250.

```text
MAC1|<seconds>|<nonce>|<tag>
```

- **seconds** is the UTC Unix time in seconds, 10 decimal digits.
- **nonce** is 16 random bytes encoded as 32 lowercase hex characters.
- **tag** is HMAC-SHA-256 of the first 48 bytes, from MAC1 through the nonce, using the decoded 32-byte key. It is encoded as 64 lowercase hex characters. The complete datagram is 113 bytes without a newline.

Windows checks the format, accepts up to 60 seconds of clock skew and checks all 32 tag bytes. It records accepted nonces beside the listener log until the packet expires, including across listener restarts. A full cache rejects further requests until entries expire. Old plaintext commands, malformed packets, failed authentication and duplicates cannot start projection.

The MAC authenticates the request contents. It does not encrypt traffic or prevent network disruption. A device with access to the key can trigger the configured display. Keep the firewall rule on the private local subnet.

See the shared test vector in [Kotlin](../android-companion/app/src/test/java/io/github/denyssepta/miracastautoconnect/TriggerTest.kt) and [Windows PowerShell](../tests/MiracastAutoConnect.TriggerSmoke.ps1).
