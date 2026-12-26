using System.Text.Json;

namespace ESP32Hub.Agent;

public sealed class AgentLog
{
    private readonly object _gate = new();
    private readonly string _root;

    public AgentLog()
    {
        _root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ESP32Hub",
            "logs");
        Directory.CreateDirectory(_root);
        DeleteExpired();
    }

    public void Write(
        string level,
        string eventId,
        string message,
        object? data = null,
        Exception? exception = null)
    {
        var entry = new
        {
            timestamp = DateTimeOffset.UtcNow,
            level,
            component = "Agent",
            eventId,
            message,
            data,
            exception = exception is null
                ? null
                : new
                {
                    type = exception.GetType().FullName,
                    exception.Message,
                    exception.StackTrace,
                },
        };
        var path = Path.Combine(_root, $"agent-{DateTime.UtcNow:yyyyMMdd}.jsonl");
        lock (_gate)
        {
            File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
        }
    }

    private void DeleteExpired()
    {
        var threshold = DateTime.UtcNow.AddDays(-21);
        foreach (var file in Directory.EnumerateFiles(_root, "agent-*.jsonl"))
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
                // A stale log must not prevent the automation agent from starting.
            }
        }
    }
}
