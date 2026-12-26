using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ESP32Hub.Protocol;

public static class HubWireProtocol
{
    public static string NewId() => Guid.NewGuid().ToString("N");

    public static string EncodeRequest(string operation, object? arguments = null, string? id = null)
    {
        var payload = new
        {
            v = HubConstants.ProtocolVersion,
            type = "command",
            id = id ?? NewId(),
            name = operation,
            data = arguments ?? new { },
        };
        return JsonSerializer.Serialize(payload, JsonDefaults.Options);
    }

    public static bool TryDecodeFirmware(string line, out FirmwareEnvelope? envelope, out HubError? error)
    {
        envelope = null;
        error = null;

        if (Encoding.UTF8.GetByteCount(line) > HubConstants.MaxWireMessageBytes)
        {
            error = new HubError("message_too_large", "Firmware message exceeded the size limit.", "Protocol");
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var version = root.TryGetProperty("v", out var v) ? v.GetInt32() : 0;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            var id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
            var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var device = root.TryGetProperty("device", out var d) ? d.GetString() ?? "" : "";
            bool? ok = root.TryGetProperty("ok", out var o) ? o.GetBoolean() : null;
            var data = root.TryGetProperty("data", out var dataNode)
                ? dataNode.Clone()
                : JsonDefaults.EmptyObject();
            HubError? embeddedError = null;
            if (root.TryGetProperty("error", out var errorNode) &&
                errorNode.ValueKind == JsonValueKind.Object)
            {
                embeddedError = errorNode.Deserialize<HubError>(JsonDefaults.Options);
            }

            envelope = new FirmwareEnvelope(
                version,
                type,
                id,
                name,
                device,
                ok,
                data,
                embeddedError);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            error = new HubError("invalid_json", "Firmware sent malformed JSON.", "Protocol", ex.Message);
            return false;
        }
    }

    public static bool TryDecodeControlRequest(string line, out ControlRequest? request, out HubError? error)
    {
        request = null;
        error = null;
        if (Encoding.UTF8.GetByteCount(line) > HubConstants.MaxWireMessageBytes)
        {
            error = new HubError("message_too_large", "Control request exceeded the size limit.", "ControlPipe");
            return false;
        }

        try
        {
            request = JsonSerializer.Deserialize<ControlRequest>(line, JsonDefaults.Options);
            if (request is null || string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Operation))
            {
                error = new HubError("invalid_request", "Request ID and operation are required.", "ControlPipe");
                request = null;
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = new HubError("invalid_json", "Control request was not valid JSON.", "ControlPipe", ex.Message);
            return false;
        }
    }

    public static string EncodeControlResponse(ControlResponse response) =>
        JsonSerializer.Serialize(new
        {
            type = "response",
            id = response.Id,
            ok = response.Ok,
            operation = response.Operation,
            data = response.Data,
            error = response.Error,
        }, JsonDefaults.Options);

    public static string EncodeControlEvent(ControlEvent notification) =>
        JsonSerializer.Serialize(new
        {
            type = "event",
            @event = notification.Event,
            data = notification.Data,
            timestamp = notification.Timestamp,
        }, JsonDefaults.Options);

    public static bool TryParseLegacyLine(string line, TransportKind transport, out HubEvent? hubEvent)
    {
        hubEvent = null;
        if (!line.StartsWith("DATA|", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = line.Split('|');
        if (parts.Length < 4)
        {
            return false;
        }

        var device = parts[1];
        var kind = parts[2];
        object payload = kind switch
        {
            "ANALOG" or "DIGITAL" or "BUTTON" when
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) =>
                new { value },
            "RFID_UID" => new { uid = NormalizeUid(parts[3]) },
            _ => new { value = string.Join('|', parts.Skip(3)) },
        };

        var name = kind switch
        {
            "ANALOG" => "device.analog",
            "DIGITAL" => "device.digital",
            "BUTTON" => "device.button",
            "RFID_UID" => "rfid.uid",
            _ => "device.data",
        };

        hubEvent = new HubEvent(
            name,
            device,
            JsonDefaults.ToElement(payload),
            DateTimeOffset.UtcNow,
            transport);
        return true;
    }

    public static string ToLegacyEvent(HubEvent hubEvent)
    {
        static string Get(JsonElement data, string property)
        {
            if (!data.TryGetProperty(property, out var node))
            {
                return "";
            }

            return node.ValueKind == JsonValueKind.String
                ? node.GetString() ?? ""
                : node.GetRawText();
        }

        return hubEvent.Name switch
        {
            "rfid.uid" => $"DATA|{hubEvent.Device}|RFID_UID|{NormalizeUid(Get(hubEvent.Data, "uid"))}",
            "device.analog" => $"DATA|{hubEvent.Device}|ANALOG|{Get(hubEvent.Data, "value")}",
            "device.digital" => $"DATA|{hubEvent.Device}|DIGITAL|{Get(hubEvent.Data, "value")}",
            "device.button" => $"DATA|{hubEvent.Device}|BUTTON|{Get(hubEvent.Data, "value")}",
            _ => $"EVENT|{hubEvent.Device}|{hubEvent.Name}|{hubEvent.Data.GetRawText()}",
        };
    }

    public static string NormalizeUid(string value) =>
        string.Join(
            ':',
            value.Trim()
                .Replace("-", ":", StringComparison.Ordinal)
                .Replace(" ", ":", StringComparison.Ordinal)
                .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => part.PadLeft(2, '0').ToUpperInvariant()));
}

