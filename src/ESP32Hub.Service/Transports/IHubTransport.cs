using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Transports;

public interface IHubTransport : IAsyncDisposable
{
    TransportKind Kind { get; }
    string Endpoint { get; }
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken cancellationToken);
    ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken);
    Task WriteLineAsync(string line, CancellationToken cancellationToken);
    Task DisconnectAsync();
}

