using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Agent;

public sealed class AutomationConfigurationStore
{
    private readonly AgentLog _log;

    public AutomationConfigurationStore(AgentLog log)
    {
        _log = log;
        Root = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ESP32Hub");
        Path = System.IO.Path.Combine(Root, "automations.json");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string Path { get; }

    public AutomationConfiguration Load()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return new AutomationConfiguration();
            }

            return JsonSerializer.Deserialize<AutomationConfiguration>(
                       File.ReadAllText(Path),
                       JsonDefaults.Options)
                   ?? new AutomationConfiguration();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _log.Write("Error", "automation_config_load_failed", ex.Message, exception: ex);
            return new AutomationConfiguration();
        }
    }

    public void Save(AutomationConfiguration configuration)
    {
        var temporary = Path + ".agent.tmp";
        var json = JsonSerializer.Serialize(configuration, new JsonSerializerOptions(JsonDefaults.Options)
        {
            WriteIndented = true,
        });
        File.WriteAllText(temporary, json);
        File.Move(temporary, Path, true);
    }
}
