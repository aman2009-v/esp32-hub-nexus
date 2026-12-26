using System.Text;
using ESP32Hub.Protocol;

namespace ESP32Hub.Service.Transports;

public abstract class StreamHubTransport : IHubTransport
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public abstract TransportKind Kind { get; }
    public abstract string Endpoint { get; protected set; }
    public bool IsConnected { get; protected set; }

    public virtual async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var stream = await OpenStreamAsync(cancellationToken);
        _reader = new StreamReader(
            stream,
            new UTF8Encoding(false),
            false,
            4096,
            leaveOpen: true);
        _writer = new StreamWriter(
            stream,
            new UTF8Encoding(false),
            4096,
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        IsConnected = true;
    }

    protected abstract Task<Stream> OpenStreamAsync(CancellationToken cancellationToken);
    protected abstract Task CloseCoreAsync();

    public virtual async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        if (_reader is null)
        {
            return null;
        }

        // Some serial drivers ignore the StreamReader cancellation overload.
        // WaitAsync guarantees that a transport switch can leave the read loop
        // immediately even when the driver still has a native read outstanding.
        var line = await _reader.ReadLineAsync().WaitAsync(cancellationToken);
        if (line is not null && Encoding.UTF8.GetByteCount(line) > HubConstants.MaxWireMessageBytes)
        {
            throw new InvalidDataException($"Transport line exceeded {HubConstants.MaxWireMessageBytes} bytes.");
        }

        return line;
    }

    public virtual async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (_writer is null || !IsConnected)
        {
            throw new IOException($"{Kind} transport is not connected.");
        }

        if (Encoding.UTF8.GetByteCount(line) > HubConstants.MaxWireMessageBytes)
        {
            throw new InvalidDataException($"Outgoing message exceeded {HubConstants.MaxWireMessageBytes} bytes.");
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            await _writer.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public virtual async Task DisconnectAsync()
    {
        IsConnected = false;
        var reader = Interlocked.Exchange(ref _reader, null);
        var writer = Interlocked.Exchange(ref _writer, null);
        await CloseCoreAsync();

        // StreamReader.Dispose can block behind a native serial read that ignored
        // cancellation. Release wrappers off the coordinator thread so failover
        // is never held hostage by a defective USB driver.
        _ = Task.Run(() =>
        {
            try
            {
                reader?.Dispose();
                writer?.Dispose();
            }
            catch
            {
                // The underlying stream was already closed by CloseCoreAsync.
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _writeGate.Dispose();
        GC.SuppressFinalize(this);
    }
}
