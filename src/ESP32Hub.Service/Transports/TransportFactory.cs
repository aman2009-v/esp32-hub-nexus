using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Transports;

public sealed class TransportFactory
{
    public IHubTransport? Create(TransportKind kind, HubServiceConfig config) =>
        kind switch
        {
            TransportKind.Usb when config.Usb.Enabled =>
                new SerialHubTransport(TransportKind.Usb, config.Usb.Port, config.Usb.BaudRate),
            TransportKind.Wifi when config.Wifi.Enabled &&
                                    !string.IsNullOrWhiteSpace(config.Wifi.Host) =>
                new WifiHubTransport(config.Wifi.Host, config.Wifi.Port, config.Wifi.ConnectTimeoutMs),
            TransportKind.Bluetooth when config.Bluetooth.Enabled &&
                                         !string.IsNullOrWhiteSpace(config.Bluetooth.Port) =>
                new SerialHubTransport(
                    TransportKind.Bluetooth,
                    config.Bluetooth.Port,
                    config.Bluetooth.BaudRate),
            TransportKind.Simulator => new SimulatorHubTransport(),
            _ => null,
        };
}
