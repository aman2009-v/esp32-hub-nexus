using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Agent;

public sealed class AgentHubClient : IAsyncDisposable
{
    private readonly AgentLog _log;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private StreamWriter? _writer;
    private Task? _runner;

    public AgentHubClient(AgentLog log) => _log = log;

    public event Action<bool>? ConnectionChanged;
    public event Action<string, JsonElement>? EventReceived;

    public void Start() => _runner ??= Task.Run(() => ConnectionLoopAsync(_stop.Token));

    public async Task<JsonElement> RequestAsync(
        string operation,
        object? arguments,
        CancellationToken cancellationToken)
    {
        var writer = _writer ?? throw new IOException("Hub service is not connected.");
        var id = HubWireProtocol.NewId();
        var completion = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            var request = new ControlRequest(
                id,
                operation,
                arguments is null
                    ? JsonDefaults.EmptyObject()
                    : JsonDefaults.ToElement(arguments));
            var line = JsonSerializer.Serialize(request, JsonDefaults.Options);
            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            }
            finally
            {
                _writeGate.Release();
            }

            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ConnectionLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(
                    ".",
                    HubConstants.ControlPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2500, cancellationToken);
                using var reader = new StreamReader(
                    pipe,
                    new UTF8Encoding(false),
                    false,
                    4096,
                    true);
                using var writer = new StreamWriter(
                    pipe,
                    new UTF8Encoding(false),
                    4096,
                    true)
                {
                    AutoFlush = true,
                    NewLine = "\n",
                };
                _writer = writer;
                _log.Write("Information", "service_connected", "Connected to Hub Service.");
                ConnectionChanged?.Invoke(true);
                await ReaderLoopAsync(pipe, reader, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (
                ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                _log.Write(
                    "Warning",
                    "service_connection_failed",
                    "Could not connect to Hub Service; retrying.",
                    exception: ex);
            }
            finally
            {
                _writer = null;
                foreach (var pending in _pending.Values)
                {
                    pending.TrySetException(new IOException("Hub Service connection was lost."));
                }

                _pending.Clear();
                ConnectionChanged?.Invoke(false);
            }

            await Task.Delay(1500, cancellationToken);
        }
    }

    private async Task ReaderLoopAsync(
        NamedPipeClientStream pipe,
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        while (pipe.IsConnected && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                throw new IOException("Hub Service closed the Agent pipe.");
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeNode)
                ? typeNode.GetString()
                : "";
            if (type == "response")
            {
                var id = root.GetProperty("id").GetString() ?? "";
                if (_pending.TryGetValue(id, out var completion))
                {
                    if (root.GetProperty("ok").GetBoolean())
                    {
                        completion.TrySetResult(root.GetProperty("data").Clone());
                    }
                    else
                    {
                        var error = root.TryGetProperty("error", out var errorNode)
                            ? errorNode.Deserialize<HubError>(JsonDefaults.Options)
                            : null;
                        completion.TrySetException(new InvalidOperationException(
                            error?.Message ?? "Hub command failed."));
                    }
                }
            }
            else if (type == "event")
            {
                EventReceived?.Invoke(
                    root.GetProperty("event").GetString() ?? "",
                    root.GetProperty("data").Clone());
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_runner is not null)
        {
            try
            {
                await _runner;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _writeGate.Dispose();
        _stop.Dispose();
    }
}
