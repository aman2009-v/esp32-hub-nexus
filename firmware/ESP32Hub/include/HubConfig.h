#pragma once

#include <Arduino.h>

namespace HubConfig {
constexpr uint32_t SerialBaud = 115200;
constexpr uint16_t WifiPort = 5052;
constexpr size_t MaxDevices = 24;
constexpr size_t MaxLineLength = 16384;
constexpr uint32_t WifiConnectTimeoutMs = 10000;
constexpr uint32_t ButtonDebounceMs = 35;
constexpr uint32_t AnalogSampleMs = 25;
constexpr uint32_t AnalogEmitMs = 90;
constexpr int AnalogChangeThreshold = 14;
constexpr uint32_t RfidRepeatMs = 1200;
constexpr uint32_t RfidPollMs = 60;
constexpr char BluetoothName[] = "ESP32-Hub";
constexpr char DefaultHostname[] = "esp32-hub";
}
