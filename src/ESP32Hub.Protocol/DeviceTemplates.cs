namespace ESP32Hub.Protocol;

public sealed record PinField(string Label, string Hint, bool Required = true);

public sealed record DeviceTemplate(
    DeviceType Type,
    string DisplayName,
    string Description,
    string IconGlyph,
    IReadOnlyList<PinField> Pins,
    IReadOnlyList<int> SuggestedPins);

public static class DeviceTemplates
{
    public static IReadOnlyList<DeviceTemplate> All { get; } =
    [
        new(
            DeviceType.Potentiometer,
            "Potentiometer",
            "Smooth analog knob with filtering and change-only events.",
            "\uE9E9",
            [new("Signal / ADC", "Use an ADC1-capable pin when Wi-Fi is enabled.")],
            [34]),
        new(
            DeviceType.Button,
            "Button",
            "Debounced INPUT_PULLUP button with press and release events.",
            "\uE8D4",
            [new("Input", "Connect the button between this GPIO and GND.")],
            [27]),
        new(
            DeviceType.Led,
            "LED",
            "Digital or PWM-controlled LED with non-blocking blink effects.",
            "\uEA80",
            [new("Output", "Use a resistor in series with the LED.")],
            [26]),
        new(
            DeviceType.RgbLed,
            "RGB LED",
            "Three-channel PWM RGB light.",
            "\uE790",
            [
                new("Red", "Red channel GPIO"),
                new("Green", "Green channel GPIO"),
                new("Blue", "Blue channel GPIO"),
            ],
            [25, 26, 27]),
        new(
            DeviceType.Buzzer,
            "Buzzer",
            "PWM buzzer with queued non-blocking tone patterns.",
            "\uE995",
            [new("Signal", "PWM-capable output GPIO")],
            [25]),
        new(
            DeviceType.DigitalInput,
            "Digital input",
            "Change-only digital sensor input.",
            "\uE7F8",
            [new("Input", "Digital sensor signal")],
            [33]),
        new(
            DeviceType.DigitalOutput,
            "Digital output",
            "Validated digital output for relays or low-current modules.",
            "\uE7E8",
            [new("Output", "Use a transistor/driver for high-current loads.")],
            [26]),
        new(
            DeviceType.Rc522,
            "RC522 RFID",
            "MIFARE UID and 16-byte block read/write support.",
            "\uE950",
            [
                new("SS / SDA", "SPI chip-select"),
                new("RST", "Reader reset"),
                new("SCK", "SPI clock"),
                new("MISO", "SPI controller input"),
                new("MOSI", "SPI controller output"),
            ],
            [5, 22, 18, 19, 23]),
        new(
            DeviceType.Pir,
            "PIR motion sensor",
            "Debounced motion start/end events.",
            "\uE81E",
            [new("Signal", "PIR digital output")],
            [33]),
        new(
            DeviceType.IrSensor,
            "IR sensor",
            "Change-only IR obstacle or beam sensor.",
            "\uE8C8",
            [new("Signal", "IR module digital output")],
            [32]),
        new(
            DeviceType.Ldr,
            "Light sensor",
            "Filtered analog light-level events.",
            "\uE706",
            [new("Signal / ADC", "Use ADC1 with Wi-Fi.")],
            [35]),
    ];

    public static DeviceTemplate Get(DeviceType type) =>
        All.First(item => item.Type == type);
}

