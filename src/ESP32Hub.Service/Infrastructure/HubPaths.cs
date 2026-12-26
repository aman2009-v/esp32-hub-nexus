namespace ESP32Hub.Service.Infrastructure;

public sealed class HubPaths
{
    public HubPaths()
    {
        var overridePath = Environment.GetEnvironmentVariable("ESP32HUB_DATA_DIR");
        Root = string.IsNullOrWhiteSpace(overridePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ESP32Hub")
            : Path.GetFullPath(overridePath);

        Logs = Path.Combine(Root, "Logs");
        Config = Path.Combine(Root, "hub_service_v2.json");
        MigrationBackup = Path.Combine(Root, "Migration");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(MigrationBackup);
    }

    public string Root { get; }
    public string Logs { get; }
    public string Config { get; }
    public string MigrationBackup { get; }
}

