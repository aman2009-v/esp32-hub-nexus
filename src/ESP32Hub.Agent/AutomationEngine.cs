using System.Collections.Concurrent;
using System.Text.Json;
using ESP32Hub.Protocol;

namespace ESP32Hub.Agent;

public sealed class AutomationEngine : IAsyncDisposable
{
    private readonly AgentHubClient _client;
    private readonly AutomationConfigurationStore _store;
    private readonly AgentLog _log;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRuns = new();
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly FileSystemWatcher _watcher;
    private readonly DesktopEventMonitor _desktopEvents;
    private AutomationConfiguration _configuration;
    private DateTime _lastConfigWrite;
    private bool _connected;

    public AutomationEngine(
        AgentHubClient client,
        AutomationConfigurationStore store,
        AgentLog log)
    {
        _client = client;
        _store = store;
        _log = log;
        _configuration = _store.Load();
        _lastConfigWrite = GetConfigWriteTime();
        _watcher = new FileSystemWatcher(store.Root, Path.GetFileName(store.Path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += (_, _) => ReloadConfiguration();
        _watcher.Created += (_, _) => ReloadConfiguration();
        _watcher.Renamed += (_, _) => ReloadConfiguration();
        _client.ConnectionChanged += OnConnectionChanged;
        _client.EventReceived += OnHubEvent;
        _desktopEvents = new DesktopEventMonitor();
        _desktopEvents.MouseClicked += left => _ = ExecuteMatchingAsync(
            left ? AutomationTriggerKind.MouseLeftClicked : AutomationTriggerKind.MouseRightClicked,
            "", "", null, CancellationToken.None);
        _desktopEvents.AppStarted += app => _ = ExecuteMatchingAsync(
            AutomationTriggerKind.AppStarted, app, app, null, CancellationToken.None);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _client.Start();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            ReloadConfigurationIfChanged();
            _desktopEvents.PollProcesses();
            await ProcessTimersAsync(cancellationToken);
        }
    }

    private void OnConnectionChanged(bool connected)
    {
        if (_connected == connected)
        {
            return;
        }

        _connected = connected;
        var trigger = connected
            ? AutomationTriggerKind.HubConnected
            : AutomationTriggerKind.HubDisconnected;
        _ = ExecuteMatchingAsync(trigger, "", "", null, CancellationToken.None);
    }

    private void OnHubEvent(string eventName, JsonElement data)
    {
        if (eventName != "hub.event")
        {
            return;
        }

        var hubEvent = data.Deserialize<HubEvent>(JsonDefaults.Options);
        if (hubEvent is null)
        {
            return;
        }

        var value = GetValue(hubEvent.Data);
        var triggers = hubEvent.Name switch
        {
            "rfid.uid" =>
            [
                AutomationTriggerKind.RfidAny,
                AutomationTriggerKind.RfidUid,
            ],
            "device.button" when value is "1" or "true" =>
            [
                AutomationTriggerKind.ButtonPressed,
            ],
            "device.button" =>
            [
                AutomationTriggerKind.ButtonReleased,
            ],
            "device.analog" =>
            [
                AutomationTriggerKind.AnalogChanged,
                AutomationTriggerKind.AnalogAbove,
                AutomationTriggerKind.AnalogBelow,
            ],
            "device.digital" when value is "1" or "true" =>
            [
                AutomationTriggerKind.DigitalHigh,
            ],
            "device.digital" =>
            [
                AutomationTriggerKind.DigitalLow,
            ],
            _ => Array.Empty<AutomationTriggerKind>(),
        };

        foreach (var trigger in triggers)
        {
            _ = ExecuteMatchingAsync(
                trigger,
                hubEvent.Device,
                value,
                hubEvent,
                CancellationToken.None);
        }
    }

    private async Task ProcessTimersAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var rules = SnapshotRules()
            .Where(rule => rule.Trigger == AutomationTriggerKind.TimerInterval);
        foreach (var rule in rules)
        {
            if (!int.TryParse(rule.Match, out var intervalMs))
            {
                continue;
            }

            intervalMs = Math.Clamp(intervalMs, 500, 86_400_000);
            if (!_lastRuns.TryGetValue(rule.Id, out var last) ||
                now - last >= TimeSpan.FromMilliseconds(intervalMs))
            {
                await ExecuteRuleAsync(rule, null, cancellationToken);
            }
        }
    }

    private async Task ExecuteMatchingAsync(
        AutomationTriggerKind trigger,
        string device,
        string value,
        HubEvent? hubEvent,
        CancellationToken cancellationToken)
    {
        foreach (var rule in SnapshotRules().Where(rule =>
                     rule.Trigger == trigger &&
                     DeviceMatches(rule.Device, device) &&
                     ValueMatches(rule, value)))
        {
            await ExecuteRuleAsync(rule, hubEvent, cancellationToken);
        }
    }

    private async Task ExecuteRuleAsync(
        AutomationRule rule,
        HubEvent? hubEvent,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastRuns.TryGetValue(rule.Id, out var previous) &&
            now - previous < TimeSpan.FromMilliseconds(Math.Max(0, rule.CooldownMs)))
        {
            return;
        }

        _lastRuns[rule.Id] = now;
        await _executionGate.WaitAsync(cancellationToken);
        try
        {
            _log.Write("Information", "rule_started", $"Running automation '{rule.Name}'.", new
            {
                rule.Id,
                rule.Trigger,
                eventName = hubEvent?.Name,
                hubEvent?.Device,
            });
            foreach (var action in rule.Actions)
            {
                var repeats = Math.Clamp(action.Repeat, 1, 20);
                for (var index = 0; index < repeats; index++)
                {
                    await ExecuteActionAsync(action, cancellationToken);
                }
            }

            _log.Write("Information", "rule_completed", $"Automation '{rule.Name}' completed.", new
            {
                rule.Id,
            });
        }
        catch (Exception ex)
        {
            _log.Write(
                "Error",
                "rule_failed",
                $"Automation '{rule.Name}' failed: {ex.Message}",
                new { rule.Id },
                ex);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    private async Task ExecuteActionAsync(
        AutomationAction action,
        CancellationToken cancellationToken)
    {
        switch (action.Kind)
        {
            case AutomationActionKind.DeviceOn:
            case AutomationActionKind.DeviceOff:
            case AutomationActionKind.DeviceToggle:
            {
                var value = action.Kind switch
                {
                    AutomationActionKind.DeviceOn => 1,
                    AutomationActionKind.DeviceOff => 0,
                    _ => -1,
                };
                await _client.RequestAsync(
                    "device.write",
                    new
                    {
                        name = action.Target,
                        value,
                        mode = action.Kind == AutomationActionKind.DeviceToggle ? "toggle" : "set",
                    },
                    cancellationToken);
                break;
            }
            case AutomationActionKind.DeviceBlink:
                await _client.RequestAsync(
                    "device.write",
                    new
                    {
                        name = action.Target,
                        effect = "blink",
                        pattern = action.Value,
                    },
                    cancellationToken);
                break;
            case AutomationActionKind.BuzzerBeep:
                await _client.RequestAsync(
                    "device.write",
                    new
                    {
                        name = action.Target,
                        effect = "beep",
                        pattern = action.Value,
                    },
                    cancellationToken);
                break;
            case AutomationActionKind.SetSystemVolume:
                WindowsActions.SetVolume(ParseInt(action.Value, 50));
                break;
            case AutomationActionKind.VolumeUp:
                WindowsActions.SendMediaKey(WindowsActions.VolumeUpKey);
                break;
            case AutomationActionKind.VolumeDown:
                WindowsActions.SendMediaKey(WindowsActions.VolumeDownKey);
                break;
            case AutomationActionKind.MuteToggle:
                WindowsActions.SendMediaKey(WindowsActions.VolumeMuteKey);
                break;
            case AutomationActionKind.MediaPlayPause:
                WindowsActions.SendMediaKey(WindowsActions.MediaPlayPauseKey);
                break;
            case AutomationActionKind.OpenPath:
            case AutomationActionKind.OpenUrl:
                WindowsActions.Open(action.Target);
                break;
            case AutomationActionKind.RunCommand:
                WindowsActions.RunCommand(action.Target, action.Value);
                break;
            case AutomationActionKind.LockWindows:
                WindowsActions.LockWindows();
                break;
            case AutomationActionKind.SendHotkey:
                WindowsActions.SendHotkey(
                    string.IsNullOrWhiteSpace(action.Value) ? action.Target : action.Value);
                break;
            case AutomationActionKind.Wait:
                await Task.Delay(
                    Math.Clamp(ParseInt(action.Value, 500), 0, 300_000),
                    cancellationToken);
                break;
            case AutomationActionKind.WriteLog:
                _log.Write("Information", "automation_message", action.Value, new
                {
                    action.Target,
                });
                break;
            case AutomationActionKind.SwitchProfile:
                SwitchProfile(string.IsNullOrWhiteSpace(action.Value)
                    ? action.Target
                    : action.Value);
                break;
            default:
                throw new InvalidOperationException($"Unsupported automation action {action.Kind}.");
        }
    }

    private void SwitchProfile(string profile)
    {
        lock (_configuration)
        {
            if (!_configuration.Profiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
            {
                _configuration.Profiles.Add(profile);
            }

            _configuration.ActiveProfile = profile;
            _store.Save(_configuration);
        }
    }

    private IReadOnlyList<AutomationRule> SnapshotRules()
    {
        lock (_configuration)
        {
            return _configuration.Rules
                .Where(rule =>
                    rule.Enabled &&
                    string.Equals(
                        rule.Profile,
                        _configuration.ActiveProfile,
                        StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
    }

    private void ReloadConfigurationIfChanged()
    {
        var write = GetConfigWriteTime();
        if (write != _lastConfigWrite)
        {
            ReloadConfiguration();
        }
    }

    private void ReloadConfiguration()
    {
        try
        {
            Thread.Sleep(50);
            var loaded = _store.Load();
            lock (_configuration)
            {
                _configuration = loaded;
                _lastConfigWrite = GetConfigWriteTime();
            }

            _log.Write("Information", "automation_config_reloaded", "Automation rules reloaded.", new
            {
                ruleCount = loaded.Rules.Count,
                loaded.ActiveProfile,
            });
        }
        catch (Exception ex)
        {
            _log.Write(
                "Warning",
                "automation_config_reload_failed",
                "Could not reload automation rules.",
                exception: ex);
        }
    }

    private DateTime GetConfigWriteTime() =>
        File.Exists(_store.Path)
            ? File.GetLastWriteTimeUtc(_store.Path)
            : DateTime.MinValue;

    private static bool DeviceMatches(string expected, string actual) =>
        string.IsNullOrWhiteSpace(expected) ||
        string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static bool ValueMatches(AutomationRule rule, string actual)
    {
        if (rule.Trigger == AutomationTriggerKind.RfidUid)
        {
            return string.Equals(
                HubWireProtocol.NormalizeUid(rule.Match),
                HubWireProtocol.NormalizeUid(actual),
                StringComparison.OrdinalIgnoreCase);
        }

        if (rule.Trigger is AutomationTriggerKind.AnalogAbove or AutomationTriggerKind.AnalogBelow)
        {
            if (!double.TryParse(rule.Match, out var threshold) ||
                !double.TryParse(actual, out var value))
            {
                return false;
            }

            return rule.Trigger == AutomationTriggerKind.AnalogAbove
                ? value > threshold
                : value < threshold;
        }

        return string.IsNullOrWhiteSpace(rule.Match) ||
               string.Equals(rule.Match, actual, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetValue(JsonElement data)
    {
        foreach (var name in new[] { "uid", "value", "state" })
        {
            if (data.TryGetProperty(name, out var node))
            {
                return node.ValueKind == JsonValueKind.String
                    ? node.GetString() ?? ""
                    : node.GetRawText();
            }
        }

        return "";
    }

    private static int ParseInt(string value, int fallback) =>
        int.TryParse(value, out var parsed) ? parsed : fallback;

    public async ValueTask DisposeAsync()
    {
        _desktopEvents.Dispose();
        _watcher.Dispose();
        _executionGate.Dispose();
        await Task.CompletedTask;
    }
}
