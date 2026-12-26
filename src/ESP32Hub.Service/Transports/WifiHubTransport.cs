using System.Net;
using System.Net.Sockets;
using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Transports;

public sealed class WifiHubTransport(
    string host,
    int port,
    int timeoutMs) : StreamHubTransport
{
    private TcpClient? _client;

    public override TransportKind Kind => TransportKind.Wifi;
    public override string Endpoint { get; protected set; } = $"{host}:{port}";

    protected override async Task<Stream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        var configuredHost = host.Trim();
        if (configuredHost.Length == 0)
        {
            throw new IOException("No Wi-Fi hostname or IP address is configured.");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(configuredHost, out var configuredAddress))
        {
            addresses = [configuredAddress];
        }
        else
        {
            var discoveryHost = configuredHost.Contains('.', StringComparison.Ordinal)
                ? configuredHost
                : $"{configuredHost}.local";
            var discoveryTimeout = TimeSpan.FromMilliseconds(
                Math.Clamp(timeoutMs * 4, 4_000, 12_000));
            try
            {
                addresses = await Dns.GetHostAddressesAsync(discoveryHost, cancellationToken)
                    .WaitAsync(discoveryTimeout, cancellationToken);
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException)
            {
                throw new IOException(
                    $"Could not resolve ESP32 Wi-Fi hostname '{discoveryHost}'.",
                    ex);
            }
        }

        Exception? lastError = null;
        foreach (var address in addresses.OrderBy(item =>
                     item.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            var client = new TcpClient(address.AddressFamily)
            {
                NoDelay = true,
                ReceiveBufferSize = 32 * 1024,
                SendBufferSize = 32 * 1024,
            };

            try
            {
                var timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 15_000));
                await client
                    .ConnectAsync(address, port, cancellationToken)
                    .AsTask()
                    .WaitAsync(timeout, cancellationToken);
                _client = client;
                Endpoint = $"{address}:{port}";
                return client.GetStream();
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException)
            {
                lastError = ex;
                client.Dispose();
            }
        }

        throw new IOException(
            $"Could not connect to ESP32 Hub at {configuredHost}:{port}.",
            lastError);
    }

    protected override Task CloseCoreAsync()
    {
        _client?.Dispose();
        _client = null;
        return Task.CompletedTask;
    }
}
