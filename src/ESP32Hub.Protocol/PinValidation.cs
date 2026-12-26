namespace ESP32Hub.Protocol;

public sealed record PinIssue(string Code, string Message, bool IsBlocking);

public static class PinValidation
{
    private static readonly HashSet<int> FlashPins = [6, 7, 8, 9, 10, 11];
    private static readonly HashSet<int> InputOnlyPins = [34, 35, 36, 39];
    private static readonly HashSet<int> StrappingPins = [0, 2, 5, 12, 15];
    private static readonly HashSet<int> Adc2Pins = [0, 2, 4, 12, 13, 14, 15, 25, 26, 27];

    public static IReadOnlyList<PinIssue> Validate(
        DeviceType type,
        IReadOnlyList<int> pins,
        IEnumerable<DeviceDefinition> existing,
        string currentDeviceId = "")
    {
        var issues = new List<PinIssue>();
        var outputs = type is DeviceType.Led or DeviceType.RgbLed or DeviceType.Buzzer or DeviceType.DigitalOutput;
        var analog = type is DeviceType.Potentiometer or DeviceType.Ldr;

        var occupied = existing
            .Where(device => !string.Equals(device.Id, currentDeviceId, StringComparison.OrdinalIgnoreCase))
            .SelectMany(device => device.Pins.Where(pin => pin >= 0).Select(pin => (pin, device.Name)))
            .GroupBy(item => item.pin)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Name).ToArray());

        foreach (var pin in pins.Where(pin => pin >= 0))
        {
            if (pin > 39)
            {
                issues.Add(new("pin_range", $"GPIO {pin} is outside the classic ESP32 range 0-39.", true));
            }

            if (FlashPins.Contains(pin))
            {
                issues.Add(new("flash_pin", $"GPIO {pin} is reserved for onboard flash.", true));
            }

            if (outputs && InputOnlyPins.Contains(pin))
            {
                issues.Add(new("input_only", $"GPIO {pin} is input-only and cannot drive this device.", true));
            }

            if (StrappingPins.Contains(pin))
            {
                issues.Add(new("strapping_pin", $"GPIO {pin} affects ESP32 boot mode; choose another pin when possible.", false));
            }

            if (analog && Adc2Pins.Contains(pin))
            {
                issues.Add(new("adc2_wifi", $"GPIO {pin} uses ADC2, which conflicts with Wi-Fi on classic ESP32.", true));
            }

            if (occupied.TryGetValue(pin, out var names))
            {
                issues.Add(new("pin_in_use", $"GPIO {pin} is already used by {string.Join(", ", names)}.", true));
            }
        }

        if (pins.Where(pin => pin >= 0).GroupBy(pin => pin).Any(group => group.Count() > 1))
        {
            issues.Add(new("duplicate_pin", "The same GPIO is assigned more than once in this device.", true));
        }

        return issues;
    }
}

