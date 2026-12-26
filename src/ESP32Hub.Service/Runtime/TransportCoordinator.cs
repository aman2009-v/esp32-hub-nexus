using System.Net.Sockets;
using System.IO.Ports;
using ESP32Hub.Protocol;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Transports;

namespace ESP32Hub.Service.Runtime;

public sealed class TransportCoordinator
{
    private readonly ConfigStore _configStore;
    private readonly TransportFactory _factory;
    private readonly FirmwareSession _session;
    private readonly HubRuntimeState _state;
    private readonly HubLog _log;
    private readonly object _connectionGate = new();
    private CancellationTokenSource? _activeConnection;
    private int _reconnectRequested;

    private static readonly TimeSpan InactiveTransportProbeInterval = TimeSpan.FromMinutes(10);

    public TransportCoordinator(
        ConfigStore configStore,
        TransportFactory factory,
        FirmwareSession session,
        HubRuntimeState state,
        HubLog log)
    {
        _configStore = configStore;
        _factory = factory;
        _session = session;
        _state = state;
        _log = log;
    }

    public void RequestReconnect(string reason)
    {
        Interlocked.Exchange(ref _reconnectRequested, 1);
        _log.Info("Transport", "reconnect_requested", "A transport reconnect was requested.", new { reason });

        CancellationTokenSource? connection;
        lock (_connectionGate)
        {
            connection = _activeConnection;
        }

        var current = _state.Status.Transport;
        _state.SetTransport(new TransportStatus(
            current.Kind,
            ConnectionPhase.Connecting,
            current.Endpoint,
            "Restarting the connection with the latest settings.",
            DateTimeOffset.UtcNow,
            current.ReconnectAttempt));

        try
        {
            connection?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The connection loop completed while this request was being delivered.
        }

    }

    /// <summary>
    /// Applies a saved connection configuration without tearing down a healthy
    /// firmware session.  A reconnect is only necessary when the transport that
    /// is currently carrying commands has been disabled.  All other endpoint
    /// changes are retained and used on the next automatic recovery.
    /// </summary>
    public void ApplyConfiguration(string reason)
    {
        var current = _state.Status.Transport;
        if (current.Phase != ConnectionPhase.Online || !IsEnabled(current.Kind, _configStore.Current))
        {
            RequestReconnect(reason);
            return;
        }

        _log.Info("Transport", "configuration_deferred", "Saved connection settings without interrupting the active transport.", new
        {
            reason,
            activeTransport = current.Kind,
            current.Endpoint,
            retryIntervalMinutes = InactiveTransportProbeInterval.TotalMinutes,
        });
    }

    public Task<System.Text.Json.JsonElement> SendCommandAsync(
        string operation,
        object? arguments,
        CancellationToken cancellationToken) =>
        _session.SendCommandAsync(operation, arguments, TimeSpan.FromSeconds(8), cancellationToken);

    public Task SendCommandWithoutReplyAsync(
        string operation,
        object? arguments,
        CancellationToken cancellationToken) =>
        _session.SendCommandWithoutReplyAsync(operation, arguments, cancellationToken);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var cycle = 0;
        var failedCycles = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var config = _configStore.Current;
            var attemptedAny = false;
            var restartImmediately = false;

            foreach (var kind in config.TransportPriority)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var transport = _factory.Create(kind, config);
                if (transport is null)
                {
                    continue;
                }

                attemptedAny = true;
                cycle++;
                var attempt = cycle;
                _state.SetTransport(new TransportStatus(
                    kind,
                    ConnectionPhase.Connecting,
                    transport.Endpoint,
                    $"Connecting by {kind}…",
                    DateTimeOffset.UtcNow,
                    attempt));
                _log.Info("Transport", "connect_attempt", "Attempting ESP32 transport connection.", new
                {
                    kind,
                    transport.Endpoint,
                    attempt,
                });

                using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lock (_connectionGate)
                {
                    _activeConnection = active;
                }

                var restartCycle = false;
                try
                {
                    await transport.ConnectAsync(active.Token);
                    _state.SetTransport(new TransportStatus(
                        kind,
                        ConnectionPhase.Handshaking,
                        transport.Endpoint,
                        "Connected; negotiating protocol and capabilities.",
                        DateTimeOffset.UtcNow,
                        attempt));
                    _log.Info("Transport", "transport_open", "Transport endpoint opened.", new
                    {
                        kind,
                        transport.Endpoint,
                    });

                    var session = _session.RunAsync(
                        transport,
                        TimeSpan.FromMilliseconds(config.HandshakeTimeoutMs),
                        active.Token);

                    // The session remains the sole owner of the live ESP32
                    // connection.  While it is healthy, check the *other*
                    // transports every ten minutes without opening a second
                    // command session or changing the active route.
                    while (!session.IsCompleted)
                    {
                        var probeTimer = Task.Delay(InactiveTransportProbeInterval, active.Token);
                        var completed = await Task.WhenAny(session, probeTimer);
                        if (completed == session)
                        {
                            break;
                        }

                        await ProbeInactiveTransportsAsync(config, kind, active.Token);
                    }

                    await session;
                    failedCycles = 0;
                }
                catch (OperationCanceledException) when (
                    cancellationToken.IsCancellationRequested ||
                    Interlocked.Exchange(ref _reconnectRequested, 0) == 1)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    restartCycle = true;
                }
                catch (Exception) when (
                    !cancellationToken.IsCancellationRequested &&
                    Interlocked.Exchange(ref _reconnectRequested, 0) == 1)
                {
                    restartCycle = true;
                    _log.Debug(
                        "Transport",
                        "reconnect_transport_closed",
                        "Closed the active transport to apply a reconnect request.",
                        new { kind, transport.Endpoint });
                }
                catch (Exception ex) when (
                    ex is IOException or SocketException or UnauthorizedAccessException or TimeoutException)
                {
                    var detail = DescribeFailure(kind, transport.Endpoint, ex);
                    _state.SetTransport(
                        new TransportStatus(
                            kind,
                            ConnectionPhase.Offline,
                            transport.Endpoint,
                            detail.Message,
                            DateTimeOffset.UtcNow,
                            attempt),
                        detail.Message);
                    _log.Warning("Transport", detail.EventId, detail.Message, new
                    {
                        kind,
                        transport.Endpoint,
                        detail.SuggestedAction,
                        attempt,
                    }, ex);
                }
                finally
                {
                    lock (_connectionGate)
                    {
                        if (ReferenceEquals(_activeConnection, active))
                        {
                            _activeConnection = null;
                        }
                    }

                    await transport.DisposeAsync();
                }

                if (restartCycle || Interlocked.Exchange(ref _reconnectRequested, 0) == 1)
                {
                    restartImmediately = true;
                    break;
                }
            }

            if (!attemptedAny)
            {
                _state.SetTransport(new TransportStatus(
                    TransportKind.None,
                    ConnectionPhase.Offline,
                    "",
                    "No transports are enabled.",
                    DateTimeOffset.UtcNow));
            }

            if (restartImmediately)
            {
                continue;
            }

            // Prevent an unplugged board from generating thousands of failed retries and log rows.
            failedCycles = Math.Min(failedCycles + 1, 12);
            var multiplier = 1 << Math.Min(failedCycles / 3, 5);
            var delayMs = Math.Min(30_000, config.ReconnectDelayMs * multiplier);
            await Task.Delay(delayMs, cancellationToken);
        }
    }

    private async Task ProbeInactiveTransportsAsync(
        HubServiceConfig config,
        TransportKind activeKind,
        CancellationToken cancellationToken)
    {
        foreach (var kind in config.TransportPriority.Distinct())
        {
            if (kind == activeKind || !IsEnabled(kind, config))
            {
                continue;
            }

            try
            {
                var available = kind switch
                {
                    // Never open an inactive COM port: opening USB/BT can reset
                    // a board or seize a paired SPP endpoint. Presence is the
                    // safe non-disruptive availability test.
                    TransportKind.Usb => IsSerialPortPresent(config.Usb.Port, allowAuto: true),
                    TransportKind.Bluetooth => IsSerialPortPresent(config.Bluetooth.Port, allowAuto: false),
                    TransportKind.Wifi => await CanReachWifiAsync(config, cancellationToken),
                    _ => false,
                };

                _log.Info("Transport", available ? "inactive_transport_available" : "inactive_transport_unavailable",
                    available
                        ? $"{kind} is available for automatic failover."
                        : $"{kind} is not currently available; the active connection was left untouched.",
                    new { kind, activeTransport = activeKind, retryIntervalMinutes = InactiveTransportProbeInterval.TotalMinutes });
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or UnauthorizedAccessException)
            {
                _log.Warning("Transport", "inactive_transport_probe_failed",
                    $"Could not check inactive {kind}; the active connection was left untouched.",
                    new { kind, activeTransport = activeKind }, ex);
            }
        }
    }

    private static bool IsSerialPortPresent(string configuredPort, bool allowAuto)
    {
        var ports = SerialPort.GetPortNames();
        if (allowAuto && (string.IsNullOrWhiteSpace(configuredPort) ||
                          string.Equals(configuredPort, "AUTO", StringComparison.OrdinalIgnoreCase)))
        {
            return ports.Length > 0;
        }

        return ports.Any(port => string.Equals(port, configuredPort, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> CanReachWifiAsync(HubServiceConfig config, CancellationToken cancellationToken)
    {
        var transport = new WifiHubTransport(config.Wifi.Host, config.Wifi.Port, config.Wifi.ConnectTimeoutMs);
        try
        {
            await transport.ConnectAsync(cancellationToken);
            return true;
        }
        finally
        {
            await transport.DisposeAsync();
        }
    }

    private static bool IsEnabled(TransportKind kind, HubServiceConfig config) => kind switch
    {
        TransportKind.Usb => config.Usb.Enabled,
        TransportKind.Wifi => config.Wifi.Enabled && !string.IsNullOrWhiteSpace(config.Wifi.Host),
        TransportKind.Bluetooth => config.Bluetooth.Enabled && !string.IsNullOrWhiteSpace(config.Bluetooth.Port),
        TransportKind.Simulator => true,
        _ => false,
    };

    private static (string EventId, string Message, string SuggestedAction) DescribeFailure(
        TransportKind kind,
        string endpoint,
        Exception exception)
    {
        var rootCause = exception.GetBaseException();
        if (rootCause is UnauthorizedAccessException ||
            rootCause.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
            exception.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "endpoint_access_denied",
                $"{kind} endpoint {endpoint} is already in use or access was denied.",
                "Close old Hub/Python/serial-monitor processes and reconnect the ESP32.");
        }

        if (exception.Message.Contains("did not complete the Hub handshake", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "handshake_timeout",
                $"{kind} endpoint {endpoint} opened but did not identify as ESP32 Hub firmware.",
                "Confirm the NEW firmware is uploaded and the endpoint/baud rate is correct.");
        }

        if (kind == TransportKind.Wifi)
        {
            return (
                "wifi_connect_failed",
                $"Could not reach ESP32 Hub at {endpoint}.",
                "Check ESP32 power, saved Wi-Fi network, hostname/IP and firewall.");
        }

        return (
            "transport_disconnected",
            $"{kind} endpoint {endpoint} disconnected: {exception.Message}",
            "Reconnect the device; the service will continue automatic failover.");
    }
}
