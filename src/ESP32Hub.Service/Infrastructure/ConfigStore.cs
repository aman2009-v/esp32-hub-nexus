using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Infrastructure;

public sealed class ConfigStore
{
    private readonly HubPaths _paths;
    private readonly HubLog _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HubServiceConfig _current = new();

    public ConfigStore(HubPaths paths, HubLog log)
    {
        _paths = paths;
        _log = log;
    }

    public HubServiceConfig Current
    {
        get
        {
            lock (_current)
            {
                return Clone(_current);
            }
        }
    }

    public async Task<HubServiceConfig> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_paths.Config))
            {
                _current = new HubServiceConfig();
                await SaveCoreAsync(_current, cancellationToken);
                _log.Info("Config", "config_created", "Created the default service configuration.");
                return Clone(_current);
            }

            var json = await File.ReadAllTextAsync(_paths.Config, cancellationToken);
            var loaded = JsonSerializer.Deserialize<HubServiceConfig>(json, JsonDefaults.Options)
                ?? new HubServiceConfig();
            Validate(loaded);
            lock (_current)
            {
                _current = loaded;
            }

            _log.Configure(loaded.LogRetentionDays, loaded.LogFileSizeMb);
            _log.Info("Config", "config_loaded", "Loaded service configuration.", new
            {
                loaded.SchemaVersion,
                loaded.TransportPriority,
                loaded.LegacyPort,
            });
            return Clone(loaded);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var broken = _paths.Config + $".invalid-{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                File.Copy(_paths.Config, broken, true);
            }
            catch
            {
            }

            _current = new HubServiceConfig();
            _log.Error("Config", "config_load_failed", "Configuration was invalid; defaults are active.", ex, new
            {
                Backup = broken,
            });
            return Clone(_current);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(HubServiceConfig config, CancellationToken cancellationToken)
    {
        Validate(config);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await SaveCoreAsync(config, cancellationToken);
            lock (_current)
            {
                _current = Clone(config);
            }

            _log.Configure(config.LogRetentionDays, config.LogFileSizeMb);
            _log.Info("Config", "config_saved", "Saved service configuration.", new
            {
                config.TransportPriority,
                UsbPort = config.Usb.Port,
                WifiHost = config.Wifi.Host,
                BluetoothPort = config.Bluetooth.Port,
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveCoreAsync(HubServiceConfig config, CancellationToken cancellationToken)
    {
        var temporary = _paths.Config + ".tmp";
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonDefaults.Options)
        {
            WriteIndented = true,
        });
        await File.WriteAllTextAsync(temporary, json, cancellationToken);
        File.Move(temporary, _paths.Config, true);
    }

    private static void Validate(HubServiceConfig config)
    {
        config.SchemaVersion = 2;
        config.LegacyPort = config.LegacyPort is > 0 and <= 65535
            ? config.LegacyPort
            : HubConstants.LegacyPort;
        config.Wifi.Port = config.Wifi.Port is > 0 and <= 65535
            ? config.Wifi.Port
            : HubConstants.FirmwareWifiPort;
        config.Usb.BaudRate = config.Usb.BaudRate is >= 9600 and <= 2_000_000
            ? config.Usb.BaudRate
            : 115200;
        config.Bluetooth.BaudRate = config.Bluetooth.BaudRate is >= 9600 and <= 2_000_000
            ? config.Bluetooth.BaudRate
            : 115200;
        config.ReconnectDelayMs = Math.Clamp(config.ReconnectDelayMs, 250, 60_000);
        config.HandshakeTimeoutMs = Math.Clamp(config.HandshakeTimeoutMs, 500, 15_000);
        config.LogRetentionDays = Math.Clamp(config.LogRetentionDays, 3, 365);
        config.LogFileSizeMb = Math.Clamp(config.LogFileSizeMb, 1, 100);
        config.ControlPipeName = string.IsNullOrWhiteSpace(config.ControlPipeName)
            ? HubConstants.ControlPipeName
            : config.ControlPipeName.Trim();

        config.TransportPriority = config.TransportPriority
            .Where(item => item is TransportKind.Usb or TransportKind.Wifi or TransportKind.Bluetooth or TransportKind.Simulator)
            .Distinct()
            .ToList();
        if (config.TransportPriority.Count == 0)
        {
            config.TransportPriority = [TransportKind.Usb, TransportKind.Wifi, TransportKind.Bluetooth];
        }
    }

    private static HubServiceConfig Clone(HubServiceConfig config) =>
        JsonSerializer.Deserialize<HubServiceConfig>(
            JsonSerializer.Serialize(config, JsonDefaults.Options),
            JsonDefaults.Options) ?? new HubServiceConfig();
}
