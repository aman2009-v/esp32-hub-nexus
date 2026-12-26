using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace ESP32Hub.Service.Infrastructure;

public sealed record HubLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Component,
    string EventId,
    string Message,
    string CorrelationId,
    IReadOnlyDictionary<string, object?> Properties,
    string ExceptionType = "",
    string ExceptionMessage = "",
    string StackTrace = "");

public sealed class HubLog : IAsyncDisposable
{
    private static readonly string[] SecretKeys =
        ["password", "secret", "token", "credential", "mifarekey", "wifiKey"];

    private readonly HubPaths _paths;
    private readonly Channel<HubLogEntry> _channel;
    private readonly ConcurrentQueue<HubLogEntry> _recent = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _writer;
    private int _retentionDays = 21;
    private long _maxFileBytes = 10L * 1024 * 1024;

    public HubLog(HubPaths paths)
    {
        _paths = paths;
        _channel = Channel.CreateBounded<HubLogEntry>(new BoundedChannelOptions(5000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _writer = Task.Run(WriterLoopAsync);
    }

    public event Action<HubLogEntry>? EntryWritten;

    public void Configure(int retentionDays, int fileSizeMb)
    {
        _retentionDays = Math.Clamp(retentionDays, 3, 365);
        _maxFileBytes = Math.Clamp(fileSizeMb, 1, 100) * 1024L * 1024L;
    }

    public void Info(
        string component,
        string eventId,
        string message,
        object? properties = null,
        string correlationId = "") =>
        Write("Information", component, eventId, message, properties, null, correlationId);

    public void Warning(
        string component,
        string eventId,
        string message,
        object? properties = null,
        Exception? exception = null,
        string correlationId = "") =>
        Write("Warning", component, eventId, message, properties, exception, correlationId);

    public void Error(
        string component,
        string eventId,
        string message,
        Exception exception,
        object? properties = null,
        string correlationId = "") =>
        Write("Error", component, eventId, message, properties, exception, correlationId);

    public void Debug(
        string component,
        string eventId,
        string message,
        object? properties = null,
        string correlationId = "") =>
        Write("Debug", component, eventId, message, properties, null, correlationId);

    public IReadOnlyList<HubLogEntry> Recent(int count = 250) =>
        _recent.Reverse().Take(Math.Clamp(count, 1, 1000)).Reverse().ToArray();

    private void Write(
        string level,
        string component,
        string eventId,
        string message,
        object? properties,
        Exception? exception,
        string correlationId)
    {
        var safeProperties = Redact(properties);
        var entry = new HubLogEntry(
            DateTimeOffset.UtcNow,
            level,
            component,
            eventId,
            message,
            correlationId,
            safeProperties,
            exception?.GetType().FullName ?? "",
            exception?.Message ?? "",
            exception?.StackTrace ?? "");

        _channel.Writer.TryWrite(entry);
    }

    private static IReadOnlyDictionary<string, object?> Redact(object? source)
    {
        if (source is null)
        {
            return new Dictionary<string, object?>();
        }

        var element = JsonSerializer.SerializeToElement(source);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, object?> { ["value"] = element.GetRawText() };
        }

        return element.EnumerateObject().ToDictionary(
            item => item.Name,
            item => SecretKeys.Any(secret => item.Name.Contains(secret, StringComparison.OrdinalIgnoreCase))
                ? (object?)"[REDACTED]"
                : item.Value.ValueKind switch
                {
                    JsonValueKind.String => item.Value.GetString(),
                    JsonValueKind.Number when item.Value.TryGetInt64(out var integer) => integer,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => item.Value.GetRawText(),
                });
    }

    private async Task WriterLoopAsync()
    {
        DeleteExpiredFiles();
        try
        {
            await foreach (var entry in _channel.Reader.ReadAllAsync(_stop.Token))
            {
                var path = ResolveLogPath(entry.Timestamp);
                var json = JsonSerializer.Serialize(entry);
                await File.AppendAllTextAsync(path, json + Environment.NewLine, _stop.Token);

                _recent.Enqueue(entry);
                while (_recent.Count > 1000 && _recent.TryDequeue(out _))
                {
                }

                EntryWritten?.Invoke(entry);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private string ResolveLogPath(DateTimeOffset timestamp)
    {
        var stem = $"hub-{timestamp:yyyyMMdd}";
        var path = Path.Combine(_paths.Logs, stem + ".jsonl");
        var suffix = 1;
        while (File.Exists(path) && new FileInfo(path).Length >= _maxFileBytes)
        {
            path = Path.Combine(_paths.Logs, $"{stem}-{suffix++:00}.jsonl");
        }

        return path;
    }

    private void DeleteExpiredFiles()
    {
        var threshold = DateTime.UtcNow.AddDays(-_retentionDays);
        foreach (var file in Directory.EnumerateFiles(_paths.Logs, "hub-*.jsonl"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < threshold)
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Logging must never prevent service startup.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _stop.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await _writer;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }
}

