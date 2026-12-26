using System.Net.Sockets;
using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Transports;

public sealed class SimulatorHubTransport : StreamHubTransport
{
    private TcpClient? _client;
    public override TransportKind Kind => TransportKind.Simulator;
    public override string Endpoint { get; protected set; } = "127.0.0.1:5062";

    protected override async Task<Stream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        _client = new TcpClient { NoDelay = true };
        await _client.ConnectAsync("127.0.0.1", 5062, cancellationToken);
        return _client.GetStream();
    }

    protected override Task CloseCoreAsync()
    {
        _client?.Dispose();
        _client = null;
        return Task.CompletedTask;
    }
}

