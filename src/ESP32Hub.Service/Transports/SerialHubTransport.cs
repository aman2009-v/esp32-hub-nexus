using System.IO.Ports;
using ESP32Hub.Protocol;
using Microsoft.Win32;

namespace ESP32Hub.Service.Transports;

public sealed class SerialHubTransport : StreamHubTransport
{
    private readonly TransportKind _kind;
    private readonly string _configuredPort;
    private readonly int _baudRate;
    private SerialPort? _serial;
    private int _candidateIndex;
    private readonly SemaphoreSlim _serialWriteGate = new(1, 1);

    public SerialHubTransport(TransportKind kind, string configuredPort, int baudRate)
    {
        _kind = kind;
        _configuredPort = configuredPort.Trim();
        _baudRate = baudRate;
        Endpoint = string.IsNullOrWhiteSpace(_configuredPort)
            ? kind == TransportKind.Usb ? "AUTO" : "Not configured"
            : _configuredPort.ToUpperInvariant();
    }

    public override TransportKind Kind => _kind;
    public override string Endpoint { get; protected set; } = "";

    public override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await OpenStreamAsync(cancellationToken);
        IsConnected = true;
    }

    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var serial = _serial;
            if (serial is null || !serial.IsOpen || !IsConnected)
            {
                return null;
            }

            try
            {
                // SerialPort.BaseStream async reads can remain blocked forever in
                // the Windows CP210x driver. A synchronous read with a short
                // ReadTimeout always returns control and keeps reconnect/failover
                // bounded without accumulating abandoned native read threads.
                return await Task.Run(serial.ReadLine, CancellationToken.None)
                    .WaitAsync(cancellationToken);
            }
            catch (TimeoutException)
            {
                // Check cancellation and connection state before the next read.
            }
            catch (InvalidOperationException) when (!IsConnected)
            {
                return null;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    public override async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        var serial = _serial;
        if (serial is null || !serial.IsOpen || !IsConnected)
        {
            throw new IOException($"{Kind} transport is not connected.");
        }

        if (System.Text.Encoding.UTF8.GetByteCount(line) > HubConstants.MaxWireMessageBytes)
        {
            throw new InvalidDataException(
                $"Outgoing message exceeded {HubConstants.MaxWireMessageBytes} bytes.");
        }

        await _serialWriteGate.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() => serial.WriteLine(line), CancellationToken.None)
                .WaitAsync(cancellationToken);
        }
        finally
        {
            _serialWriteGate.Release();
        }
    }

    protected override async Task<Stream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        var candidates = ResolveCandidates();
        if (candidates.Count == 0)
        {
            throw new IOException(
                _kind == TransportKind.Bluetooth
                    ? "No Bluetooth SPP COM port is configured."
                    : "No serial COM ports were found.");
        }

        Exception? last = null;
        for (var attempt = 0; attempt < candidates.Count; attempt++)
        {
            var index = (_candidateIndex + attempt) % candidates.Count;
            var port = candidates[index];
            Endpoint = port;
            try
            {
                var serial = new SerialPort(port, _baudRate)
                {
                    NewLine = "\n",
                    ReadTimeout = 250,
                    WriteTimeout = 1000,
                    DtrEnable = false,
                    RtsEnable = false,
                    Encoding = System.Text.Encoding.UTF8,
                };
                serial.Open();
                _serial = serial;
                Endpoint = port;
                _candidateIndex = (index + 1) % candidates.Count;

                if (_kind == TransportKind.Usb)
                {
                    await Task.Delay(1200, cancellationToken);
                    serial.DiscardInBuffer();
                }

                return serial.BaseStream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                last = ex;
                _serial?.Dispose();
                _serial = null;
            }
        }

        var reason = last?.GetBaseException().Message;
        throw new IOException(
            string.IsNullOrWhiteSpace(reason)
                ? $"Could not open any {_kind} serial endpoint."
                : $"Could not open any {_kind} serial endpoint. Last error: {reason}",
            last);
    }

    private IReadOnlyList<string> ResolveCandidates()
    {
        if (!string.IsNullOrWhiteSpace(_configuredPort) &&
            !string.Equals(_configuredPort, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            if (_kind == TransportKind.Usb && IsBluetoothPort(_configuredPort))
            {
                throw new IOException(
                    $"{_configuredPort.ToUpperInvariant()} is a Bluetooth COM port, not a USB serial port.");
            }

            if (_kind == TransportKind.Bluetooth && !IsBluetoothPort(_configuredPort))
            {
                throw new IOException(
                    $"{_configuredPort.ToUpperInvariant()} is not a paired Bluetooth SPP port.");
            }

            return [_configuredPort.ToUpperInvariant()];
        }

        if (_kind == TransportKind.Bluetooth)
        {
            return [];
        }

        return SerialPort.GetPortNames()
            .Where(port => !IsBluetoothPort(port))
            .OrderBy(port => port, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsBluetoothPort(string port)
    {
        try
        {
            using var serialMap = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (serialMap is null)
            {
                return false;
            }

            return serialMap.GetValueNames().Any(valueName =>
                valueName.Contains("BthModem", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    serialMap.GetValue(valueName)?.ToString(),
                    port,
                    StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    protected override async Task CloseCoreAsync()
    {
        var serial = Interlocked.Exchange(ref _serial, null);
        if (serial is null)
        {
            return;
        }

        var closeTask = Task.Run(() =>
        {
            try
            {
                if (serial.IsOpen)
                {
                    serial.Close();
                }
            }
            catch
            {
                // A disconnected USB adapter can fail while its native handle closes.
            }
            finally
            {
                try
                {
                    serial.Dispose();
                }
                catch
                {
                    // The handle is already being released.
                }
            }
        });

        // Do not let a defective USB driver block Wi-Fi/Bluetooth failover.
        await Task.WhenAny(closeTask, Task.Delay(750));
    }

    public override async Task DisconnectAsync()
    {
        IsConnected = false;
        await CloseCoreAsync();
    }
}
