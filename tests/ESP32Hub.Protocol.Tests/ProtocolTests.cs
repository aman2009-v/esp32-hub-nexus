// Public test fixture: network names and card identifiers below are synthetic dummy values.
using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Protocol.Tests;

[TestClass]
public sealed class ProtocolTests
{
    [TestMethod]
    public void NormalizeUid_AcceptsCommonSeparators()
    {
        Assert.AreEqual("0A:BB:01:02", HubWireProtocol.NormalizeUid("a-bb 1:02"));
    }

    [TestMethod]
    public void LegacyRfidLine_BecomesTypedHubEvent()
    {
        var parsed = HubWireProtocol.TryParseLegacyLine(
            "DATA|Front Reader|RFID_UID|01-02-03-04",
            TransportKind.Usb,
            out var hubEvent);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(hubEvent);
        Assert.AreEqual("rfid.uid", hubEvent.Name);
        Assert.AreEqual("01:02:03:04", hubEvent.Data.GetProperty("uid").GetString());
    }

    [TestMethod]
    public void RfidHubEvent_PreservesLegacyLoginContract()
    {
        var hubEvent = new HubEvent(
            "rfid.uid",
            "RFID Main",
            JsonDefaults.ToElement(new { uid = "01 02 03 04" }),
            DateTimeOffset.UtcNow,
            TransportKind.Wifi);

        Assert.AreEqual(
            "DATA|RFID Main|RFID_UID|01:02:03:04",
            HubWireProtocol.ToLegacyEvent(hubEvent));
    }

    [TestMethod]
    public void OversizedFirmwareMessage_IsRejectedBeforeParsing()
    {
        var parsed = HubWireProtocol.TryDecodeFirmware(
            new string('x', HubConstants.MaxWireMessageBytes + 1),
            out var envelope,
            out var error);

        Assert.IsFalse(parsed);
        Assert.IsNull(envelope);
        Assert.AreEqual("message_too_large", error?.Code);
    }

    [TestMethod]
    public void FirmwareResponse_DecodesVersionAndData()
    {
        var json = JsonSerializer.Serialize(new
        {
            v = 2,
            type = "response",
            id = "abc",
            name = "wifi.status",
            ok = true,
            data = new { ssid = "Example-Test-Network" },
        }, JsonDefaults.Options);

        var parsed = HubWireProtocol.TryDecodeFirmware(json, out var envelope, out var error);

        Assert.IsTrue(parsed, error?.Message);
        Assert.IsNotNull(envelope);
        Assert.AreEqual(2, envelope.V);
        Assert.AreEqual("Example-Test-Network", envelope.Data.GetProperty("ssid").GetString());
    }
}
