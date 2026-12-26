using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ESP32Hub.Protocol;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Transports;

namespace ESP32Hub.Service.Runtime;

public sealed class FirmwareSession
{
    private readonly HubRuntimeState _state;
    private readonly HubLog _log;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FirmwareEnvelope>> _pending = new();
    private readonly SemaphoreSlim _transportGate = new(1, 1);
    private readonly object _legacyDeviceGate = new();
    private IHubTransport? _transport;
    private FirmwareCapabilities? _capabilities;
    private List<DeviceDefinition>? _legacyDeviceBuffer;
    private TaskCompletionSource<FirmwareCapabilities>? _handshake;
    private TaskCompletionSource<bool>? _legacyHandshake;
    private int _sawV2Envelope;

    public FirmwareSession(HubRuntimeState state, HubLog log)
    {
        _state = state;
        _log = log;
    }

    public FirmwareCapabilities? Capabilities => _capabilities;

    public async Task RunAsync(
        IHubTransport transport,
        TimeSpan handshakeTimeout,
        CancellationToken cancellationToken)
    {
        await _transportGate.WaitAsync(cancellationToken);
        _transport = transport;
        _capabilities = null;
        _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _legacyHandshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _sawV2Envelope, 0);
        _transportGate.Release();

        var reader = ReadLoopAsync(transport, cancellationToken);
        try
        {
            var helloRequest = HubWireProtocol.EncodeRequest("system.hello", new
            {
                client = "ESP32HubService",
                protocol = HubConstants.ProtocolVersion,
                wants = new[] { "capabilities", "devices", "wifi", "rfid" },
            });
            var handshakeTimer = Stopwatch.StartNew();
            await transport.WriteLineAsync(helloRequest, cancellationToken);

            await Task.Delay(200, cancellationToken);
            await transport.WriteLineAsync("PING", cancellationToken);
            await transport.WriteLineAsync("LIST", cancellationToken);
            await transport.WriteLineAsync("RFID_STATUS", cancellationToken);

            FirmwareCapabilities capabilities;
            var initialGrace = TimeSpan.FromMilliseconds(
                Math.Min(handshakeTimeout.TotalMilliseconds, 600));
            var firstResult = await Task.WhenAny(
                _handshake.Task,
                Task.Delay(initialGrace, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();

            if (firstResult == _handshake.Task)
            {
                capabilities = await _handshake.Task;
            }
            else if (_legacyHandshake.Task.IsCompleted &&
                     Volatile.Read(ref _sawV2Envelope) == 0)
            {
                capabilities = FirmwareCapabilities.Legacy;
            }
            else
            {
                if (Volatile.Read(ref _sawV2Envelope) != 0)
                {
                    _log.Debug(
                        "Firmware",
                        "v2_hello_retry",
                        "Protocol v2 traffic was detected; retrying the capabilities handshake.",
                        new { transport.Kind, transport.Endpoint });
                    await transport.WriteLineAsync(helloRequest, cancellationToken);
                }

                var remaining = handshakeTimeout - handshakeTimer.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    var finalResult = await Task.WhenAny(
                        _handshake.Task,
                        Task.Delay(remaining, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (finalResult == _handshake.Task)
                    {
                        capabilities = await _handshake.Task;
                    }
                    else if (_legacyHandshake.Task.IsCompleted)
                    {
                        capabilities = FirmwareCapabilities.Legacy;
                    }
                    else
                    {
                        throw new IOException(
                            $"{transport.Kind} endpoint {transport.Endpoint} did not complete the Hub handshake.");
                    }
                }
                else if (_legacyHandshake.Task.IsCompleted)
                {
                    capabilities = FirmwareCapabilities.Legacy;
                }
                else
                {
                    throw new IOException(
                        $"{transport.Kind} endpoint {transport.Endpoint} did not complete the Hub handshake.");
                }
            }

            _capabilities = capabilities;
            _state.SetCapabilities(capabilities);
            _state.SetTransport(new TransportStatus(
                transport.Kind,
                ConnectionPhase.Online,
                transport.Endpoint,
                capabilities.IsLegacy
                    ? $"Legacy firmware {capabilities.FirmwareVersion}"
                    : $"Firmware {capabilities.FirmwareVersion}, protocol v{capabilities.ProtocolVersion}",
                DateTimeOffset.UtcNow));
            _log.Info("Firmware", "handshake_complete", "Firmware handshake completed.", new
            {
                transport.Kind,
                transport.Endpoint,
                capabilities.ProtocolVersion,
                capabilities.FirmwareVersion,
                capabilities.Board,
                capabilities.DeviceId,
                capabilities.IsLegacy,
            });

            await reader;
        }
        finally
        {
            foreach (var pending in _pending.Values)
            {
                pending.TrySetException(new IOException("Firmware transport disconnected."));
            }

            _pending.Clear();
            await _transportGate.WaitAsync(CancellationToken.None);
            if (ReferenceEquals(_transport, transport))
            {
                _transport = null;
                _capabilities = null;
                var current = _state.Status.Transport;
                if (current.Phase == ConnectionPhase.Online &&
                    current.Kind == transport.Kind &&
                    string.Equals(current.Endpoint, transport.Endpoint, StringComparison.OrdinalIgnoreCase))
                {
                    _state.SetTransport(
                        current with
                        {
                            Phase = ConnectionPhase.Offline,
                            Detail = "The firmware command session ended; reconnecting.",
                            ChangedAt = DateTimeOffset.UtcNow,
                        },
                        "The firmware command session ended unexpectedly.");
                }
            }

            _transportGate.Release();
        }
    }

    public async Task<JsonElement> SendCommandAsync(
        string operation,
        object? arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        IHubTransport transport;
        FirmwareCapabilities? capabilities;
        await _transportGate.WaitAsync(cancellationToken);
        try
        {
            transport = _transport ?? throw new InvalidOperationException("No ESP32 transport is online.");
            capabilities = _capabilities;
        }
        finally
        {
            _transportGate.Release();
        }

        if (capabilities?.IsLegacy == true)
        {
            return await SendLegacyCommandAsync(transport, operation, arguments, cancellationToken);
        }

        var id = HubWireProtocol.NewId();
        var completion = new TaskCompletionSource<FirmwareEnvelope>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("Could not reserve a command correlation ID.");
        }

        try
        {
            await transport.WriteLineAsync(
                HubWireProtocol.EncodeRequest(operation, arguments, id),
                cancellationToken);
            var response = await completion.Task.WaitAsync(timeout, cancellationToken);
            if (response.Ok != true)
            {
                var firmwareError = response.Error
                    ?? new HubError("firmware_rejected", "Firmware rejected the command.", "Firmware");
                throw new HubCommandException(firmwareError);
            }

            return response.Data;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task SendCommandWithoutReplyAsync(
        string operation,
        object? arguments,
        CancellationToken cancellationToken)
    {
        IHubTransport transport;
        await _transportGate.WaitAsync(cancellationToken);
        try
        {
            transport = _transport
                ?? throw new InvalidOperationException("No ESP32 transport is online.");
        }
        finally
        {
            _transportGate.Release();
        }

        await transport.WriteLineAsync(
            HubWireProtocol.EncodeRequest(operation, arguments),
            cancellationToken);
    }

    private async Task<JsonElement> SendLegacyCommandAsync(
        IHubTransport transport,
        string operation,
        object? arguments,
        CancellationToken cancellationToken)
    {
        var data = arguments is null
            ? JsonDefaults.EmptyObject()
            : JsonSerializer.SerializeToElement(arguments, JsonDefaults.Options);

        string command = operation switch
        {
            "devices.list" => "LIST",
            "rfid.status" => "RFID_STATUS",
            "rfid.read" => $"RFID_READ_BLOCK|{GetInt(data, "block", 4)}",
            "rfid.write" =>
                $"RFID_WRITE_BLOCK|{GetInt(data, "block", 4)}|{GetString(data, "hex")}",
            "device.delete" => $"DELETE|{GetString(data, "name")}",
            "device.enable" =>
                $"ENABLE|{GetString(data, "name")}|{(GetBool(data, "enabled") ? 1 : 0)}",
            "device.write" =>
                $"WRITE|{GetString(data, "name")}|{GetInt(data, "value", 0)}",
            "device.upsert" => BuildLegacyDeviceCommand(data),
            "firmware.raw" => GetString(data, "command"),
            "wifi.status" or "wifi.scan" or "wifi.configure" =>
                throw new HubCommandException(new HubError(
                    "unsupported_by_legacy_firmware",
                    "Wi-Fi provisioning requires ESP32 Hub firmware protocol v2.",
                    "Firmware",
                    "",
                    "Upload the firmware included in NEW, then reconnect by USB.")),
            _ => throw new HubCommandException(new HubError(
                "unsupported_by_legacy_firmware",
                $"Operation '{operation}' is not available on legacy firmware.",
                "Firmware")),
        };

        await transport.WriteLineAsync(command, cancellationToken);
        _log.Info("Firmware", "legacy_command_sent", "Sent a legacy firmware command.", new
        {
            Operation = operation,
            transport.Kind,
        });

        if (operation == "devices.list")
        {
            await Task.Delay(300, cancellationToken);
            return JsonDefaults.ToElement(_state.Devices);
        }

        return JsonDefaults.ToElement(new { accepted = true, legacy = true });
    }

    private async Task ReadLoopAsync(IHubTransport transport, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await transport.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                throw new IOException($"{transport.Kind} transport closed.");
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            _state.MarkFirmwareMessage();
            _log.Debug("Firmware", "rx", "Firmware message received.", new
            {
                transport.Kind,
                Line = RedactWireLine(line),
            });

            HubError? parseError = null;
            if (line.StartsWith('{') &&
                HubWireProtocol.TryDecodeFirmware(line, out var envelope, out parseError) &&
                envelope is not null)
            {
                HandleV2Envelope(envelope, transport.Kind);
                continue;
            }

            if (line.StartsWith('{') && parseError is not null)
            {
                _log.Warning("Protocol", "firmware_json_invalid", parseError.Message, new
                {
                    parseError.Code,
                    parseError.Detail,
                    transport.Kind,
                });
                continue;
            }

            HandleLegacyLine(line, transport.Kind);
        }
    }

    private void HandleV2Envelope(FirmwareEnvelope envelope, TransportKind transport)
    {
        Interlocked.Exchange(ref _sawV2Envelope, 1);

        if (envelope.Type == "response" && !string.IsNullOrWhiteSpace(envelope.Id))
        {
            if (envelope.Name == "system.hello" && envelope.Ok == true)
            {
                var capabilities = envelope.Data.Deserialize<FirmwareCapabilities>(JsonDefaults.Options);
                if (capabilities is not null)
                {
                    _handshake?.TrySetResult(capabilities);
                }
            }

            if (_pending.TryGetValue(envelope.Id, out var completion))
            {
                completion.TrySetResult(envelope);
            }

            return;
        }

        if (envelope.Type is not ("event" or "state"))
        {
            return;
        }

        switch (envelope.Name)
        {
            case "system.capabilities":
            {
                var capabilities = envelope.Data.Deserialize<FirmwareCapabilities>(JsonDefaults.Options);
                if (capabilities is not null)
                {
                    _handshake?.TrySetResult(capabilities);
                }

                break;
            }
            case "devices.snapshot":
            {
                var devices = envelope.Data.Deserialize<List<DeviceDefinition>>(JsonDefaults.Options);
                if (devices is not null)
                {
                    _state.SetDevices(devices);
                }

                break;
            }
            case "wifi.status":
            {
                var wifi = envelope.Data.Deserialize<WifiSettings>(JsonDefaults.Options);
                if (wifi is not null)
                {
                    _state.SetWifi(wifi);
                }

                break;
            }
            case "rfid.status":
            {
                var rfid = envelope.Data.Deserialize<RfidStatus>(JsonDefaults.Options);
                if (rfid is not null)
                {
                    _state.SetRfid(rfid);
                }

                break;
            }
            default:
            {
                _state.Publish(new HubEvent(
                    envelope.Name,
                    envelope.Device,
                    envelope.Data,
                    DateTimeOffset.UtcNow,
                    transport,
                    envelope.Id));
                break;
            }
        }
    }

    private void HandleLegacyLine(string line, TransportKind transport)
    {
        if (line is "ESP32:PONG" or "ESP32:READY" or "BEGIN|DEVICES" ||
            line.StartsWith("RFID|", StringComparison.Ordinal) ||
            line.StartsWith("DEVICE|", StringComparison.Ordinal))
        {
            _legacyHandshake?.TrySetResult(true);
        }

        if (line == "BEGIN|DEVICES")
        {
            lock (_legacyDeviceGate)
            {
                _legacyDeviceBuffer = [];
            }

            return;
        }

        if (line.StartsWith("DEVICE|", StringComparison.Ordinal))
        {
            var parts = line.Split('|');
            if (parts.Length >= 9)
            {
                var type = ParseLegacyDeviceType(parts[2]);
                var pins = parts.Skip(3).Take(5)
                    .Select(value => int.TryParse(value, out var pin) ? pin : -1)
                    .ToArray();
                var device = new DeviceDefinition(
                    parts[1],
                    parts[1],
                    type,
                    pins,
                    parts[8] == "1",
                    JsonDefaults.EmptyObject());
                lock (_legacyDeviceGate)
                {
                    _legacyDeviceBuffer?.Add(device);
                }
            }

            return;
        }

        if (line == "END|DEVICES")
        {
            List<DeviceDefinition>? devices;
            lock (_legacyDeviceGate)
            {
                devices = _legacyDeviceBuffer;
                _legacyDeviceBuffer = null;
            }

            if (devices is not null)
            {
                _state.SetDevices(devices);
            }

            return;
        }

        if (line.StartsWith("RFID|READY|", StringComparison.Ordinal))
        {
            var parts = line.Split('|');
            _state.SetRfid(new RfidStatus(
                true,
                true,
                parts.ElementAtOrDefault(2) ?? "rfid",
                parts.ElementAtOrDefault(3) ?? "",
                _state.Rfid.LastUid,
                _state.Rfid.LastScanAt));
            return;
        }

        if (line.StartsWith("RFID|OFFLINE", StringComparison.Ordinal) ||
            line.StartsWith("RFID|ERROR|", StringComparison.Ordinal))
        {
            _state.SetRfid(_state.Rfid with { Ready = false });
            return;
        }

        if (HubWireProtocol.TryParseLegacyLine(line, transport, out var hubEvent) &&
            hubEvent is not null)
        {
            _state.Publish(hubEvent);
            return;
        }

        _state.Publish(new HubEvent(
            "firmware.raw",
            "",
            JsonDefaults.ToElement(new { line }),
            DateTimeOffset.UtcNow,
            transport));
    }

    private static DeviceType ParseLegacyDeviceType(string value) =>
        value.ToUpperInvariant() switch
        {
            "POT" => DeviceType.Potentiometer,
            "BUTTON" => DeviceType.Button,
            "LED" => DeviceType.Led,
            "RGB_LED" => DeviceType.RgbLed,
            "BUZZER" => DeviceType.Buzzer,
            "DIGITAL_IN" => DeviceType.DigitalInput,
            "DIGITAL_OUT" => DeviceType.DigitalOutput,
            "RC522" => DeviceType.Rc522,
            "PIR" => DeviceType.Pir,
            "IR_SENSOR" => DeviceType.IrSensor,
            "LDR" => DeviceType.Ldr,
            _ => DeviceType.DigitalInput,
        };

    private static string BuildLegacyDeviceCommand(JsonElement data)
    {
        var device = data.TryGetProperty("device", out var deviceNode)
            ? deviceNode.Deserialize<DeviceDefinition>(JsonDefaults.Options)
            : null;
        if (device is null)
        {
            throw new HubCommandException(new HubError(
                "invalid_device",
                "A valid device definition is required.",
                "ControlRouter"));
        }

        var pins = device.Pins.Concat(Enumerable.Repeat(-1, 5)).Take(5);
        var operation = GetBool(data, "exists") ? "UPDATE" : "ADD";
        return $"{operation}|{device.Name}|{ToLegacyDeviceType(device.Type)}|" +
               $"{string.Join('|', pins)}|{(device.Enabled ? 1 : 0)}";
    }

    private static string ToLegacyDeviceType(DeviceType type) =>
        type switch
        {
            DeviceType.Potentiometer => "POT",
            DeviceType.Button => "BUTTON",
            DeviceType.Led => "LED",
            DeviceType.RgbLed => "RGB_LED",
            DeviceType.Buzzer => "BUZZER",
            DeviceType.DigitalInput => "DIGITAL_IN",
            DeviceType.DigitalOutput => "DIGITAL_OUT",
            DeviceType.Rc522 => "RC522",
            DeviceType.Pir => "PIR",
            DeviceType.IrSensor => "IR_SENSOR",
            DeviceType.Ldr => "LDR",
            _ => "DIGITAL_IN",
        };

    private static int GetInt(JsonElement data, string name, int fallback) =>
        data.TryGetProperty(name, out var node) && node.TryGetInt32(out var value)
            ? value
            : fallback;

    private static bool GetBool(JsonElement data, string name) =>
        data.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var node) ? node.GetString() ?? "" : "";

    private static string RedactWireLine(string line)
    {
        if (!line.Contains("wifi.configure", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            return line.Length <= 2048 ? line : line[..2048] + "…";
        }

        return "[REDACTED WIFI CONFIGURATION COMMAND]";
    }
}

public sealed class HubCommandException(HubError error) : Exception(error.Message)
{
    public HubError Error { get; } = error;
}
