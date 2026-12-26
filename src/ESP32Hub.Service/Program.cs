using ESP32Hub.Protocol;
using ESP32Hub.Service.Control;
using ESP32Hub.Service.Infrastructure;
using ESP32Hub.Service.Runtime;
using ESP32Hub.Service.Transports;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = HubConstants.ServiceName;
});

builder.Logging.ClearProviders();
if (!WindowsServiceHelpers.IsWindowsService())
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
}

builder.Services.AddSingleton<HubPaths>();
builder.Services.AddSingleton<HubLog>();
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<HubRuntimeState>();
builder.Services.AddSingleton<FirmwareSession>();
builder.Services.AddSingleton<TransportFactory>();
builder.Services.AddSingleton<TransportCoordinator>();
builder.Services.AddSingleton<ControlRequestRouter>();
builder.Services.AddSingleton<ControlPipeServer>();
builder.Services.AddSingleton<LegacyCompatibilityServer>();
builder.Services.AddHostedService<HubWorker>();

await builder.Build().RunAsync();

