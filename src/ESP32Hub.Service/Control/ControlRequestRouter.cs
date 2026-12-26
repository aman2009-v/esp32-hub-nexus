using System.IO.Ports;
using System.Text.Json;
using ESP32Hub.Protocol;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Runtime;

namespace ESP32Hub.Service.Control;

public sealed class ControlRequestRouter
{
    private readonly HubRuntimeState _state;
    private readonly ConfigStore _config;
    private readonly TransportCoordinator _coordinator;
    private readonly HubLog _log;

    public ControlRequestRouter(
        HubRuntimeState state,
        ConfigStore config,
        TransportCoordinator coordinator,
        HubLog log)
    {
        _state = state;
        _config = config;
        _coordinator = coordinator;
        _log = log;
    }

    public async Task<ControlResponse> RouteAsync(
        ControlRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = request.Operation switch
            {
                "service.ping" => JsonDefaults.ToElement(new
                {
                    version = HubConstants.ProductVersion,
                    protocol = HubConstants.ProtocolVersion,
                }),
                "status.get" => JsonDefaults.ToElement(_state.Status),
                "devices.list" => JsonDefaults.ToElement(_state.Devices),
                "wifi.status" => JsonDefaults.ToElement(_state.Wifi),
                "rfid.status" => JsonDefaults.ToElement(_state.Rfid),
                "config.get" => JsonDefaults.ToElement(_config.Current),
                "serial.ports" => JsonDefaults.ToElement(SerialPort.GetPortNames().Order().ToArray()),
                "diagnostics.logs" => JsonDefaults.ToElement(_log.Recent(GetInt(request.Arguments, "count", 250))),
                "config.save" => await SaveConfigAsync(request.Arguments, cancellationToken),
                "transport.reconnect" => RequestReconnect(request.Arguments),
                "device.upsert" => await UpsertDeviceAsync(request.Arguments, cancellationToken),
                "device.delete" => await ForwardAsync("device.delete", request.Arguments, cancellationToken),
                "device.enable" => await ForwardAsync("device.enable", request.Arguments, cancellationToken),
                "device.write" => await ForwardAsync("device.write", request.Arguments, cancellationToken),
                "wifi.scan" => await ForwardAsync("wifi.scan", request.Arguments, cancellationToken),
                "wifi.configure" => await ConfigureWifiAsync(request.Arguments, cancellationToken),
                "rfid.read" => await ForwardAsync("rfid.read", request.Arguments, cancellationToken),
                "rfid.write" => await WriteRfidAsync(request.Arguments, cancellationToken),
                "firmware.restart" => await ForwardAsync("system.restart", request.Arguments, cancellationToken),
                "firmware.raw" => await ForwardAsync("firmware.raw", request.Arguments, cancellationToken),
                _ => throw new HubCommandException(new HubError(
                    "unknown_operation",
                    $"Unknown control operation '{request.Operation}'.",
                    "ControlRouter")),
            };

            return new ControlResponse(request.Id, true, request.Operation, data);
        }
        catch (HubCommandException ex)
        {
            _log.Warning("ControlRouter", "command_rejected", ex.Error.Message, new
            {
                request.Operation,
                ex.Error.Code,
                ex.Error.SuggestedAction,
            }, correlationId: request.Id);
            return new ControlResponse(
                request.Id,
                false,
                request.Operation,
                JsonDefaults.EmptyObject(),
                ex.Error);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            var error = new HubError(
                "operation_failed",
                ex.Message,
                "ControlRouter",
                ex.GetType().Name,
                "Open Diagnostics for transport and firmware details.");
            _log.Error("ControlRouter", "operation_failed", "Control request failed.", ex, new
            {
                request.Operation,
            }, request.Id);
            return new ControlResponse(
                request.Id,
                false,
                request.Operation,
                JsonDefaults.EmptyObject(),
                error);
        }
    }

    private async Task<JsonElement> SaveConfigAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var config = arguments.TryGetProperty("config", out var node)
            ? node.Deserialize<HubServiceConfig>(JsonDefaults.Options)
            : arguments.Deserialize<HubServiceConfig>(JsonDefaults.Options);
        if (config is null)
        {
            throw new HubCommandException(new HubError(
                "invalid_config",
                "A valid service configuration is required.",
                "ControlRouter"));
        }

        await _config.SaveAsync(config, cancellationToken);
        _coordinator.ApplyConfiguration("Service configuration changed.");
        return JsonDefaults.ToElement(new { saved = true });
    }

    private JsonElement RequestReconnect(JsonElement arguments)
    {
        _coordinator.RequestReconnect(GetString(arguments, "reason", "Requested by Hub Manager."));
        return JsonDefaults.ToElement(new { accepted = true });
    }

    private async Task<JsonElement> UpsertDeviceAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var device = arguments.TryGetProperty("device", out var node)
            ? node.Deserialize<DeviceDefinition>(JsonDefaults.Options)
            : null;
        if (device is null || string.IsNullOrWhiteSpace(device.Name))
        {
            throw new HubCommandException(new HubError(
                "invalid_device",
                "Device name and type are required.",
                "ControlRouter"));
        }

        if (device.Name.Contains('|') || device.Name.Length > 48)
        {
            throw new HubCommandException(new HubError(
                "invalid_device_name",
                "Device names must be 1-48 characters and cannot contain '|'.",
                "ControlRouter"));
        }

        var issues = PinValidation.Validate(device.Type, device.Pins, _state.Devices, device.Id);
        var blocking = issues.Where(issue => issue.IsBlocking).ToArray();
        if (blocking.Length > 0)
        {
            throw new HubCommandException(new HubError(
                "unsafe_pin_configuration",
                string.Join(" ", blocking.Select(issue => issue.Message)),
                "PinValidation",
                JsonSerializer.Serialize(issues, JsonDefaults.Options),
                "Choose safe, unused GPIO pins in Device Setup."));
        }

        var exists = _state.Devices.Any(item =>
            string.Equals(item.Id, device.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Name, device.Name, StringComparison.OrdinalIgnoreCase));
        return await _coordinator.SendCommandAsync(
            "device.upsert",
            new { device, exists },
            cancellationToken);
    }

    private async Task<JsonElement> ConfigureWifiAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var ssid = GetString(arguments, "ssid");
        var password = GetString(arguments, "password");
        var hostname = GetString(arguments, "hostname", "esp32-hub");
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Length > 32)
        {
            throw new HubCommandException(new HubError(
                "invalid_ssid",
                "Wi-Fi network name must contain 1-32 characters.",
                "WifiProvisioning"));
        }

        if (password.Length is > 0 and < 8 || password.Length > 63)
        {
            throw new HubCommandException(new HubError(
                "invalid_wifi_password",
                "Wi-Fi password must be empty for an open network or contain 8-63 characters.",
                "WifiProvisioning"));
        }

        _log.Info("WifiProvisioning", "wifi_config_requested", "Wi-Fi configuration was requested.", new
        {
            ssid,
            hostname,
            password = "[REDACTED]",
        });
        var result = await _coordinator.SendCommandAsync(
            "wifi.configure",
            new { ssid, password, hostname },
            cancellationToken);
        await Task.Delay(120, cancellationToken);
        try
        {
            await _coordinator.SendCommandWithoutReplyAsync(
                "system.restart",
                null,
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _log.Warning(
                "WifiProvisioning",
                "firmware_restart_send_failed",
                "Wi-Fi was saved, but the automatic ESP32 restart command could not be sent.",
                new { Error = ex.GetBaseException().Message });
        }

        // The firmware restart closes the current transport naturally.  Do not
        // cancel the service session from the control pipe: that was the source
        // of the permanent 'Connecting' state after a settings change.
        _coordinator.ApplyConfiguration("ESP32 Wi-Fi settings applied.");
        return result;
    }

    private async Task<JsonElement> WriteRfidAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var block = GetInt(arguments, "block", 4);
        if (block is < 1 or > 63 || (block + 1) % 4 == 0)
        {
            throw new HubCommandException(new HubError(
                "protected_rfid_block",
                "Choose a data block from 1-63; sector trailer blocks cannot be written.",
                "Rfid"));
        }

        var hex = GetString(arguments, "hex")
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 32 || !hex.All(Uri.IsHexDigit))
        {
            throw new HubCommandException(new HubError(
                "invalid_rfid_payload",
                "RFID writes require exactly 16 bytes (32 hexadecimal characters).",
                "Rfid"));
        }

        var spaced = string.Join(' ', Enumerable.Range(0, 16).Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
        return await _coordinator.SendCommandAsync(
            "rfid.write",
            new { block, hex = spaced },
            cancellationToken);
    }

    private Task<JsonElement> ForwardAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken) =>
        _coordinator.SendCommandAsync(operation, arguments, cancellationToken);

    private static int GetInt(JsonElement data, string name, int fallback) =>
        data.TryGetProperty(name, out var node) && node.TryGetInt32(out var value)
            ? value
            : fallback;

    private static string GetString(JsonElement data, string name, string fallback = "") =>
        data.TryGetProperty(name, out var node) ? node.GetString() ?? fallback : fallback;
}
