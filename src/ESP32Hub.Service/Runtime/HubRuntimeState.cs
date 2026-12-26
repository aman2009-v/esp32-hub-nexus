using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Runtime;

public sealed class HubRuntimeState
{
    private readonly object _gate = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private TransportStatus _transport = new(
        TransportKind.None,
        ConnectionPhase.Searching,
        "",
        "Waiting for a transport.",
        DateTimeOffset.UtcNow);
    private FirmwareCapabilities? _capabilities;
    private DateTimeOffset? _lastMessageAt;
    private string _lastError = "";
    private int _legacyClients;
    private List<DeviceDefinition> _devices = [];
    private WifiSettings _wifi = new("", "esp32-hub", false, false, "", 0, "", false);
    private RfidStatus _rfid = new(false, false, "", "", "", null);

    public event Action<HubStatus>? StatusChanged;
    public event Action<HubEvent>? HubEventReceived;
    public event Action<IReadOnlyList<DeviceDefinition>>? DevicesChanged;
    public event Action<WifiSettings>? WifiChanged;
    public event Action<RfidStatus>? RfidChanged;

    public HubStatus Status
    {
        get
        {
            lock (_gate)
            {
                return SnapshotStatus();
            }
        }
    }

    public IReadOnlyList<DeviceDefinition> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices.ToArray();
            }
        }
    }

    public WifiSettings Wifi
    {
        get
        {
            lock (_gate)
            {
                return _wifi;
            }
        }
    }

    public RfidStatus Rfid
    {
        get
        {
            lock (_gate)
            {
                return _rfid;
            }
        }
    }

    public void SetTransport(TransportStatus status, string lastError = "")
    {
        HubStatus snapshot;
        lock (_gate)
        {
            _transport = status;
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                _lastError = lastError;
            }
            else if (status.Phase == ConnectionPhase.Online)
            {
                _lastError = "";
            }

            snapshot = SnapshotStatus();
        }

        StatusChanged?.Invoke(snapshot);
    }

    public void SetCapabilities(FirmwareCapabilities capabilities)
    {
        HubStatus snapshot;
        lock (_gate)
        {
            _capabilities = capabilities;
            snapshot = SnapshotStatus();
        }

        StatusChanged?.Invoke(snapshot);
    }

    public void MarkFirmwareMessage()
    {
        lock (_gate)
        {
            _lastMessageAt = DateTimeOffset.UtcNow;
        }
    }

    public void SetLegacyClientCount(int count)
    {
        HubStatus snapshot;
        lock (_gate)
        {
            _legacyClients = Math.Max(0, count);
            snapshot = SnapshotStatus();
        }

        StatusChanged?.Invoke(snapshot);
    }

    public void SetDevices(IEnumerable<DeviceDefinition> devices)
    {
        IReadOnlyList<DeviceDefinition> snapshot;
        lock (_gate)
        {
            _devices = devices
                .GroupBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            snapshot = _devices.ToArray();
        }

        DevicesChanged?.Invoke(snapshot);
    }

    public void SetWifi(WifiSettings settings)
    {
        lock (_gate)
        {
            _wifi = settings;
        }

        WifiChanged?.Invoke(settings);
    }

    public void SetRfid(RfidStatus status)
    {
        lock (_gate)
        {
            _rfid = status;
        }

        RfidChanged?.Invoke(status);
    }

    public void Publish(HubEvent hubEvent)
    {
        MarkFirmwareMessage();
        if (hubEvent.Name == "rfid.uid" &&
            hubEvent.Data.TryGetProperty("uid", out var uidNode))
        {
            var uid = HubWireProtocol.NormalizeUid(uidNode.GetString() ?? "");
            RfidStatus status;
            lock (_gate)
            {
                _rfid = _rfid with
                {
                    LastUid = uid,
                    LastScanAt = hubEvent.Timestamp,
                };
                status = _rfid;
            }

            RfidChanged?.Invoke(status);
        }

        HubEventReceived?.Invoke(hubEvent);
    }

    private HubStatus SnapshotStatus() => new(
        _transport.Phase,
        _transport,
        _capabilities,
        _startedAt,
        _lastMessageAt,
        _legacyClients,
        _lastError,
        HubConstants.ProductVersion);
}
