// Public test fixture: network names and card identifiers below are synthetic dummy values.
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ESP32Hub.Protocol;

var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var simulator = new FirmwareSimulator();
Console.WriteLine("ESP32 Hub firmware simulator listening on 127.0.0.1:5062");
Console.WriteLine("Press Ctrl+C to stop.");
await simulator.RunAsync(cancellation.Token);

internal sealed class FirmwareSimulator
{
    private readonly List<DeviceDefinition> _devices =
    [
        new(
            "rfid-main",
            "RFID Main",
            DeviceType.Rc522,
            [5, 22, 18, 19, 23],
            true,
            JsonDefaults.EmptyObject()),
        new(
            "volume-knob",
            "Volume Knob",
            DeviceType.Potentiometer,
            [34],
            true,
            JsonDefaults.EmptyObject()),
        new(
            "status-led",
            "Status LED",
            DeviceType.Led,
            [26],
            true,
            JsonDefaults.EmptyObject()),
    ];

    private WifiSettings _wifi = new(
        "Example-Test-Network",
        "esp32-hub",
        true,
        true,
        "192.0.2.88",
        -48,
        "WPA2",
        true);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 5062);
        listener.Start();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = HandleClientAsync(client, cancellationToken);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            var writeGate = new SemaphoreSlim(1, 1);

            async Task SendAsync(object value)
            {
                var line = JsonSerializer.Serialize(value, JsonDefaults.Options);
                await writeGate.WaitAsync(cancellationToken);
                try
                {
                    await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
                }
                finally
                {
                    writeGate.Release();
                }
            }

            async Task SendStateAsync()
            {
                await SendAsync(new
                {
                    v = 2,
                    type = "state",
                    id = "",
                    name = "devices.snapshot",
                    device = "",
                    data = _devices,
                });
                await SendAsync(new
                {
                    v = 2,
                    type = "state",
                    id = "",
                    name = "wifi.status",
                    device = "",
                    data = _wifi,
                });
                await SendAsync(new
                {
                    v = 2,
                    type = "state",
                    id = "",
                    name = "rfid.status",
                    device = "RFID Main",
                    data = new RfidStatus(true, true, "RFID Main", "0x92", "", null),
                });
            }

            var simulatedEvents = Task.Run(async () =>
            {
                var value = 1000;
                while (!cancellationToken.IsCancellationRequested && client.Connected)
                {
                    await Task.Delay(3000, cancellationToken);
                    value = value >= 3600 ? 500 : value + 350;
                    await SendAsync(new
                    {
                        v = 2,
                        type = "event",
                        id = HubWireProtocol.NewId(),
                        name = "device.analog",
                        device = "Volume Knob",
                        data = new { value },
                    });
                }
            }, cancellationToken);

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken);
                    if (line is null)
                    {
                        return;
                    }

                    if (line == "PING")
                    {
                        await writer.WriteLineAsync("ESP32:PONG");
                        continue;
                    }

                    if (!line.StartsWith('{'))
                    {
                        continue;
                    }

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var id = root.GetProperty("id").GetString() ?? "";
                    var operation = root.GetProperty("name").GetString() ?? "";
                    var data = root.TryGetProperty("data", out var node)
                        ? node
                        : JsonDefaults.EmptyObject();

                    if (operation == "system.hello")
                    {
                        var capabilities = new FirmwareCapabilities(
                            2,
                            "2.0.0-simulator",
                            "ESP32 DevKit V1",
                            "SIM-NEXUS-001",
                            ["usb", "wifi", "bluetooth"],
                            Enum.GetNames<DeviceType>(),
                            [
                                "devices.list", "device.upsert", "device.delete", "device.enable",
                                "device.write", "wifi.status", "wifi.scan", "wifi.configure",
                                "rfid.status", "rfid.read", "rfid.write", "system.restart",
                            ],
                            32,
                            true,
                            true);
                        await SendAsync(Response(id, operation, true, capabilities));
                        await SendStateAsync();
                        continue;
                    }

                    object responseData = new { accepted = true };
                    switch (operation)
                    {
                        case "devices.list":
                            responseData = _devices;
                            await SendStateAsync();
                            break;
                        case "device.upsert":
                        {
                            var device = data.GetProperty("device")
                                .Deserialize<DeviceDefinition>(JsonDefaults.Options);
                            if (device is not null)
                            {
                                _devices.RemoveAll(item =>
                                    string.Equals(item.Id, device.Id, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(item.Name, device.Name, StringComparison.OrdinalIgnoreCase));
                                _devices.Add(device);
                                responseData = device;
                                await SendStateAsync();
                            }

                            break;
                        }
                        case "device.delete":
                        {
                            var name = data.GetProperty("name").GetString() ?? "";
                            _devices.RemoveAll(item =>
                                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                            await SendStateAsync();
                            break;
                        }
                        case "device.enable":
                        {
                            var name = data.GetProperty("name").GetString() ?? "";
                            var enabled = data.GetProperty("enabled").GetBoolean();
                            var index = _devices.FindIndex(item =>
                                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                            if (index >= 0)
                            {
                                _devices[index] = _devices[index] with { Enabled = enabled };
                            }

                            await SendStateAsync();
                            break;
                        }
                        case "wifi.status":
                            responseData = _wifi;
                            break;
                        case "wifi.scan":
                            responseData = new[]
                            {
                                new WifiNetwork("Example-Test-Network", -48, true, 6),
                                new WifiNetwork("Example-Test-Hotspot", -62, true, 11),
                                new WifiNetwork("Guest", -75, false, 1),
                            };
                            break;
                        case "wifi.configure":
                        {
                            var ssid = data.GetProperty("ssid").GetString() ?? "";
                            var hostname = data.GetProperty("hostname").GetString() ?? "esp32-hub";
                            _wifi = _wifi with
                            {
                                Ssid = ssid,
                                Hostname = hostname,
                                Connected = true,
                                HasStoredPassword = true,
                            };
                            responseData = _wifi;
                            await SendStateAsync();
                            break;
                        }
                        case "rfid.status":
                            responseData = new RfidStatus(true, true, "RFID Main", "0x92", "", null);
                            break;
                        case "rfid.read":
                            responseData = new
                            {
                                block = data.GetProperty("block").GetInt32(),
                                uid = "01:02:03:04",
                                hex = "44 45 4D 4F 20 20 20 20 20 20 20 20 20 20 20 20",
                                text = "DEMO",
                            };
                            break;
                        case "rfid.write":
                        {
                            responseData = new
                            {
                                block = data.GetProperty("block").GetInt32(),
                                verified = true,
                                hex = data.GetProperty("hex").GetString() ?? "",
                            };
                            await SendAsync(new
                            {
                                v = 2,
                                type = "event",
                                id = HubWireProtocol.NewId(),
                                name = "rfid.uid",
                                device = "RFID Main",
                                data = new { uid = "01:02:03:04" },
                            });
                            break;
                        }
                    }

                    await SendAsync(Response(id, operation, true, responseData));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            finally
            {
                writeGate.Dispose();
                try
                {
                    await simulatedEvents;
                }
                catch
                {
                }
            }
        }
    }

    private static object Response(string id, string operation, bool ok, object data) => new
    {
        v = 2,
        type = "response",
        id,
        name = operation,
        device = "",
        ok,
        data,
    };
}

