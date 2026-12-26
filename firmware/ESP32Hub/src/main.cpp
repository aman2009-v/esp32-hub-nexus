#include <Arduino.h>
#include <ArduinoJson.h>
#include <BluetoothSerial.h>
#include <ESPmDNS.h>
#include <MFRC522.h>
#include <Preferences.h>
#include <SPI.h>
#include <WiFi.h>

#include "../include/HubConfig.h"

#ifndef HUB_FIRMWARE_VERSION
#define HUB_FIRMWARE_VERSION "2.0.2"
#endif

struct HubDevice {
  String id;
  String name;
  String type;
  int pins[5] = {-1, -1, -1, -1, -1};
  uint8_t pinCount = 0;
  bool enabled = true;
  int stableValue = 0;
  int lastRaw = 0;
  float filteredValue = 0;
  uint32_t lastChangeAt = 0;
  uint32_t lastSampleAt = 0;
  uint32_t lastEmitAt = 0;
  bool outputState = false;
  uint32_t effectUntil = 0;
  uint32_t nextEffectAt = 0;
  uint16_t effectInterval = 0;
};

Preferences preferences;
BluetoothSerial bluetooth;
WiFiServer wifiServer(HubConfig::WifiPort);
WiFiClient wifiClient;

HubDevice devices[HubConfig::MaxDevices];
size_t deviceCount = 0;
MFRC522* rfid = nullptr;
int rfidDeviceIndex = -1;
bool rfidReady = false;
uint32_t lastRfidHealthAt = 0;
String lastRfidUid;
uint32_t lastRfidAt = 0;
uint32_t lastRfidPollAt = 0;

String serialBuffer;
String bluetoothBuffer;
String wifiBuffer;
bool wifiRestartPending = false;
uint32_t wifiRestartAt = 0;
bool mdnsStarted = false;

String storedSsid;
String storedPassword;
String storedHostname = HubConfig::DefaultHostname;

void sendStateSnapshots();
void configureAllDevices();
void handleLine(const String& line, Stream& reply);

template <typename T>
void writeJson(Stream& stream, const T& document) {
  serializeJson(document, stream);
  stream.print('\n');
}

void broadcastJson(const JsonDocument& document) {
  writeJson(Serial, document);
  if (bluetooth.hasClient()) {
    writeJson(bluetooth, document);
  }
  if (wifiClient && wifiClient.connected()) {
    writeJson(wifiClient, document);
  }
}

String newMessageId() {
  static uint32_t sequence = 0;
  return String(millis(), HEX) + "-" + String(++sequence, HEX);
}

void sendError(
    Stream& reply,
    const String& id,
    const String& operation,
    const String& code,
    const String& message,
    const String& suggestedAction = "") {
  JsonDocument response;
  response["v"] = 2;
  response["type"] = "response";
  response["id"] = id;
  response["name"] = operation;
  response["device"] = "";
  response["ok"] = false;
  JsonObject error = response["error"].to<JsonObject>();
  error["code"] = code;
  error["message"] = message;
  error["component"] = "Firmware";
  error["detail"] = "";
  error["suggestedAction"] = suggestedAction;
  response["data"].to<JsonObject>();
  writeJson(reply, response);
}

void sendAccepted(
    Stream& reply,
    const String& id,
    const String& operation,
    const JsonDocument* payload = nullptr) {
  JsonDocument response;
  response["v"] = 2;
  response["type"] = "response";
  response["id"] = id;
  response["name"] = operation;
  response["device"] = "";
  response["ok"] = true;
  if (payload != nullptr) {
    response["data"].set(payload->as<JsonVariantConst>());
  } else {
    response["data"]["accepted"] = true;
  }
  writeJson(reply, response);
}

String toLegacyType(const String& type) {
  if (type == "Potentiometer") return "POT";
  if (type == "Button") return "BUTTON";
  if (type == "Led") return "LED";
  if (type == "RgbLed") return "RGB_LED";
  if (type == "Buzzer") return "BUZZER";
  if (type == "DigitalInput") return "DIGITAL_IN";
  if (type == "DigitalOutput") return "DIGITAL_OUT";
  if (type == "Rc522") return "RC522";
  if (type == "Pir") return "PIR";
  if (type == "IrSensor") return "IR_SENSOR";
  if (type == "Ldr") return "LDR";
  return "DIGITAL_IN";
}

String fromLegacyType(const String& type) {
  if (type == "POT") return "Potentiometer";
  if (type == "BUTTON") return "Button";
  if (type == "LED") return "Led";
  if (type == "RGB_LED") return "RgbLed";
  if (type == "BUZZER") return "Buzzer";
  if (type == "DIGITAL_IN") return "DigitalInput";
  if (type == "DIGITAL_OUT") return "DigitalOutput";
  if (type == "RC522") return "Rc522";
  if (type == "PIR") return "Pir";
  if (type == "IR_SENSOR") return "IrSensor";
  if (type == "LDR") return "Ldr";
  return "DigitalInput";
}

int findDeviceByName(const String& name) {
  for (size_t index = 0; index < deviceCount; ++index) {
    if (devices[index].name.equalsIgnoreCase(name)) {
      return static_cast<int>(index);
    }
  }
  return -1;
}

int findDeviceById(const String& id) {
  for (size_t index = 0; index < deviceCount; ++index) {
    if (devices[index].id.equalsIgnoreCase(id)) {
      return static_cast<int>(index);
    }
  }
  return -1;
}

bool isValidPin(int pin) {
  if (pin < 0 || pin > 39) return false;
  return pin < 6 || pin > 11;
}

bool validateDevice(const HubDevice& device, String& reason) {
  if (device.name.length() == 0 || device.name.length() > 48 ||
      device.name.indexOf('|') >= 0) {
    reason = "Device name must contain 1-48 characters without |.";
    return false;
  }
  if (device.pinCount == 0 || device.pinCount > 5) {
    reason = "Device requires between one and five GPIO pins.";
    return false;
  }
  for (uint8_t index = 0; index < device.pinCount; ++index) {
    if (!isValidPin(device.pins[index])) {
      reason = "GPIO " + String(device.pins[index]) + " is outside the safe ESP32 range.";
      return false;
    }
    for (uint8_t other = index + 1; other < device.pinCount; ++other) {
      if (device.pins[index] == device.pins[other]) {
        reason = "The same GPIO cannot be assigned twice in one device.";
        return false;
      }
    }
    for (size_t existing = 0; existing < deviceCount; ++existing) {
      if (devices[existing].id == device.id) continue;
      for (uint8_t existingPin = 0; existingPin < devices[existing].pinCount; ++existingPin) {
        if (devices[existing].pins[existingPin] == device.pins[index]) {
          reason = "GPIO " + String(device.pins[index]) + " is already used by " +
                   devices[existing].name + ".";
          return false;
        }
      }
    }
  }
  if ((device.type == "Led" || device.type == "Buzzer" ||
       device.type == "DigitalOutput" || device.type == "RgbLed") &&
      (device.pins[0] >= 34 && device.pins[0] <= 39)) {
    reason = "GPIO 34-39 are input-only.";
    return false;
  }
  return true;
}

void addDeviceJson(JsonArray array, const HubDevice& device) {
  JsonObject item = array.add<JsonObject>();
  item["id"] = device.id;
  item["name"] = device.name;
  item["type"] = device.type;
  JsonArray pins = item["pins"].to<JsonArray>();
  for (uint8_t index = 0; index < device.pinCount; ++index) {
    pins.add(device.pins[index]);
  }
  item["enabled"] = device.enabled;
  item["settings"].to<JsonObject>();
}

JsonDocument deviceSnapshot() {
  JsonDocument result;
  JsonArray array = result.to<JsonArray>();
  for (size_t index = 0; index < deviceCount; ++index) {
    addDeviceJson(array, devices[index]);
  }
  return result;
}

void saveDevices() {
  JsonDocument document = deviceSnapshot();
  String json;
  serializeJson(document, json);
  preferences.begin("hub-nexus", false);
  preferences.putString("devices-v2", json);
  preferences.end();
}

void loadDevices() {
  preferences.begin("hub-nexus", true);
  String json = preferences.getString("devices-v2", "[]");
  preferences.end();

  JsonDocument document;
  if (deserializeJson(document, json) || !document.is<JsonArray>()) {
    deviceCount = 0;
    return;
  }

  deviceCount = 0;
  for (JsonObjectConst item : document.as<JsonArrayConst>()) {
    if (deviceCount >= HubConfig::MaxDevices) break;
    HubDevice device;
    device.id = item["id"] | "";
    device.name = item["name"] | "";
    device.type = item["type"] | "DigitalInput";
    device.enabled = item["enabled"] | true;
    JsonArrayConst pins = item["pins"].as<JsonArrayConst>();
    device.pinCount = min(static_cast<size_t>(5), pins.size());
    for (uint8_t pin = 0; pin < device.pinCount; ++pin) {
      device.pins[pin] = pins[pin] | -1;
    }
    String reason;
    if (validateDevice(device, reason)) {
      devices[deviceCount++] = device;
    }
  }
}

void configureDevice(size_t index) {
  HubDevice& device = devices[index];
  if (!device.enabled || device.pinCount == 0) return;

  if (device.type == "Button") {
    pinMode(device.pins[0], INPUT_PULLUP);
    device.lastRaw = digitalRead(device.pins[0]) == LOW ? 1 : 0;
    device.stableValue = device.lastRaw;
  } else if (device.type == "Potentiometer" || device.type == "Ldr") {
    pinMode(device.pins[0], INPUT);
    device.filteredValue = analogRead(device.pins[0]);
    device.stableValue = static_cast<int>(device.filteredValue);
  } else if (device.type == "DigitalInput" || device.type == "Pir" ||
             device.type == "IrSensor") {
    pinMode(device.pins[0], INPUT);
    device.lastRaw = digitalRead(device.pins[0]);
    device.stableValue = device.lastRaw;
  } else if (device.type == "Led" || device.type == "DigitalOutput" ||
             device.type == "Buzzer") {
    pinMode(device.pins[0], OUTPUT);
    digitalWrite(device.pins[0], LOW);
  } else if (device.type == "RgbLed" && device.pinCount >= 3) {
    for (uint8_t pin = 0; pin < 3; ++pin) {
      pinMode(device.pins[pin], OUTPUT);
      analogWrite(device.pins[pin], 0);
    }
  }
}

void configureRfid() {
  if (rfid != nullptr) {
    delete rfid;
    rfid = nullptr;
  }
  rfidDeviceIndex = -1;
  rfidReady = false;
  for (size_t index = 0; index < deviceCount; ++index) {
    HubDevice& device = devices[index];
    if (device.enabled && device.type == "Rc522" && device.pinCount >= 5) {
      SPI.begin(device.pins[2], device.pins[3], device.pins[4], device.pins[0]);
      rfid = new MFRC522(device.pins[0], device.pins[1]);
      rfid->PCD_Init();
      delay(4);
      rfid->PCD_AntennaOn();
      rfid->PCD_SetAntennaGain(MFRC522::RxGain_max);
      rfidDeviceIndex = static_cast<int>(index);
      uint8_t version = rfid->PCD_ReadRegister(MFRC522::VersionReg);
      rfidReady = version != 0x00 && version != 0xFF;
      return;
    }
  }
}

void configureAllDevices() {
  for (size_t index = 0; index < deviceCount; ++index) {
    configureDevice(index);
  }
  configureRfid();
}

void emitHubEvent(const String& name, const String& device, const JsonDocument& data) {
  JsonDocument message;
  message["v"] = 2;
  message["type"] = "event";
  message["id"] = newMessageId();
  message["name"] = name;
  message["device"] = device;
  message["data"].set(data.as<JsonVariantConst>());
  broadcastJson(message);
}

void emitValue(const String& eventName, const HubDevice& device, int value) {
  JsonDocument data;
  data["value"] = value;
  emitHubEvent(eventName, device.name, data);
}

String uidToString(const MFRC522::Uid& uid) {
  String value;
  for (byte index = 0; index < uid.size; ++index) {
    if (index > 0) value += ':';
    if (uid.uidByte[index] < 0x10) value += '0';
    value += String(uid.uidByte[index], HEX);
  }
  value.toUpperCase();
  return value;
}

bool wakeAndSelectCard(String& uid, String& error) {
  if (rfid == nullptr) {
    error = "RC522 reader is not configured.";
    return false;
  }
  rfid->PCD_AntennaOn();
  bool cardPresent = rfid->PICC_IsNewCardPresent();
  if (!cardPresent) {
    byte atqa[2];
    byte atqaSize = sizeof(atqa);
    MFRC522::StatusCode status = rfid->PICC_WakeupA(atqa, &atqaSize);
    cardPresent = status == MFRC522::STATUS_OK ||
                  status == MFRC522::STATUS_COLLISION;
  }
  if (!cardPresent) {
      error = "No 13.56 MHz ISO 14443A card is present.";
      return false;
  }
  if (!rfid->PICC_ReadCardSerial()) {
    error = "Card UID could not be selected.";
    return false;
  }
  uid = uidToString(rfid->uid);
  return true;
}

bool authenticateBlock(byte block, String& error) {
  MFRC522::MIFARE_Key key;
  for (byte index = 0; index < 6; ++index) key.keyByte[index] = 0xFF;
  byte trailer = block + (3 - (block % 4));
  MFRC522::StatusCode status = rfid->PCD_Authenticate(
      MFRC522::PICC_CMD_MF_AUTH_KEY_A,
      trailer,
      &key,
      &(rfid->uid));
  if (status != MFRC522::STATUS_OK) {
    error = "Card authentication failed: " + String(rfid->GetStatusCodeName(status));
    return false;
  }
  return true;
}

bool readRfidBlock(byte block, byte output[16], String& uid, String& error) {
  if (!wakeAndSelectCard(uid, error)) return false;
  if (!authenticateBlock(block, error)) {
    rfid->PCD_StopCrypto1();
    return false;
  }
  byte buffer[18];
  byte size = sizeof(buffer);
  MFRC522::StatusCode status = rfid->MIFARE_Read(block, buffer, &size);
  if (status != MFRC522::STATUS_OK) {
    error = "Card read failed: " + String(rfid->GetStatusCodeName(status));
    rfid->PCD_StopCrypto1();
    return false;
  }
  memcpy(output, buffer, 16);
  rfid->PICC_HaltA();
  rfid->PCD_StopCrypto1();
  return true;
}

bool writeRfidBlock(
    byte block,
    const byte input[16],
    byte verify[16],
    String& uid,
    String& error) {
  if (block == 0 || ((block + 1) % 4) == 0) {
    error = "Manufacturer and sector trailer blocks are protected.";
    return false;
  }
  if (!wakeAndSelectCard(uid, error)) return false;
  if (!authenticateBlock(block, error)) {
    rfid->PCD_StopCrypto1();
    return false;
  }
  MFRC522::StatusCode status = rfid->MIFARE_Write(block, const_cast<byte*>(input), 16);
  rfid->PICC_HaltA();
  rfid->PCD_StopCrypto1();
  if (status != MFRC522::STATUS_OK) {
    error = "Card write failed: " + String(rfid->GetStatusCodeName(status));
    return false;
  }
  delay(30);
  if (!readRfidBlock(block, verify, uid, error)) return false;
  if (memcmp(input, verify, 16) != 0) {
    error = "Verification read did not match the bytes written.";
    return false;
  }
  return true;
}

String bytesToHex(const byte bytes[16]) {
  String output;
  for (byte index = 0; index < 16; ++index) {
    if (index > 0) output += ' ';
    if (bytes[index] < 0x10) output += '0';
    output += String(bytes[index], HEX);
  }
  output.toUpperCase();
  return output;
}

String bytesToText(const byte bytes[16]) {
  String output;
  for (byte index = 0; index < 16; ++index) {
    if (bytes[index] == 0) break;
    output += static_cast<char>(bytes[index]);
  }
  output.trim();
  return output;
}

bool parseHex16(String value, byte output[16]) {
  value.replace(" ", "");
  value.replace("-", "");
  if (value.length() != 32) return false;
  for (byte index = 0; index < 16; ++index) {
    String piece = value.substring(index * 2, index * 2 + 2);
    for (char character : piece) {
      if (!isxdigit(static_cast<unsigned char>(character))) return false;
    }
    output[index] = static_cast<byte>(strtoul(piece.c_str(), nullptr, 16));
  }
  return true;
}

void sendDeviceSnapshot(Stream& reply, const String& id = "", bool response = false) {
  JsonDocument snapshot = deviceSnapshot();
  JsonDocument message;
  message["v"] = 2;
  message["type"] = response ? "response" : "state";
  message["id"] = id;
  message["name"] = response ? "devices.list" : "devices.snapshot";
  message["device"] = "";
  if (response) message["ok"] = true;
  message["data"].set(snapshot.as<JsonVariantConst>());
  writeJson(reply, message);
}

JsonDocument wifiStatusDocument() {
  JsonDocument data;
  data["ssid"] = storedSsid;
  data["hostname"] = storedHostname;
  data["enabled"] = storedSsid.length() > 0;
  data["connected"] = WiFi.status() == WL_CONNECTED;
  data["ipAddress"] = WiFi.status() == WL_CONNECTED ? WiFi.localIP().toString() : "";
  data["signalDbm"] = WiFi.status() == WL_CONNECTED ? WiFi.RSSI() : 0;
  data["security"] = storedPassword.length() > 0 ? "WPA/WPA2" : "Open";
  data["hasStoredPassword"] = storedPassword.length() > 0;
  return data;
}

void sendWifiState(Stream& reply, const String& id = "", bool response = false) {
  JsonDocument status = wifiStatusDocument();
  JsonDocument message;
  message["v"] = 2;
  message["type"] = response ? "response" : "state";
  message["id"] = id;
  message["name"] = "wifi.status";
  message["device"] = "";
  if (response) message["ok"] = true;
  message["data"].set(status.as<JsonVariantConst>());
  writeJson(reply, message);
}

void sendRfidState(Stream& reply, const String& id = "", bool response = false) {
  JsonDocument message;
  message["v"] = 2;
  message["type"] = response ? "response" : "state";
  message["id"] = id;
  message["name"] = "rfid.status";
  message["device"] = rfidDeviceIndex >= 0 ? devices[rfidDeviceIndex].name : "";
  if (response) message["ok"] = true;
  JsonObject data = message["data"].to<JsonObject>();
  data["configured"] = rfid != nullptr;
  data["ready"] = rfidReady;
  data["deviceName"] = rfidDeviceIndex >= 0 ? devices[rfidDeviceIndex].name : "";
  data["readerVersion"] = rfidReady ? String("0x") + String(rfid->PCD_ReadRegister(MFRC522::VersionReg), HEX) : "";
  data["lastUid"] = lastRfidUid;
  data["lastScanAt"] = nullptr;
  writeJson(reply, message);
}

void sendStateSnapshots() {
  sendDeviceSnapshot(Serial);
  sendWifiState(Serial);
  sendRfidState(Serial);
  if (bluetooth.hasClient()) {
    sendDeviceSnapshot(bluetooth);
    sendWifiState(bluetooth);
    sendRfidState(bluetooth);
  }
  if (wifiClient && wifiClient.connected()) {
    sendDeviceSnapshot(wifiClient);
    sendWifiState(wifiClient);
    sendRfidState(wifiClient);
  }
}

void handleHello(Stream& reply, const String& id, const String& operation) {
  JsonDocument data;
  data["protocolVersion"] = 2;
  data["firmwareVersion"] = HUB_FIRMWARE_VERSION;
  data["board"] = "ESP32 DevKit V1";
  data["deviceId"] = String("ESP32-") + String(static_cast<uint32_t>(ESP.getEfuseMac()), HEX);
  JsonArray transports = data["transports"].to<JsonArray>();
  transports.add("usb");
  transports.add("wifi");
  transports.add("bluetooth");
  JsonArray types = data["deviceTypes"].to<JsonArray>();
  const char* supportedTypes[] = {
      "Potentiometer", "Button", "Led", "RgbLed", "Buzzer", "DigitalInput",
      "DigitalOutput", "Rc522", "Pir", "IrSensor", "Ldr"};
  for (const char* type : supportedTypes) types.add(type);
  JsonArray commands = data["commands"].to<JsonArray>();
  const char* supportedCommands[] = {
      "devices.list", "device.upsert", "device.delete", "device.enable",
      "device.write", "wifi.status", "wifi.scan", "wifi.configure",
      "rfid.status", "rfid.read", "rfid.write", "system.restart"};
  for (const char* command : supportedCommands) commands.add(command);
  data["maxDevices"] = HubConfig::MaxDevices;
  data["supportsWifiProvisioning"] = true;
  data["supportsRfidText"] = true;
  data["isLegacy"] = false;
  sendAccepted(reply, id, operation, &data);
  sendDeviceSnapshot(reply);
  sendWifiState(reply);
  sendRfidState(reply);
}

bool readDeviceFromJson(JsonObjectConst item, HubDevice& device) {
  device.id = item["id"] | "";
  device.name = item["name"] | "";
  device.type = item["type"] | "";
  device.enabled = item["enabled"] | true;
  JsonArrayConst pins = item["pins"].as<JsonArrayConst>();
  if (pins.size() == 0 || pins.size() > 5) return false;
  device.pinCount = pins.size();
  for (uint8_t index = 0; index < device.pinCount; ++index) {
    device.pins[index] = pins[index] | -1;
  }
  return true;
}

void handleDeviceUpsert(
    Stream& reply,
    const String& id,
    const String& operation,
    JsonObjectConst data) {
  if (!data["device"].is<JsonObjectConst>()) {
    sendError(reply, id, operation, "invalid_device", "Device payload is missing.");
    return;
  }
  HubDevice proposed;
  if (!readDeviceFromJson(data["device"].as<JsonObjectConst>(), proposed)) {
    sendError(reply, id, operation, "invalid_device", "Device pins are incomplete.");
    return;
  }
  String reason;
  if (!validateDevice(proposed, reason)) {
    sendError(reply, id, operation, "unsafe_pin_configuration", reason);
    return;
  }

  int index = findDeviceById(proposed.id);
  if (index < 0) index = findDeviceByName(proposed.name);
  if (index < 0) {
    if (deviceCount >= HubConfig::MaxDevices) {
      sendError(reply, id, operation, "device_limit", "The ESP32 device limit has been reached.");
      return;
    }
    index = deviceCount++;
  }
  devices[index] = proposed;
  saveDevices();
  configureAllDevices();
  JsonDocument result;
  JsonArray one = result.to<JsonArray>();
  addDeviceJson(one, devices[index]);
  sendAccepted(reply, id, operation, &result);
  sendStateSnapshots();
}

void deleteDevice(const String& name) {
  int index = findDeviceByName(name);
  if (index < 0) return;
  for (size_t position = index; position + 1 < deviceCount; ++position) {
    devices[position] = devices[position + 1];
  }
  --deviceCount;
  saveDevices();
  configureAllDevices();
}

void writeDevice(HubDevice& device, JsonObjectConst data) {
  if (device.type == "RgbLed" && device.pinCount >= 3) {
    analogWrite(device.pins[0], constrain(data["red"] | 0, 0, 255));
    analogWrite(device.pins[1], constrain(data["green"] | 0, 0, 255));
    analogWrite(device.pins[2], constrain(data["blue"] | 0, 0, 255));
    return;
  }

  if (device.type != "Led" && device.type != "DigitalOutput" &&
      device.type != "Buzzer") {
    return;
  }
  String mode = data["mode"] | "set";
  String effect = data["effect"] | "";
  if (mode == "toggle") {
    device.outputState = !device.outputState;
  } else {
    device.outputState = (data["value"] | 0) != 0;
  }
  digitalWrite(device.pins[0], device.outputState ? HIGH : LOW);

  if (effect == "blink") {
    String pattern = data["pattern"] | "250";
    device.effectInterval = constrain(pattern.toInt(), 50, 5000);
    device.effectUntil = millis() + max(500, device.effectInterval * 6);
    device.nextEffectAt = millis() + device.effectInterval;
  } else if (effect == "beep") {
    String pattern = data["pattern"] | "180";
    uint16_t duration = constrain(pattern.toInt(), 40, 5000);
    tone(device.pins[0], 1800, duration);
  }
}

void handleWifiConfigure(
    Stream& reply,
    const String& id,
    const String& operation,
    JsonObjectConst data) {
  String ssid = data["ssid"] | "";
  String password = data["password"] | "";
  String hostname = data["hostname"] | HubConfig::DefaultHostname;
  if (ssid.length() == 0 || ssid.length() > 32) {
    sendError(reply, id, operation, "invalid_ssid", "Wi-Fi SSID must contain 1-32 characters.");
    return;
  }
  if ((password.length() > 0 && password.length() < 8) || password.length() > 63) {
    sendError(reply, id, operation, "invalid_wifi_password", "Password must be empty or 8-63 characters.");
    return;
  }
  if (hostname.length() == 0 || hostname.length() > 31) hostname = HubConfig::DefaultHostname;

  preferences.begin("hub-nexus", false);
  preferences.putString("wifi-ssid", ssid);
  preferences.putString("wifi-pass", password);
  preferences.putString("hostname", hostname);
  preferences.end();
  storedSsid = ssid;
  storedPassword = password;
  storedHostname = hostname;

  JsonDocument result = wifiStatusDocument();
  result["ssid"] = storedSsid;
  result["hostname"] = storedHostname;
  result["hasStoredPassword"] = storedPassword.length() > 0;
  sendAccepted(reply, id, operation, &result);
  wifiRestartPending = true;
  wifiRestartAt = millis() + 250;
}

void handleWifiScan(Stream& reply, const String& id, const String& operation) {
  int count = WiFi.scanNetworks(false, true);
  JsonDocument result;
  JsonArray networks = result.to<JsonArray>();
  for (int index = 0; index < count && index < 24; ++index) {
    JsonObject network = networks.add<JsonObject>();
    network["ssid"] = WiFi.SSID(index);
    network["signalDbm"] = WiFi.RSSI(index);
    network["secure"] = WiFi.encryptionType(index) != WIFI_AUTH_OPEN;
    network["channel"] = WiFi.channel(index);
  }
  WiFi.scanDelete();
  sendAccepted(reply, id, operation, &result);
}

void handleRfidRead(
    Stream& reply,
    const String& id,
    const String& operation,
    JsonObjectConst data) {
  int block = data["block"] | 4;
  if (block < 1 || block > 63 || ((block + 1) % 4) == 0) {
    sendError(reply, id, operation, "protected_rfid_block", "Choose a normal data block from 1-63.");
    return;
  }
  byte bytes[16];
  String uid;
  String error;
  if (!readRfidBlock(block, bytes, uid, error)) {
    sendError(reply, id, operation, "rfid_read_failed", error, "Keep the card flat on the reader and try again.");
    return;
  }
  JsonDocument result;
  result["block"] = block;
  result["uid"] = uid;
  result["hex"] = bytesToHex(bytes);
  result["text"] = bytesToText(bytes);
  sendAccepted(reply, id, operation, &result);
}

void handleRfidWrite(
    Stream& reply,
    const String& id,
    const String& operation,
    JsonObjectConst data) {
  int block = data["block"] | 4;
  byte bytes[16];
  String hex = data["hex"] | "";
  if (block < 1 || block > 63 || ((block + 1) % 4) == 0) {
    sendError(reply, id, operation, "protected_rfid_block", "Manufacturer and sector trailer blocks are protected.");
    return;
  }
  if (!parseHex16(hex, bytes)) {
    sendError(reply, id, operation, "invalid_rfid_payload", "Exactly 16 bytes (32 hex characters) are required.");
    return;
  }
  byte verify[16];
  String uid;
  String error;
  if (!writeRfidBlock(block, bytes, verify, uid, error)) {
    sendError(reply, id, operation, "rfid_write_failed", error, "Keep the card still until verification finishes.");
    return;
  }
  JsonDocument result;
  result["block"] = block;
  result["uid"] = uid;
  result["verified"] = true;
  result["hex"] = bytesToHex(verify);
  sendAccepted(reply, id, operation, &result);
}

void handleJsonCommand(const String& line, Stream& reply) {
  JsonDocument request;
  DeserializationError jsonError = deserializeJson(request, line);
  if (jsonError) {
    sendError(reply, "", "", "invalid_json", jsonError.c_str());
    return;
  }
  int version = request["v"] | 0;
  String type = request["type"] | "";
  String id = request["id"] | "";
  String operation = request["name"] | "";
  JsonObjectConst data = request["data"].as<JsonObjectConst>();
  if (version != 2 || type != "command" || id.length() == 0 || operation.length() == 0) {
    sendError(reply, id, operation, "invalid_request", "Protocol v2 command, ID and operation are required.");
    return;
  }

  if (operation == "system.hello") {
    handleHello(reply, id, operation);
  } else if (operation == "devices.list") {
    sendDeviceSnapshot(reply, id, true);
  } else if (operation == "device.upsert") {
    handleDeviceUpsert(reply, id, operation, data);
  } else if (operation == "device.delete") {
    deleteDevice(data["name"] | "");
    sendAccepted(reply, id, operation);
    sendStateSnapshots();
  } else if (operation == "device.enable") {
    int index = findDeviceByName(data["name"] | "");
    if (index < 0) {
      sendError(reply, id, operation, "device_not_found", "Device was not found.");
      return;
    }
    devices[index].enabled = data["enabled"] | false;
    saveDevices();
    configureAllDevices();
    sendAccepted(reply, id, operation);
    sendStateSnapshots();
  } else if (operation == "device.write") {
    int index = findDeviceByName(data["name"] | "");
    if (index < 0) {
      sendError(reply, id, operation, "device_not_found", "Output device was not found.");
      return;
    }
    writeDevice(devices[index], data);
    sendAccepted(reply, id, operation);
  } else if (operation == "wifi.status") {
    sendWifiState(reply, id, true);
  } else if (operation == "wifi.scan") {
    handleWifiScan(reply, id, operation);
  } else if (operation == "wifi.configure") {
    handleWifiConfigure(reply, id, operation, data);
  } else if (operation == "rfid.status") {
    sendRfidState(reply, id, true);
  } else if (operation == "rfid.read") {
    handleRfidRead(reply, id, operation, data);
  } else if (operation == "rfid.write") {
    handleRfidWrite(reply, id, operation, data);
  } else if (operation == "system.restart") {
    sendAccepted(reply, id, operation);
    delay(100);
    ESP.restart();
  } else {
    sendError(reply, id, operation, "unknown_operation", "Firmware does not support this operation.");
  }
}

String fieldAt(const String& line, int position) {
  int start = 0;
  for (int field = 0; field < position; ++field) {
    start = line.indexOf('|', start);
    if (start < 0) return "";
    ++start;
  }
  int end = line.indexOf('|', start);
  if (end < 0) end = line.length();
  return line.substring(start, end);
}

void handleLegacy(const String& line, Stream& reply) {
  if (line == "PING") {
    reply.println("ESP32:PONG");
  } else if (line == "LIST") {
    reply.println("BEGIN|DEVICES");
    for (size_t index = 0; index < deviceCount; ++index) {
      const HubDevice& device = devices[index];
      reply.print("DEVICE|");
      reply.print(device.name);
      reply.print('|');
      reply.print(toLegacyType(device.type));
      for (uint8_t pin = 0; pin < 5; ++pin) {
        reply.print('|');
        reply.print(pin < device.pinCount ? device.pins[pin] : -1);
      }
      reply.print('|');
      reply.println(device.enabled ? 1 : 0);
    }
    reply.println("END|DEVICES");
  } else if (line == "RFID_STATUS") {
    if (rfid != nullptr) {
      reply.print("RFID|READY|");
      reply.print(devices[rfidDeviceIndex].name);
      reply.print("|0x");
      reply.println(rfid->PCD_ReadRegister(MFRC522::VersionReg), HEX);
    } else {
      reply.println("RFID|OFFLINE");
    }
  } else if (line.startsWith("DELETE|")) {
    deleteDevice(fieldAt(line, 1));
    reply.println("OK|DELETE");
    sendStateSnapshots();
  } else if (line.startsWith("ENABLE|")) {
    int index = findDeviceByName(fieldAt(line, 1));
    if (index >= 0) {
      devices[index].enabled = fieldAt(line, 2).toInt() != 0;
      saveDevices();
      configureAllDevices();
      reply.println("OK|ENABLE");
      sendStateSnapshots();
    }
  } else if (line.startsWith("WRITE|")) {
    int index = findDeviceByName(fieldAt(line, 1));
    if (index >= 0) {
      JsonDocument data;
      data["value"] = fieldAt(line, 2).toInt();
      writeDevice(devices[index], data.as<JsonObjectConst>());
      reply.println("OK|WRITE");
    }
  } else if (line.startsWith("RFID_READ_BLOCK|")) {
    byte bytes[16];
    String uid;
    String error;
    int block = fieldAt(line, 1).toInt();
    if (readRfidBlock(block, bytes, uid, error)) {
      reply.print("RFID|READ|");
      reply.print(block);
      reply.print('|');
      reply.print(uid);
      reply.print('|');
      reply.println(bytesToHex(bytes));
    } else {
      reply.println("RFID|ERROR|" + error);
    }
  } else if (line.startsWith("RFID_WRITE_BLOCK|")) {
    byte bytes[16];
    byte verify[16];
    String uid;
    String error;
    int block = fieldAt(line, 1).toInt();
    if (parseHex16(fieldAt(line, 2), bytes) &&
        writeRfidBlock(block, bytes, verify, uid, error)) {
      reply.print("RFID|WRITE|OK|");
      reply.println(uid);
    } else {
      reply.println("RFID|WRITE|ERROR|" + error);
    }
  } else if (line.startsWith("ADD|") || line.startsWith("UPDATE|")) {
    HubDevice device;
    device.name = fieldAt(line, 1);
    device.id = device.name;
    device.type = fromLegacyType(fieldAt(line, 2));
    device.pinCount = 5;
    while (device.pinCount > 1 && fieldAt(line, 2 + device.pinCount).toInt() < 0) {
      --device.pinCount;
    }
    for (uint8_t pin = 0; pin < device.pinCount; ++pin) {
      device.pins[pin] = fieldAt(line, 3 + pin).toInt();
    }
    device.enabled = fieldAt(line, 8).toInt() != 0;
    String reason;
    if (!validateDevice(device, reason)) {
      reply.println("ERROR|" + reason);
      return;
    }
    int index = findDeviceByName(device.name);
    if (index < 0 && deviceCount < HubConfig::MaxDevices) index = deviceCount++;
    if (index >= 0) {
      devices[index] = device;
      saveDevices();
      configureAllDevices();
      reply.println("OK|UPSERT");
      sendStateSnapshots();
    }
  }
}

void handleLine(const String& line, Stream& reply) {
  if (line.length() == 0) return;
  if (line.length() > HubConfig::MaxLineLength) {
    sendError(reply, "", "", "message_too_large", "Message exceeded the 16 KB protocol limit.");
    return;
  }
  if (line.charAt(0) == '{') {
    handleJsonCommand(line, reply);
  } else {
    handleLegacy(line, reply);
  }
}

void pumpStream(Stream& stream, String& buffer) {
  while (stream.available()) {
    char character = static_cast<char>(stream.read());
    if (character == '\r') continue;
    if (character == '\n') {
      handleLine(buffer, stream);
      buffer = "";
    } else if (buffer.length() < HubConfig::MaxLineLength + 1) {
      buffer += character;
    }
  }
}

void connectWifi() {
  if (storedSsid.length() == 0) return;
  if (mdnsStarted) {
    MDNS.end();
    mdnsStarted = false;
  }
  WiFi.disconnect(true, false);
  delay(50);
  WiFi.mode(WIFI_STA);
  WiFi.setHostname(storedHostname.c_str());
  WiFi.begin(storedSsid.c_str(), storedPassword.c_str());
  uint32_t started = millis();
  while (WiFi.status() != WL_CONNECTED &&
         millis() - started < HubConfig::WifiConnectTimeoutMs) {
    delay(100);
  }
  if (WiFi.status() == WL_CONNECTED) {
    wifiServer.begin();
    wifiServer.setNoDelay(true);
    mdnsStarted = MDNS.begin(storedHostname.c_str());
    if (mdnsStarted) MDNS.addService("esp32hub", "tcp", HubConfig::WifiPort);
  }
}

void loadWifi() {
  preferences.begin("hub-nexus", true);
  storedSsid = preferences.getString("wifi-ssid", "");
  storedPassword = preferences.getString("wifi-pass", "");
  storedHostname = preferences.getString("hostname", HubConfig::DefaultHostname);
  preferences.end();
}

void processDevices() {
  uint32_t now = millis();
  for (size_t index = 0; index < deviceCount; ++index) {
    HubDevice& device = devices[index];
    if (!device.enabled || device.pinCount == 0) continue;

    if (device.type == "Potentiometer" || device.type == "Ldr") {
      if (now - device.lastSampleAt < HubConfig::AnalogSampleMs) continue;
      device.lastSampleAt = now;
      int raw = analogRead(device.pins[0]);
      device.filteredValue = device.filteredValue * 0.78f + raw * 0.22f;
      int filtered = static_cast<int>(device.filteredValue);
      if (abs(filtered - device.stableValue) >= HubConfig::AnalogChangeThreshold &&
          now - device.lastEmitAt >= HubConfig::AnalogEmitMs) {
        device.stableValue = filtered;
        device.lastEmitAt = now;
        emitValue("device.analog", device, filtered);
      }
    } else if (device.type == "Button") {
      int raw = digitalRead(device.pins[0]) == LOW ? 1 : 0;
      if (raw != device.lastRaw) {
        device.lastRaw = raw;
        device.lastChangeAt = now;
      } else if (raw != device.stableValue &&
                 now - device.lastChangeAt >= HubConfig::ButtonDebounceMs) {
        device.stableValue = raw;
        emitValue("device.button", device, raw);
      }
    } else if (device.type == "DigitalInput" || device.type == "Pir" ||
               device.type == "IrSensor") {
      int raw = digitalRead(device.pins[0]);
      if (raw != device.lastRaw) {
        device.lastRaw = raw;
        device.lastChangeAt = now;
      } else if (raw != device.stableValue &&
                 now - device.lastChangeAt >= HubConfig::ButtonDebounceMs) {
        device.stableValue = raw;
        emitValue("device.digital", device, raw);
      }
    }

    if (device.effectUntil > now && now >= device.nextEffectAt) {
      device.outputState = !device.outputState;
      digitalWrite(device.pins[0], device.outputState ? HIGH : LOW);
      device.nextEffectAt = now + device.effectInterval;
    } else if (device.effectUntil != 0 && now >= device.effectUntil) {
      device.effectUntil = 0;
      device.outputState = false;
      digitalWrite(device.pins[0], LOW);
    }
  }
}

void refreshRfidReader() {
  if (rfid == nullptr || rfidDeviceIndex < 0) return;
  uint32_t now = millis();
  if (now - lastRfidHealthAt < 2000) return;
  lastRfidHealthAt = now;

  uint8_t version = rfid->PCD_ReadRegister(MFRC522::VersionReg);
  bool responsive = version != 0x00 && version != 0xFF;
  if (!responsive) {
    // The RC522 may be physically unplugged and plugged back in while the ESP32
    // remains powered. Re-initialize its SPI/register state automatically; no
    // Hub-service restart is required.
    rfid->PCD_Init();
    delay(4);
    rfid->PCD_AntennaOn();
    rfid->PCD_SetAntennaGain(MFRC522::RxGain_max);
    version = rfid->PCD_ReadRegister(MFRC522::VersionReg);
    responsive = version != 0x00 && version != 0xFF;
  }

  rfidReady = responsive;
}

void processRfidScan() {
  if (rfid == nullptr || rfidDeviceIndex < 0) return;
  refreshRfidReader();
  if (!rfidReady) return;
  uint32_t now = millis();
  if (now - lastRfidPollAt < HubConfig::RfidPollMs) return;
  lastRfidPollAt = now;
  String uid;
  String error;
  if (!wakeAndSelectCard(uid, error)) return;
  if (uid != lastRfidUid || now - lastRfidAt >= HubConfig::RfidRepeatMs) {
    lastRfidUid = uid;
    lastRfidAt = now;
    JsonDocument data;
    data["uid"] = uid;
    emitHubEvent("rfid.uid", devices[rfidDeviceIndex].name, data);
  }
  rfid->PICC_HaltA();
  rfid->PCD_StopCrypto1();
}

void setup() {
  Serial.begin(HubConfig::SerialBaud);
  Serial.setTimeout(50);
  delay(120);
  Serial.println("ESP32:READY");

  bluetooth.begin(HubConfig::BluetoothName);
  loadDevices();
  loadWifi();
  configureAllDevices();
  connectWifi();
}

void loop() {
  pumpStream(Serial, serialBuffer);
  pumpStream(bluetooth, bluetoothBuffer);

  if (WiFi.status() == WL_CONNECTED) {
    if (!wifiClient || !wifiClient.connected()) {
      WiFiClient incoming = wifiServer.available();
      if (incoming) {
        wifiClient.stop();
        wifiClient = incoming;
        wifiClient.setNoDelay(true);
        wifiBuffer = "";
      }
    }
    if (wifiClient && wifiClient.connected()) {
      pumpStream(wifiClient, wifiBuffer);
    }
  }

  processDevices();
  processRfidScan();

  if (wifiRestartPending && millis() >= wifiRestartAt) {
    wifiRestartPending = false;
    connectWifi();
    sendStateSnapshots();
  }

  delay(2);
}
