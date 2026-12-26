<p align="center"><img src="src/ESP32Hub.Manager/Assets/ESP32Hub.png" width="150" alt="Nexus logo"></p>

# ESP32 Hub Nexus

A modular ESP32-to-Windows hardware automation and management platform: an existing Windows service, WPF manager, per-user agent, firmware and isolated simulator.

![Version](https://img.shields.io/badge/version-1.0.6-blue)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D4)
![Stack](https://img.shields.io/badge/.NET-10-512BD4)

## Publication status

This is the recovered v1.0.6 source tree, not a newly reconstructed implementation. This public copy excludes packaged executables, private logs and local configuration. Network names, card identifiers and simulator payloads in test fixtures were replaced with synthetic examples. No new clean build or physical hardware test is claimed.

## Components

| Component | Purpose |
|---|---|
| Windows Service | Owns the hardware connection and manages transports |
| WPF Manager | Status, device configuration and diagnostics |
| Agent | Per-user automation |
| Protocol | Shared message models and pin validation |
| ESP32 firmware | Hardware communication |
| Simulator and tests | Hardware-free, isolated development |

## Architecture

```mermaid
flowchart LR
  E[ESP32 peripherals] <--> F[ESP32 firmware]
  F <--> T[USB / Wi-Fi / Bluetooth]
  T <--> S[Windows Hub Service]
  S <--> M[WPF Manager]
  S <--> A[User-session Agent]
  S -. test only .-> X[Simulator]
```

## Requirements

Windows x64 and .NET 10 SDK, PlatformIO for firmware builds, an ESP32 DevKit-compatible board and supported peripherals for hardware operation. Begin with the isolated simulator, not a live sign-in bridge. Review all privileged install and migration scripts before using them.

## Repository map

- `src/` — Windows projects and shared protocol.
- `firmware/` — firmware and PlatformIO configuration.
- `tests/` — protocol, simulator and integration testing.
- `installer/`, `scripts/` — deployment tooling.
- `docs/` — architecture, testing and hardware documentation.
- [ROADMAP.md](ROADMAP.md) — proposed future validation and development.

**Security:** This personal automation project is not a certified Windows authentication product. UID-only identification and unencrypted/unverified network transport are unsuitable for security-sensitive deployments. Keep testing isolated and never use simulated identifiers against a live login service.

## Existing project usage notes

ESP32 Hub Nexus is a complete rebuild of ESP32 Hub Manager. It keeps the existing Windows RFID Login service compatible while replacing the Python UI/service stack with native, self-contained .NET applications and a versioned ESP32 firmware protocol.

## What is included

- **ESP32HubService** — Automatic LocalSystem Windows service. It owns the ESP32 connection before sign-in, fails over across USB, Wi-Fi and Bluetooth, translates RFID events to the existing `127.0.0.1:5050` contract, and writes rotating structured logs.
- **ESP32HubManager** — Native WPF control center with live status, guided device setup, direct Wi-Fi provisioning, RFID text/hex tools, automations and diagnostics.
- **ESP32HubAgent** — Lightweight per-user background automation runner that stays active when Manager is closed.
- **ESP32 Hub firmware v2** — One JSON-lines protocol over USB serial, Wi-Fi TCP and Bluetooth Classic SPP. Devices and Wi-Fi credentials persist in ESP32 NVS.
- **Simulator and protocol tests** — Hardware-free development and regression checking.
- **Installer and migration scripts** — Self-contained Windows deployment, legacy backup/migration, automatic service recovery and a reversible uninstall.

## Fastest setup

1. Run `scripts\Build-Release.ps1` from PowerShell.
2. Open `artifacts\ESP32Hub-Nexus\installer`.
3. Double-click `Install-ESP32Hub.cmd` and accept the Administrator prompt.
4. Upload `firmware\ESP32Hub` once with PlatformIO.
5. Open **ESP32 Hub Manager** from the desktop shortcut.
6. On **Connectivity**, choose USB `AUTO`, then use **Configure ESP32 Wi-Fi**. Future network changes do not require another firmware upload.

The installer preserves the legacy config, leaves `RFIDLoginService` installed, adds the new Hub Service as its startup dependency, and disables only the stale old Hub service entry. It does not modify the source in the `old` folder.

## Development

```powershell
dotnet build .\ESP32Hub.slnx -c Release
dotnet test .\tests\ESP32Hub.Protocol.Tests\ESP32Hub.Protocol.Tests.csproj -c Release
dotnet run --project .\tests\ESP32Hub.Simulator\ESP32Hub.Simulator.csproj
```

Use the isolated simulator settings from [Testing](docs/TESTING.md); never send simulated RFID UIDs through a live login bridge.

## Important security note

MIFARE Classic UIDs are convenient identifiers, but they can be cloned. Keep the existing RFID login only for low-risk use or combine it with another factor. For security-sensitive Windows access, a future reader/card upgrade to DESFire-class mutual authentication is recommended.

See [Architecture](docs/ARCHITECTURE.md), [Legacy audit and recommendations](docs/LEGACY-AUDIT.md), [Hardware wiring](docs/HARDWARE.md), and [Testing](docs/TESTING.md).

