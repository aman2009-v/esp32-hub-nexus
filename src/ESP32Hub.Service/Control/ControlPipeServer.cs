using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ESP32Hub.Protocol;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Runtime;

namespace ESP32Hub.Service.Control;

public sealed class ControlPipeServer
{
    private const int MaxInstances = 16;
    private readonly ConfigStore _config;
    private readonly ControlRequestRouter _router;
    private readonly HubRuntimeState _state;
    private readonly HubLog _log;
    private readonly ConcurrentDictionary<Guid, PipeClient> _clients = new();

    public ControlPipeServer(
        ConfigStore config,
        ControlRequestRouter router,
        HubRuntimeState state,
        HubLog log)
    {
        _config = config;
        _router = router;
        _state = state;
        _log = log;
        _state.StatusChanged += status => Broadcast("status.changed", status);
        _state.DevicesChanged += devices => Broadcast("devices.changed", devices);
        _state.WifiChanged += wifi => Broadcast("wifi.changed", wifi);
        _state.RfidChanged += rfid => Broadcast("rfid.changed", rfid);
        _state.HubEventReceived += hubEvent => Broadcast("hub.event", hubEvent);
        _log.EntryWritten += entry => Broadcast("log.entry", entry);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var pipeName = _config.Current.ControlPipeName;
        _log.Info("ControlPipe", "listener_started", "Hub Manager control pipe started.", new
        {
            Pipe = pipeName,
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            var pipe = CreatePipe(pipeName);
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken);
                var id = Guid.NewGuid();
                var client = new PipeClient(pipe, _router, _log);
                if (_clients.TryAdd(id, client))
                {
                    _ = HandleClientAsync(id, client, cancellationToken);
                }
                else
                {
                    await client.DisposeAsync();
                }
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
    }

    private async Task HandleClientAsync(
        Guid id,
        PipeClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.RunAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            _log.Debug("ControlPipe", "manager_disconnected", "Hub Manager control client disconnected.", new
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
            }
        }
    }

    private void Broadcast<T>(string eventName, T value)
    {
        var line = HubWireProtocol.EncodeControlEvent(new ControlEvent(
            eventName,
            JsonDefaults.ToElement(value),
            DateTimeOffset.UtcNow));
        foreach (var client in _clients.Values)
        {
            _ = client.SendAsync(line, CancellationToken.None);
        }
    }

    private static NamedPipeServerStream CreatePipe(string pipeName)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            MaxInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            64 * 1024,
            64 * 1024,
            security);
    }

    private sealed class PipeClient : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly ControlRequestRouter _router;
        private readonly HubLog _log;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        public PipeClient(
            NamedPipeServerStream pipe,
            ControlRequestRouter router,
            HubLog log)
        {
            _pipe = pipe;
            _router = router;
            _log = log;
            _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            _log.Info("ControlPipe", "manager_connected", "Hub Manager control client connected.");
            while (!cancellationToken.IsCancellationRequested && _pipe.IsConnected)
            {
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    return;
                }

                if (!HubWireProtocol.TryDecodeControlRequest(line, out var request, out var error) ||
                    request is null)
                {
                    var response = new ControlResponse(
                        "",
                        false,
                        "invalid",
                        JsonDefaults.EmptyObject(),
                        error);
                    await SendAsync(HubWireProtocol.EncodeControlResponse(response), cancellationToken);
                    continue;
                }

                var routed = await _router.RouteAsync(request, cancellationToken);
                await SendAsync(HubWireProtocol.EncodeControlResponse(routed), cancellationToken);
            }
        }

        public async Task SendAsync(string line, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                if (_pipe.IsConnected)
                {
                    await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
                }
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
            _pipe.Dispose();
            _writeGate.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

