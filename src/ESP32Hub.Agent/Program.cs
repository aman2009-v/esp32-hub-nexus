using ESP32Hub.Agent;

using var stop = new CancellationTokenSource();
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

var log = new AgentLog();
var store = new AutomationConfigurationStore(log);
await using var client = new AgentHubClient(log);
await using var engine = new AutomationEngine(client, store, log);

log.Write("Information", "agent_start", "ESP32 Hub Agent started.");
await engine.RunAsync(stop.Token);
