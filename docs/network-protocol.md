# Local network protocol

The TV companion asks its installed receiver to open, then sends a short burst of UDP packets to the configured PC address. The Windows listener accepts either of the following payloads with or without the address suffix.

| Message | Example |
| --- | --- |
| Miracast trigger | `MS-MICE_CONNECT_REQ:192.0.2.10:7250` |
| Compatibility trigger | `CONNECT_MIRACAST:192.0.2.10:7250` |

The listener uses Windows display discovery and the saved display name. The address and port in the packet body are metadata. No command from the packet is executed. The Android companion can be configured from the Windows app without recompiling it.

## Ports

- **UDP 8888** is the default trigger port. Each configured PC listener needs a unique port. When configured for a PC IP address, the companion sends to its saved port and UDP 7250 for compatibility.
- **Broadcast fallback** sends to UDP 8888 and 7250 using limited and subnet broadcasts if no usable PC target is configured. Guest Wi-Fi isolation and network boundaries can block these packets.
- **TCP 7236** is a local Windows session signal. An established connection on this port alone cannot identify the TV or verify a visible picture.

## Trust boundary

The trigger has no authentication. Device and socket checks for fast reconnect reduce the risk of changing an unrelated display. They do not authenticate the sender. A device on the local network could request projection. Use a trusted private network and keep the firewall limited to the local subnet. Never forward these ports to the internet.

ADB is used for installation, configuration and diagnostics. The companion configuration receiver requires Android’s DUMP permission. During button capture the service temporarily logs key information and suppresses connection triggers. Only approve trusted ADB clients. Turn debugging off between configuration changes if desired.
