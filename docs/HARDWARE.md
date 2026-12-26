# Hardware and wiring

## Default classic ESP32 suggestions

| Device | Suggested GPIO | Notes |
|---|---:|---|
| Potentiometer | 34 | ADC1; safe while Wi-Fi is active |
| Button | 27 | Connect between GPIO and GND; internal pull-up is enabled |
| LED | 26 | Add a series resistor |
| RGB LED | 25, 26, 27 | Red, green, blue; use suitable resistors/driver |
| Buzzer | 25 | Use a transistor for modules above GPIO current limits |
| Digital input/PIR | 33 | 3.3 V logic only |
| IR sensor | 32 | Ensure the module output is 3.3 V-safe |
| LDR divider | 35 | ADC1; input-only |
| RC522 | 5, 22, 18, 19, 23 | SS/SDA, RST, SCK, MISO, MOSI |

GPIO 6–11 are reserved for onboard flash. GPIO 34–39 are input-only. GPIO 0, 2, 5, 12 and 15 affect boot strapping. ADC2 pins conflict with Wi-Fi analog reads on classic ESP32. The Manager checks these rules and detects duplicate assignments.

## RC522

RC522 must run at 3.3 V. The suggested SPI wiring is:

- SDA/SS → GPIO 5
- SCK → GPIO 18
- MOSI → GPIO 23
- MISO → GPIO 19
- RST → GPIO 22
- 3.3 V → 3V3
- GND → GND

The firmware supports MIFARE Classic data blocks with the factory key `FF FF FF FF FF FF`. It blocks manufacturer block 0 and every sector trailer (3, 7, 11, and so on). Each write is read back before success is reported.

## Reliability

- Use a good USB data cable and stable supply.
- Do not power relays, motors or high-current LEDs directly from GPIO.
- Add common ground between external supplies and ESP32.
- Prefer USB or Wi-Fi for pre-sign-in login; Bluetooth SPP availability during early boot depends on Windows drivers and pairing state.
