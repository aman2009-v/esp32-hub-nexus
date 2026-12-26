using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Manager.Services;

public sealed class HubControlClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _runner;

    public bool IsConnected => _pipe?.IsConnected == true;
    public event Action<bool, string>? ConnectionChanged;
    public event Action<string, JsonElement>? EventReceived;

    public void Start() => _runner ??= Task.Run(() => ConnectionLoopAsync(_stop.Token));

    public async Task<JsonElement> RequestAsync(
        string operation,
        object? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (_writer is null || !IsConnected)
        {
            throw new IOException("ESP32 Hub Service is not connected.");
        }

        var id = HubWireProtocol.NewId();
        var payload = new ControlRequest(
            id,
            operation,
            arguments is null ? JsonDefaults.EmptyObject() : JsonDefaults.ToElement(arguments));
        var completion = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("Could not allocate a control request.");
        }

        try
        {
            var json = JsonSerializer.Serialize(payload, JsonDefaults.Options);
            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                await _writer.WriteLineAsync(json.AsMemory(), cancellationToken);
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
                var pipe = new NamedPipeClientStream(
                    ".",
                    HubConstants.ControlPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, cancellationToken);
                _pipe = pipe;
                _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true)
                {
                    AutoFlush = true,
                    NewLine = "\n",
                };
                ConnectionChanged?.Invoke(true, "Connected to ESP32 Hub Service");
                await ReaderLoopAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                ConnectionChanged?.Invoke(false, ex.Message);
            }
            finally
            {
                foreach (var completion in _pending.Values)
                {
                    completion.TrySetException(new IOException("ESP32 Hub Service connection was lost."));
                }

                _pending.Clear();
                _reader?.Dispose();
                _writer?.Dispose();
                _pipe?.Dispose();
                _reader = null;
                _writer = null;
                _pipe = null;
            }

            await Task.Delay(1500, cancellationToken);
        }
    }

    private async Task ReaderLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _pipe?.IsConnected == true)
        {
            var line = await _reader!.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                throw new IOException("ESP32 Hub Service closed the control pipe.");
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeNode)
                ? typeNode.GetString() ?? ""
                : "";
            if (type == "response")
            {
                var id = root.GetProperty("id").GetString() ?? "";
                var ok = root.GetProperty("ok").GetBoolean();
                if (_pending.TryGetValue(id, out var completion))
                {
                    if (ok)
                    {
                        completion.TrySetResult(root.GetProperty("data").Clone());
                    }
                    else
                    {
                        var error = root.TryGetProperty("error", out var errorNode)
                            ? errorNode.Deserialize<HubError>(JsonDefaults.Options)
                            : null;
                        completion.TrySetException(new HubControlException(
                            error ?? new HubError("request_failed", "Hub request failed.", "Manager")));
                    }
                }
            }
            else if (type == "event")
            {
                var eventName = root.GetProperty("event").GetString() ?? "";
                var data = root.GetProperty("data").Clone();
                EventReceived?.Invoke(eventName, data);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _pipe?.Dispose();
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

public sealed class HubControlException(HubError error) : Exception(error.Message)
{
    public HubError Error { get; } = error;
}
