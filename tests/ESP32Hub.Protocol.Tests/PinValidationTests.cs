using ESP32Hub.Protocol;

namespace ESP32Hub.Protocol.Tests;

[TestClass]
public sealed class PinValidationTests
{
    [TestMethod]
    public void OutputOnInputOnlyPin_IsBlocked()
    {
        var issues = PinValidation.Validate(DeviceType.Led, [34], []);

        Assert.IsTrue(issues.Any(issue => issue.Code == "input_only" && issue.IsBlocking));
    }

    [TestMethod]
    public void AnalogOnAdc2Pin_WithWifi_IsBlocked()
    {
        var issues = PinValidation.Validate(DeviceType.Potentiometer, [27], []);

        Assert.IsTrue(issues.Any(issue => issue.Code == "adc2_wifi" && issue.IsBlocking));
    }

    [TestMethod]
    public void PinAlreadyUsedByOtherDevice_IsBlocked()
    {
        var existing = new[]
        {
            new DeviceDefinition(
                "one",
                "Existing LED",
                DeviceType.Led,
                [26],
                true,
                JsonDefaults.EmptyObject()),
        };

        var issues = PinValidation.Validate(DeviceType.Button, [26], existing, "new");

        Assert.IsTrue(issues.Any(issue =>
            issue.Code == "pin_in_use" &&
            issue.Message.Contains("Existing LED", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void EditingDevice_DoesNotConflictWithItself()
    {
        var existing = new[]
        {
            new DeviceDefinition(
                "one",
                "Existing LED",
                DeviceType.Led,
                [26],
                true,
                JsonDefaults.EmptyObject()),
        };

        var issues = PinValidation.Validate(DeviceType.Led, [26], existing, "ONE");

        Assert.IsFalse(issues.Any(issue => issue.Code == "pin_in_use"));
    }

    [TestMethod]
    public void Rc522SuggestedPins_ExposeBootWarningButRemainSelectable()
    {
        var template = DeviceTemplates.Get(DeviceType.Rc522);
        var issues = PinValidation.Validate(DeviceType.Rc522, template.SuggestedPins, []);

        Assert.IsTrue(issues.Any(issue => issue.Code == "strapping_pin" && !issue.IsBlocking));
        Assert.IsFalse(issues.Any(issue => issue.IsBlocking));
    }
}
