using ESP32Hub.Service.Control;
using ESP32Hub.Service.Infrastructure;

namespace ESP32Hub.Service.Runtime;

public sealed class HubWorker(
    ConfigStore configStore,
    HubLog log,
    TransportCoordinator coordinator,
    LegacyCompatibilityServer legacyServer,
    ControlPipeServer controlPipeServer,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var config = await configStore.LoadAsync(stoppingToken);
            log.Configure(config.LogRetentionDays, config.LogFileSizeMb);
            log.Info("Service", "service_start", "ESP32 Hub boot service is starting.", new
            {
                Service = Protocol.HubConstants.ServiceName,
                Version = Protocol.HubConstants.ProductVersion,
                Account = Environment.UserName,
                Machine = Environment.MachineName,
                OS = Environment.OSVersion.VersionString,
                Process = Environment.ProcessId,
                config.TransportPriority,
            });

            var transportTask = coordinator.RunAsync(stoppingToken);
            var legacyTask = legacyServer.RunAsync(stoppingToken);
            var pipeTask = controlPipeServer.RunAsync(stoppingToken);
            await Task.WhenAll(transportTask, legacyTask, pipeTask);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            log.Info("Service", "service_stop", "ESP32 Hub boot service is stopping.");
        }
        catch (Exception ex)
        {
            log.Error(
                "Service",
                "service_fatal",
                "ESP32 Hub service encountered a fatal error.",
                ex,
                new
                {
                    SuggestedAction = "Inspect the latest JSONL log and Windows service configuration.",
                });
            lifetime.StopApplication();
            throw;
        }
    }
}
