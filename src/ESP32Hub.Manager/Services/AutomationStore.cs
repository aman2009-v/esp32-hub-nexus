using System.Text.Json;
using System.IO;
using ESP32Hub.Protocol;

namespace ESP32Hub.Manager.Services;

public sealed class AutomationStore
{
    public AutomationStore()
    {
        Root = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ESP32Hub");
        Path = System.IO.Path.Combine(Root, "automations.json");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string Path { get; }

    public async Task<AutomationConfiguration> LoadAsync()
    {
        if (!File.Exists(Path))
        {
            var defaults = new AutomationConfiguration();
            await SaveAsync(defaults);
            return defaults;
        }

        try
        {
            var json = await File.ReadAllTextAsync(Path);
            return JsonSerializer.Deserialize<AutomationConfiguration>(json, JsonDefaults.Options)
                ?? new AutomationConfiguration();
        }
        catch (JsonException)
        {
            var backup = Path + $".invalid-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(Path, backup, true);
            return new AutomationConfiguration();
        }
    }

    public async Task SaveAsync(AutomationConfiguration configuration)
    {
        var temporary = Path + ".tmp";
        var json = JsonSerializer.Serialize(configuration, new JsonSerializerOptions(JsonDefaults.Options)
        {
            WriteIndented = true,
        });
        await File.WriteAllTextAsync(temporary, json);
        File.Move(temporary, Path, true);
    }
}
