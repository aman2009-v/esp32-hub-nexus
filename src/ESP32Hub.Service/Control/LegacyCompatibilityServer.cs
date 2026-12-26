using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ESP32Hub.Protocol;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Runtime;

namespace ESP32Hub.Service.Control;

public sealed class LegacyCompatibilityServer
{
    private const int MaxClients = 32;
    private readonly HubRuntimeState _state;
    private readonly ConfigStore _config;
    private readonly HubLog _log;
    private readonly ConcurrentDictionary<Guid, LegacyClient> _clients = new();

    public LegacyCompatibilityServer(
        HubRuntimeState state,
        ConfigStore config,
        HubLog log)
    {
        _state = state;
        _config = config;
        _log = log;
        _state.HubEventReceived += OnHubEvent;
        _state.StatusChanged += OnStatusChanged;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var port = _config.Current.LegacyPort;
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start(64);
            _log.Info("LegacyApi", "listener_started", "RFID Login compatibility API started.", new
            {
                Host = "127.0.0.1",
                Port = port,
                Mode = "read-only",
            });

            while (!cancellationToken.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(cancellationToken);
                if (_clients.Count >= MaxClients)
                {
                    tcp.Dispose();
                    _log.Warning("LegacyApi", "client_limit", "Rejected a legacy client because the limit was reached.");
                    continue;
                }

                var id = Guid.NewGuid();
                var client = new LegacyClient(tcp, _state, _log);
                if (_clients.TryAdd(id, client))
                {
                    UpdateClientCount();
                    _ = HandleClientAsync(id, client, cancellationToken);
                }
                else
                {
                    await client.DisposeAsync();
                }
            }
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            _log.Error(
                "LegacyApi",
                "port_in_use",
                $"Port 127.0.0.1:{port} is already owned by another Hub process.",
                ex,
                new
                {
                    SuggestedAction = "Stop old Python/ESP32 Hub processes before starting the new service.",
                });
            throw;
        }
        finally
        {
            listener.Stop();
            foreach (var client in _clients.Values)
            {
                await client.DisposeAsync();
            }

            _clients.Clear();
            UpdateClientCount();
        }
    }

    private async Task HandleClientAsync(
        Guid id,
        LegacyClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.RunAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            _log.Debug("LegacyApi", "client_disconnected", "Legacy client disconnected.", new
            {
                id,
                Error = ex.Message,
            });
        }
        finally
        {
            if (_clients.TryRemove(id, out var removed))
            {
                await removed.DisposeAsync();
                UpdateClientCount();
            }
        }
    }

    private void OnHubEvent(HubEvent hubEvent)
    {
        var legacy = HubWireProtocol.ToLegacyEvent(hubEvent);
        foreach (var client in _clients.Values)
        {
            _ = client.SendAsync(legacy, CancellationToken.None);
        }
    }

    private void OnStatusChanged(HubStatus status)
    {
        var line = status.Transport.Phase == ConnectionPhase.Online
            ? $"STATUS|ESP32|CONNECTED|{status.Transport.Endpoint}"
            : "STATUS|ESP32|OFFLINE";
        foreach (var client in _clients.Values)
        {
            _ = client.SendAsync(line, CancellationToken.None);
        }
    }

    private void UpdateClientCount() => _state.SetLegacyClientCount(_clients.Count);

    private sealed class LegacyClient : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly HubRuntimeState _state;
        private readonly HubLog _log;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        public LegacyClient(TcpClient tcp, HubRuntimeState state, HubLog log)
        {
            _tcp = tcp;
            _state = state;
            _log = log;
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            _reader = new StreamReader(stream, new UTF8Encoding(false), false, 2048, true);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 2048, true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            await SendAsync("STATUS|HUB|CONNECTED", cancellationToken);
            await SendStatusAsync(cancellationToken);
            _log.Info("LegacyApi", "client_connected", "Legacy RFID/API client connected.", new
            {
                Remote = _tcp.Client.RemoteEndPoint?.ToString() ?? "local",
            });

            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    return;
                }

                line = line.Trim();
                switch (line)
                {
                    case "GET_STATUS":
                    case "STATUS":
                        await SendStatusAsync(cancellationToken);
                        break;
                    case "PING":
                        await SendAsync("PONG|HUB", cancellationToken);
                        break;
                    case "":
                        break;
                    default:
                        await SendAsync("ERR|READ_ONLY|Use ESP32 Hub Manager for control commands.", cancellationToken);
                        _log.Warning("LegacyApi", "write_command_rejected", "Rejected a command on the read-only compatibility API.", new
                        {
                            Command = line.Split('|')[0],
                        });
                        break;
                }
            }
        }

        private Task SendStatusAsync(CancellationToken cancellationToken)
        {
            var status = _state.Status;
            return SendAsync(
                status.Transport.Phase == ConnectionPhase.Online
                    ? $"STATUS|ESP32|CONNECTED|{status.Transport.Endpoint}"
                    : "STATUS|ESP32|OFFLINE",
                cancellationToken);
        }

        public async Task SendAsync(string line, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            _writer.Dispose();
            _tcp.Dispose();
            _writeGate.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

