using System.Text.Json.Serialization;

namespace ESP32Hub.Protocol;

[JsonConverter(typeof(JsonStringEnumConverter<AutomationTriggerKind>))]
public enum AutomationTriggerKind
{
    RfidAny,
    RfidUid,
    ButtonPressed,
    ButtonReleased,
    AnalogChanged,
    AnalogAbove,
    AnalogBelow,
    DigitalHigh,
    DigitalLow,
    HubConnected,
    HubDisconnected,
    TimerInterval,
    MouseLeftClicked,
    MouseRightClicked,
    AppStarted,
}

[JsonConverter(typeof(JsonStringEnumConverter<AutomationActionKind>))]
public enum AutomationActionKind
{
    DeviceOn,
    DeviceOff,
    DeviceToggle,
    DeviceBlink,
    BuzzerBeep,
    SetSystemVolume,
    VolumeUp,
    VolumeDown,
    MuteToggle,
    MediaPlayPause,
    OpenPath,
    OpenUrl,
    RunCommand,
    LockWindows,
    SendHotkey,
    Wait,
    WriteLog,
    SwitchProfile,
}

public sealed class AutomationConfiguration
{
    public int SchemaVersion { get; set; } = 2;
    public string ActiveProfile { get; set; } = "Main";
    public List<string> Profiles { get; set; } = ["Main"];
    public List<AutomationRule> Rules { get; set; } = [];
}

public sealed record AutomationRule(
    string Id,
    string Name,
    bool Enabled,
    string Profile,
    AutomationTriggerKind Trigger,
    string Device,
    string Match,
    int CooldownMs,
    IReadOnlyList<AutomationAction> Actions);

public sealed record AutomationAction(
    AutomationActionKind Kind,
    string Target,
    string Value,
    int Repeat = 1);

public static class AutomationCatalog
{
    public static IReadOnlyDictionary<AutomationTriggerKind, string> TriggerLabels { get; } =
        new Dictionary<AutomationTriggerKind, string>
        {
            [AutomationTriggerKind.MouseLeftClicked] = "Windows - Left mouse clicked",
            [AutomationTriggerKind.MouseRightClicked] = "Windows - Right mouse clicked",
            [AutomationTriggerKind.AppStarted] = "Windows - Specific app opened",
            [AutomationTriggerKind.RfidAny] = "RFID · Any card scanned",
            [AutomationTriggerKind.RfidUid] = "RFID · Specific UID",
            [AutomationTriggerKind.ButtonPressed] = "Button · Pressed",
            [AutomationTriggerKind.ButtonReleased] = "Button · Released",
            [AutomationTriggerKind.AnalogChanged] = "Analog · Value changed",
            [AutomationTriggerKind.AnalogAbove] = "Analog · Above threshold",
            [AutomationTriggerKind.AnalogBelow] = "Analog · Below threshold",
            [AutomationTriggerKind.DigitalHigh] = "Digital input · HIGH",
            [AutomationTriggerKind.DigitalLow] = "Digital input · LOW",
            [AutomationTriggerKind.HubConnected] = "Hub · Connected",
            [AutomationTriggerKind.HubDisconnected] = "Hub · Disconnected",
            [AutomationTriggerKind.TimerInterval] = "Timer · Every interval",
        };

    public static IReadOnlyDictionary<AutomationActionKind, string> ActionLabels { get; } =
        new Dictionary<AutomationActionKind, string>
        {
            [AutomationActionKind.DeviceOn] = "Device · Turn ON",
            [AutomationActionKind.DeviceOff] = "Device · Turn OFF",
            [AutomationActionKind.DeviceToggle] = "Device · Toggle",
            [AutomationActionKind.DeviceBlink] = "LED · Blink",
            [AutomationActionKind.BuzzerBeep] = "Buzzer · Beep pattern",
            [AutomationActionKind.SetSystemVolume] = "Audio · Set system volume",
            [AutomationActionKind.VolumeUp] = "Audio · Volume up",
            [AutomationActionKind.VolumeDown] = "Audio · Volume down",
            [AutomationActionKind.MuteToggle] = "Audio · Toggle mute",
            [AutomationActionKind.MediaPlayPause] = "Media · Play / pause",
            [AutomationActionKind.OpenPath] = "Windows · Open app or file",
            [AutomationActionKind.OpenUrl] = "Windows · Open website",
            [AutomationActionKind.RunCommand] = "Windows · Run configured command",
            [AutomationActionKind.LockWindows] = "Windows · Lock PC",
            [AutomationActionKind.SendHotkey] = "Keyboard · Send hotkey",
            [AutomationActionKind.Wait] = "Automation · Wait",
            [AutomationActionKind.WriteLog] = "Automation · Write log",
            [AutomationActionKind.SwitchProfile] = "Automation · Switch profile",
        };
}
