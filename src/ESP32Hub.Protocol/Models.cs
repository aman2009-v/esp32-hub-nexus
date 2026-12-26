using System.Text.Json;
using System.Text.Json.Serialization;

namespace ESP32Hub.Protocol;

public static class HubConstants
{
    public const string ProductVersion = "1.0.6";
    public const int ProtocolVersion = 2;
    public const int LegacyPort = 5050;
    public const int FirmwareWifiPort = 5052;
    public const int MaxWireMessageBytes = 16 * 1024;
    public const string ControlPipeName = "ESP32Hub.Control.v2";
    public const string ServiceName = "ESP32HubService";
}

[JsonConverter(typeof(JsonStringEnumConverter<TransportKind>))]
public enum TransportKind
{
    None,
    Usb,
    Wifi,
    Bluetooth,
    Simulator,
}

[JsonConverter(typeof(JsonStringEnumConverter<ConnectionPhase>))]
public enum ConnectionPhase
{
    Stopped,
    Searching,
    Connecting,
    Handshaking,
    Online,
    Degraded,
    Offline,
}

[JsonConverter(typeof(JsonStringEnumConverter<DeviceType>))]
public enum DeviceType
{
    Potentiometer,
    Button,
    Led,
    RgbLed,
    Buzzer,
    DigitalInput,
    DigitalOutput,
    Rc522,
    Pir,
    IrSensor,
    Ldr,
}

public sealed record TransportStatus(
    TransportKind Kind,
    ConnectionPhase Phase,
    string Endpoint,
    string Detail,
    DateTimeOffset ChangedAt,
    int ReconnectAttempt = 0);

public sealed record FirmwareCapabilities(
    int ProtocolVersion,
    string FirmwareVersion,
    string Board,
    string DeviceId,
    IReadOnlyList<string> Transports,
    IReadOnlyList<string> DeviceTypes,
    IReadOnlyList<string> Commands,
    int MaxDevices,
    bool SupportsWifiProvisioning,
    bool SupportsRfidText,
    bool IsLegacy = false)
{
    public static FirmwareCapabilities Legacy { get; } = new(
        1,
        "V3 legacy",
        "ESP32",
        "legacy",
        ["usb"],
        ["POT", "BUTTON", "LED", "DIGITAL_IN", "DIGITAL_OUT", "RC522"],
        ["LIST", "ADD", "UPDATE", "DELETE", "ENABLE", "WRITE", "RFID_STATUS", "RFID_READ_BLOCK", "RFID_WRITE_BLOCK"],
        20,
        false,
        true,
        true);
}

public sealed record HubStatus(
    ConnectionPhase ServicePhase,
    TransportStatus Transport,
    FirmwareCapabilities? Capabilities,
    DateTimeOffset ServiceStartedAt,
    DateTimeOffset? LastFirmwareMessageAt,
    int ConnectedLegacyClients,
    string LastError,
    string Version);

public sealed record DeviceDefinition(
    string Id,
    string Name,
    DeviceType Type,
    IReadOnlyList<int> Pins,
    bool Enabled,
    JsonElement Settings);

public sealed record WifiSettings(
    string Ssid,
    string Hostname,
    bool Enabled,
    bool Connected,
    string IpAddress,
    int SignalDbm,
    string Security,
    bool HasStoredPassword);

public sealed record WifiNetwork(
    string Ssid,
    int SignalDbm,
    bool Secure,
    int Channel);

public sealed record RfidStatus(
    bool Configured,
    bool Ready,
    string DeviceName,
    string ReaderVersion,
    string LastUid,
    DateTimeOffset? LastScanAt);

public sealed record HubEvent(
    string Name,
    string Device,
    JsonElement Data,
    DateTimeOffset Timestamp,
    TransportKind Transport,
    string CorrelationId = "");

public sealed record ControlRequest(
    string Id,
    string Operation,
    JsonElement Arguments);

public sealed record ControlResponse(
    string Id,
    bool Ok,
    string Operation,
    JsonElement Data,
    HubError? Error = null);

public sealed record ControlEvent(
    string Event,
    JsonElement Data,
    DateTimeOffset Timestamp);

public sealed record HubError(
    string Code,
    string Message,
    string Component,
    string Detail = "",
    string SuggestedAction = "");

public sealed record FirmwareEnvelope(
    int V,
    string Type,
    string Id,
    string Name,
    string Device,
    bool? Ok,
    JsonElement Data,
    HubError? Error);

public sealed class HubServiceConfig
{
    public int SchemaVersion { get; set; } = 2;
    public List<TransportKind> TransportPriority { get; set; } =
        [TransportKind.Usb, TransportKind.Wifi, TransportKind.Bluetooth];
    public UsbTransportConfig Usb { get; set; } = new();
    public WifiTransportConfig Wifi { get; set; } = new();
    public BluetoothTransportConfig Bluetooth { get; set; } = new();
    public int LegacyPort { get; set; } = HubConstants.LegacyPort;
    public string ControlPipeName { get; set; } = HubConstants.ControlPipeName;
    public int ReconnectDelayMs { get; set; } = 1500;
    public int HandshakeTimeoutMs { get; set; } = 2500;
    public int LogRetentionDays { get; set; } = 21;
    public int LogFileSizeMb { get; set; } = 10;
    public List<DeviceDefinition> CachedDevices { get; set; } = [];
}

public sealed class UsbTransportConfig
{
    public bool Enabled { get; set; } = true;
    public string Port { get; set; } = "AUTO";
    public int BaudRate { get; set; } = 115200;
}

public sealed class WifiTransportConfig
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "esp32-hub.local";
    public int Port { get; set; } = HubConstants.FirmwareWifiPort;
    public int ConnectTimeoutMs { get; set; } = 2500;
}

public sealed class BluetoothTransportConfig
{
    public bool Enabled { get; set; } = true;
    public string Port { get; set; } = "";
    public int BaudRate { get; set; } = 115200;
}

public static class JsonDefaults
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options);

    public static JsonElement EmptyObject() =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>(), Options);
}
