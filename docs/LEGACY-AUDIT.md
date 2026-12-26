# Legacy project audit and recommendations

## Overall assessment

The project idea is strong: one ESP32 becomes a reusable Windows control surface, RFID gateway and automation hub. The old project already proved the most valuable concepts—central serial ownership, profiles, multi-action rules, RFID block tools and a localhost login bridge. The main weakness was not the idea; it was that several generations of UI, boot wrappers and packaged Python outputs accumulated around one serial-only protocol.

The audited `old` folder contains 74 files in 8 subfolders (about 102 MB). Only 22 are editable source/configuration or setup text; most of the footprint is duplicated PyInstaller/MSIX build output, caches, archives and manifests. The rebuild leaves all of it untouched.

## What was good and preserved

- The localhost `127.0.0.1:5050` separation between Hub ownership and consumers.
- `GET_STATUS`, device list, RFID status and `DATA|device|RFID_UID|UID` compatibility.
- Device profiles, rule cooldowns, multi-action automations and a user-session Agent.
- Normal text plus raw hex RFID block operations.
- A background component intended to own serial independently of the UI.
- Reconnect behavior and an event/activity view.

## Problems found

| Legacy area | Effect | Rebuild response |
|---|---|---|
| Several Tk/PySide Manager variants and packaged copies | UI fixes diverged; deployment became large and hard to reason about | One native WPF Manager and one release pipeline |
| Python runtime, PyInstaller and UI dependency chain | Slow startup, large bundles, antivirus friction, inconsistent styling | Self-contained compiled .NET 10 applications |
| Hard localhost/serial assumptions and one active COM path | No wireless operation; COM locks caused repeated access-denied failures | USB/Wi-Fi/Bluetooth transports under one owner with failover |
| Startup task plus old service experiments | Service entry could point at a missing executable; boot ordering was unclear | Real automatic LocalSystem service with recovery policy and explicit login-service dependency |
| UI-side command strings without request IDs | Delayed replies could be attributed to the wrong operation | Versioned JSON-lines protocol with IDs and typed errors |
| Static/stale profile filtering | A device could exist on firmware but disappear from the Manager list | Firmware snapshot is authoritative; case-insensitive identity |
| RC522 halted-card behavior | Repeated reads/writes failed unless the card was physically removed | `PICC_WakeupA` precedes selection; operations end cleanly |
| RFID payload ambiguity | Text and hex workflows could be confused; MIFARE blocks require exactly 16 bytes | Separate Text/Raw modes, UTF-8 byte count, protected blocks and write verification |
| Sparse flat logging | It was difficult to identify component, operation and exception cause | Rotating JSONL with event IDs, correlation IDs, stacks, endpoint/retry details and secret redaction |
| Wi-Fi tied to firmware source | Network changes would require re-uploading firmware | Manager provisions SSID/password/hostname and ESP32 persists them in NVS |

## Recommended next improvements

The current rebuild implements the approved scope. These are the best next investments:

1. **Stronger credential technology.** RC522/MIFARE Classic UID-based login is cloneable. For higher security, use PN532 or another reader with DESFire EV2/EV3 and challenge-response, or require a second factor.
2. **Authenticated wireless pairing.** Add a one-time USB pairing secret, message authentication and encrypted Wi-Fi transport before using an untrusted LAN.
3. **Signed OTA firmware.** Add A/B updates, signature verification and automatic rollback. Keep USB recovery available.
4. **Multiple Hub support.** The v2 protocol has a device ID, but the Windows service intentionally manages one active Hub. A future registry can route multiple physical hubs.
5. **Board-specific pin profiles.** The current safety rules target classic ESP32 DevKit. Add explicit board manifests before supporting C3/S3, Ethernet or battery boards.
6. **Hardware watchdog and power telemetry.** Record reset reasons, brownouts, heap health, Wi-Fi reconnect counts and task watchdog events.
7. **Installer signing.** Sign the executables, PowerShell installer and firmware package for production distribution.

## Validation boundary

The Windows projects and protocol tests can be verified without hardware. Firmware compilation requires PlatformIO, and final USB/Wi-Fi/Bluetooth, RC522 card, pre-sign-in login and boot-recovery behavior must be tested on the actual ESP32 and Windows machine before production use.
