using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ESP32Hub.Protocol;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
var cancellationToken = timeout.Token;
var pipeName = Environment.GetEnvironmentVariable("ESP32HUB_TEST_PIPE")
    ?? HubConstants.ControlPipeName;
var legacyPort = int.TryParse(
    Environment.GetEnvironmentVariable("ESP32HUB_TEST_LEGACY_PORT"),
    out var configuredLegacyPort)
        ? configuredLegacyPort
        : 15050;

await using var pipe = new NamedPipeClientStream(
    ".",
    pipeName,
    PipeDirection.InOut,
    PipeOptions.Asynchronous);
await pipe.ConnectAsync(cancellationToken);
using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true)
{
    AutoFlush = true,
    NewLine = "\n",
};

async Task<JsonElement> RequestAsync(string operation)
{
    var id = HubWireProtocol.NewId();
    var request = new ControlRequest(id, operation, JsonDefaults.EmptyObject());
    await writer.WriteLineAsync(
        JsonSerializer.Serialize(request, JsonDefaults.Options).AsMemory(),
        cancellationToken);
    while (true)
    {
        var line = await reader.ReadLineAsync(cancellationToken)
            ?? throw new IOException("Control pipe closed.");
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.TryGetProperty("type", out var typeNode) &&
            typeNode.GetString() == "response" &&
            root.GetProperty("id").GetString() == id)
        {
            if (!root.GetProperty("ok").GetBoolean())
            {
                throw new InvalidOperationException(root.GetProperty("error").GetRawText());
            }

            return root.GetProperty("data").Clone();
        }
    }
}

var statusData = await RequestAsync("status.get");
var devicesData = await RequestAsync("devices.list");
var wifiData = await RequestAsync("wifi.status");
var status = statusData.Deserialize<HubStatus>(JsonDefaults.Options)
    ?? throw new InvalidOperationException("Status response could not be decoded.");
var devices = devicesData.Deserialize<List<DeviceDefinition>>(JsonDefaults.Options) ?? [];
var wifi = wifiData.Deserialize<WifiSettings>(JsonDefaults.Options)
    ?? throw new InvalidOperationException("Wi-Fi response could not be decoded.");

using var tcp = new TcpClient();
await tcp.ConnectAsync("127.0.0.1", legacyPort, cancellationToken);
using var legacyReader = new StreamReader(tcp.GetStream(), new UTF8Encoding(false), false, 2048, true);
using var legacyWriter = new StreamWriter(tcp.GetStream(), new UTF8Encoding(false), 2048, true)
{
    AutoFlush = true,
    NewLine = "\n",
};
await legacyWriter.WriteLineAsync("GET_STATUS".AsMemory(), cancellationToken);
var legacyStatus = "";
for (var index = 0; index < 6; index++)
{
    var line = await legacyReader.ReadLineAsync(cancellationToken)
        ?? throw new IOException("Legacy API closed.");
    if (line.StartsWith("STATUS|ESP32|", StringComparison.Ordinal))
    {
        legacyStatus = line;
        break;
    }
}
if (string.IsNullOrWhiteSpace(legacyStatus))
{
    throw new InvalidOperationException("Legacy bridge did not return ESP32 status.");
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    serviceOk = true,
    phase = status.ServicePhase,
    transport = status.Transport.Kind,
    firmware = status.Capabilities?.FirmwareVersion,
    deviceCount = devices.Count,
    wifiSsid = wifi.Ssid,
    legacyStatus,
    legacyPort,
}, new JsonSerializerOptions(JsonDefaults.Options)
{
    WriteIndented = true,
}));
