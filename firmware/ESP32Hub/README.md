# ESP32 Hub Nexus firmware

This firmware targets the classic ESP32 DevKit and exposes the same protocol over:

- USB serial at 115200 baud
- Wi-Fi TCP at port 5052 with mDNS name `esp32-hub.local`
- Bluetooth Classic SPP as `ESP32-Hub`

Wi-Fi credentials and device definitions are stored in ESP32 Preferences/NVS. The Manager can therefore change the network without rebuilding or uploading firmware.

## Build and upload

1. Install Visual Studio Code and the PlatformIO extension.
2. Open this `ESP32Hub` folder.
3. Connect the ESP32 by USB.
4. Use **PlatformIO: Upload**.
5. Open the Hub Manager, choose **Connectivity**, and save the ESP32 Wi-Fi network.

The included `platformio.ini` pins the ESP32 platform and the two external libraries. RC522 uses the common MIFARE default key (`FF FF FF FF FF FF`); sector trailer and manufacturer blocks are protected.

The three-transport build uses the `huge_app.csv` partition layout on a 4 MB module because Wi-Fi plus Bluetooth Classic exceeds the default 1.25 MB application slot. This layout intentionally does not reserve an OTA application slot; use USB for firmware updates until signed A/B OTA support is added.
