# Testing

## Automated protocol tests

```powershell
dotnet test .\tests\ESP32Hub.Protocol.Tests\ESP32Hub.Protocol.Tests.csproj -c Release
```

Coverage includes legacy RFID translation, UID normalization, correlated firmware decoding, wire-size limits, output/ADC pin safety, duplicate GPIO use and editing behavior.

## Isolated simulator

The simulator listens on `127.0.0.1:5062`. Use a separate data directory and legacy port so a synthetic UID cannot reach the installed login backend:

```powershell
$env:ESP32HUB_DATA_DIR = "$PWD\artifacts\integration-data"
New-Item -ItemType Directory -Force $env:ESP32HUB_DATA_DIR
Copy-Item .\tests\integration\hub_service_v2.json $env:ESP32HUB_DATA_DIR

dotnet run --project .\tests\ESP32Hub.Simulator\ESP32Hub.Simulator.csproj
dotnet run --project .\src\ESP32Hub.Service\ESP32Hub.Service.csproj
dotnet run --project .\src\ESP32Hub.Manager\ESP32Hub.Manager.csproj
```

The test configuration uses `legacyPort: 15050`, not the production port 5050.

## Required hardware acceptance

Before using RFID login:

1. Reboot Windows and verify `ESP32HubService` is Running before interactive sign-in.
2. Unplug/replug USB and confirm recovery without restarting Manager.
3. Change ESP32 Wi-Fi from Manager, reboot ESP32, and confirm the new SSID persists.
4. Disable USB and verify Wi-Fi; then disable Wi-Fi and verify the paired Bluetooth SPP COM.
5. Repeatedly hold one card on RC522; confirm scans and read/write work without removing the card between operations.
6. Write Text mode to block 4, read it back, and verify exact UTF-8 content.
7. Confirm blocks 0, 3, 7 and other trailer blocks cannot be written.
8. Stop the Hub Service and verify the configured Windows recovery actions restart it.
9. Inspect `%ProgramData%\ESP32Hub\Logs`; verify error rows contain component/event/correlation detail and no Wi-Fi password.
10. Test both an authorized and unauthorized card. Because UID cards can be cloned, do not treat this as high-assurance authentication.
