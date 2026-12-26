# Architecture

## Process model

```mermaid
flowchart LR
    ESP["ESP32 firmware v2"] -->|"USB serial"| SVC["ESP32HubService<br/>LocalSystem, Automatic"]
    ESP -->|"Wi-Fi TCP :5052"| SVC
    ESP -->|"Bluetooth SPP COM"| SVC
    SVC -->|"read-only legacy TCP<br/>127.0.0.1:5050"| LOGIN["Existing RFIDLoginService"]
    MAN["WPF Hub Manager"] <-->|"ACL-protected named pipe"| SVC
    AGENT["Per-user Automation Agent"] <-->|"ACL-protected named pipe"| SVC
    SVC --> LOG["ProgramData JSONL logs"]
    MAN --> AUTO["LocalAppData automations.json"]
    AGENT --> AUTO
```

The service is the only Windows process that owns a USB/Bluetooth COM port or Wi-Fi socket. This prevents the legacy “COM access denied” race where Manager, login backend and automation process compete for the same serial handle.

## Boot and sign-in sequence

1. Service Control Manager starts `ESP32HubService` as **Automatic / LocalSystem** during Windows boot.
2. The Hub Service loads configuration, starts the legacy localhost bridge, and begins transport discovery.
3. The service tries USB, Wi-Fi, then Bluetooth and continuously fails over if the active path is lost.
4. `RFIDLoginService` starts after the Hub Service because the installer adds a service dependency.
5. The legacy login backend connects to `127.0.0.1:5050`, sends `GET_STATUS`, and receives `DATA|device|RFID_UID|UID`.
6. After an interactive user signs in, `ESP32HubAgent` starts from the per-user Run key. User-facing Windows actions must run in this session; a LocalSystem service cannot safely interact with the desktop.

## Compatibility boundary

The old login bridge is intentionally narrow:

- Binds only to IPv4 loopback.
- Accepts read-only status/ping messages.
- Broadcasts the established `DATA|...|RFID_UID|...` format.
- Rejects configuration, write and raw serial commands.

Manager and Agent use `ESP32Hub.Control.v2`, a named pipe restricted to LocalSystem, Administrators and authenticated local users. Firmware commands use correlated IDs and structured errors.

## Hybrid transport behavior

Default priority is:

1. USB serial (`AUTO` probes available ports)
2. Wi-Fi (`esp32-hub.local:5052`)
3. Bluetooth Classic SPP (paired Windows COM port)

Only one transport is active. Disconnects cause bounded reconnect attempts and the next transport is tried. USB or Wi-Fi should be primary for pre-sign-in reliability; Windows may not expose a paired Bluetooth SPP port early enough on every machine.

Bluetooth Classic is available on the original ESP32. ESP32-C3/S3 boards do not provide Classic SPP; supporting those boards requires a BLE GATT transport implementation.

## Data and secrets

- Service config and logs: `%ProgramData%\ESP32Hub`
- User automations and Agent logs: `%LocalAppData%\ESP32Hub`
- ESP32 device and Wi-Fi config: Preferences/NVS namespace `hub-nexus`
- Wi-Fi passwords are accepted by Manager, passed through the local pipe, redacted from service logs, stored in ESP32 NVS, and never returned to Manager.
- Log files rotate by day and size, retain 21 days by default, and include component, event ID, correlation ID, exception type/message/stack and redacted properties.

Plain TCP on the trusted LAN is used for ESP32 compatibility and low resource cost. The Wi-Fi listener should not be exposed outside the local network. A pairing token and encrypted channel are recommended before using the system on an untrusted network.

## Efficiency decisions

- Analog sources use an exponential moving average, threshold and minimum emit interval.
- Buttons and digital sensors use state-change debounce.
- LEDs and buzzers run non-blocking effects; device sampling continues.
- Service logging uses a bounded channel so disk stalls cannot block RFID events.
- Named-pipe and firmware requests have correlation IDs and bounded timeouts.
- Firmware lines are capped at 16 KB, service clients and log memory are bounded, and reconnect delay is configurable.
- Device names are case-insensitive and live firmware snapshots are authoritative, avoiding the old stale-profile filtering bug.
