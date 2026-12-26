using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ESP32Hub.Manager.Services;
using ESP32Hub.Protocol;

namespace ESP32Hub.Manager;

public partial class MainWindow : Window
{
    private readonly HubControlClient _client = new();
    private readonly AutomationStore _automationStore = new();
    private readonly ObservableCollection<ActivityView> _activity = [];
    private readonly ObservableCollection<DeviceView> _deviceViews = [];
    private readonly ObservableCollection<LogView> _logViews = [];
    private readonly ObservableCollection<AutomationView> _automationViews = [];
    private readonly Dictionary<string, ScrollViewer> _pages;
    private readonly List<Button> _navigation;
    private List<DeviceDefinition> _devices = [];
    private HubServiceConfig _serviceConfig = new();
    private AutomationConfiguration _automations = new();
    private string _editingAutomationId = "";
    private bool _clearFooterWhenTransportOnline;

    public MainWindow()
    {
        InitializeComponent();

        _pages = new Dictionary<string, ScrollViewer>(StringComparer.OrdinalIgnoreCase)
        {
            ["Dashboard"] = DashboardPage,
            ["Devices"] = DevicesPage,
            ["Connectivity"] = ConnectivityPage,
            ["Rfid"] = RfidPage,
            ["Automations"] = AutomationsPage,
            ["Diagnostics"] = DiagnosticsPage,
        };
        _navigation =
        [
            DashboardNav,
            DevicesNav,
            ConnectivityNav,
            RfidNav,
            AutomationsNav,
            DiagnosticsNav,
        ];

        ActivityList.ItemsSource = _activity;
        DevicesGrid.ItemsSource = _deviceViews;
        LogsGrid.ItemsSource = _logViews;
        AutomationList.ItemsSource = _automationViews;

        var safeBlocks = Enumerable.Range(1, 63)
            .Where(block => (block + 1) % 4 != 0)
            .ToArray();
        RfidTextBlockCombo.ItemsSource = safeBlocks;
        RfidHexBlockCombo.ItemsSource = safeBlocks;
        RfidTextBlockCombo.SelectedItem = 4;
        RfidHexBlockCombo.SelectedItem = 4;
        PreferredTransportCombo.ItemsSource =
            new[] { TransportKind.Usb, TransportKind.Wifi, TransportKind.Bluetooth };
        PreferredTransportCombo.SelectedItem = TransportKind.Usb;

        AutomationTriggerCombo.ItemsSource = Enum.GetValues<AutomationTriggerKind>()
            .Select(value => new Choice<AutomationTriggerKind>(
                value,
                TriggerLabel(value)))
            .ToArray();
        AutomationActionCombo.ItemsSource = Enum.GetValues<AutomationActionKind>()
            .Select(value => new Choice<AutomationActionKind>(
                value,
                ActionLabel(value)))
            .ToArray();
        AutomationTriggerCombo.DisplayMemberPath = nameof(Choice<AutomationTriggerKind>.Label);
        AutomationActionCombo.DisplayMemberPath = nameof(Choice<AutomationActionKind>.Label);
        AutomationTriggerCombo.SelectedIndex = 0;
        AutomationActionCombo.SelectedIndex = 0;

        _client.ConnectionChanged += Client_ConnectionChanged;
        _client.EventReceived += Client_EventReceived;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _automations = await _automationStore.LoadAsync();
        RefreshAutomationViews();
        _client.Start();
    }

    private async void MainWindow_Closed(object? sender, EventArgs e) =>
        await _client.DisposeAsync();

    private void Client_ConnectionChanged(bool connected, string detail)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            ServiceDot.Fill = FindBrush(connected ? "Green" : "Amber");
            ServiceStatusText.Text = connected ? "Service connected" : "Service unavailable";
            LegacyBridgeStatusText.Text = connected ? "Bridge ready" : "Service unavailable";
            DiagServiceText.Text = connected ? "Online" : "Offline";
            DiagServiceDetail.Text = detail;
            FooterText.Text = connected
                ? "ESP32 Hub Nexus • Boot service online"
                : $"ESP32 Hub Nexus • {detail}";
            if (connected)
            {
                await RefreshAllAsync();
            }
        });
    }

    private void Client_EventReceived(string eventName, JsonElement data)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            switch (eventName)
            {
                case "status.changed":
                    UpdateStatus(data.Deserialize<HubStatus>(JsonDefaults.Options));
                    break;
                case "devices.changed":
                    SetDevices(data.Deserialize<List<DeviceDefinition>>(JsonDefaults.Options) ?? []);
                    break;
                case "wifi.changed":
                    UpdateWifi(data.Deserialize<WifiSettings>(JsonDefaults.Options));
                    break;
                case "rfid.changed":
                    UpdateRfid(data.Deserialize<RfidStatus>(JsonDefaults.Options));
                    break;
                case "hub.event":
                {
                    var hubEvent = data.Deserialize<HubEvent>(JsonDefaults.Options);
                    if (hubEvent is not null)
                    {
                        AddActivity(hubEvent);
                    }

                    break;
                }
                case "log.entry":
                    if (DiagnosticsPage.Visibility == Visibility.Visible)
                    {
                        await RefreshLogsAsync();
                    }

                    break;
            }
        });
    }

    private async Task RefreshAllAsync()
    {
        try
        {
            var statusTask = _client.RequestAsync("status.get");
            var devicesTask = _client.RequestAsync("devices.list");
            var wifiTask = _client.RequestAsync("wifi.status");
            var rfidTask = _client.RequestAsync("rfid.status");
            var configTask = _client.RequestAsync("config.get");
            var portsTask = _client.RequestAsync("serial.ports");
            await Task.WhenAll(statusTask, devicesTask, wifiTask, rfidTask, configTask, portsTask);

            UpdateStatus((await statusTask).Deserialize<HubStatus>(JsonDefaults.Options));
            SetDevices((await devicesTask).Deserialize<List<DeviceDefinition>>(JsonDefaults.Options) ?? []);
            UpdateWifi((await wifiTask).Deserialize<WifiSettings>(JsonDefaults.Options));
            UpdateRfid((await rfidTask).Deserialize<RfidStatus>(JsonDefaults.Options));
            _serviceConfig = (await configTask).Deserialize<HubServiceConfig>(JsonDefaults.Options)
                ?? new HubServiceConfig();
            PopulateConnectivity(
                _serviceConfig,
                (await portsTask).Deserialize<string[]>(JsonDefaults.Options) ?? []);
        }
        catch (Exception ex)
        {
            ShowFooterError(ex.Message);
        }
    }

    private void UpdateStatus(HubStatus? status)
    {
        if (status is null)
        {
            return;
        }

        var online = status.Transport.Phase == ConnectionPhase.Online;
        var color = online ? "Green" :
            status.Transport.Phase is ConnectionPhase.Connecting or ConnectionPhase.Handshaking
                ? "Amber"
                : "Red";
        HeroStatusText.Text = status.Transport.Phase.ToString().ToUpperInvariant();
        HeroStatusText.Foreground = FindBrush(color);
        HeroEndpointText.Text = string.IsNullOrWhiteSpace(status.Transport.Endpoint)
            ? " Looking for an ESP32..."
            : $" {status.Transport.Kind} • {status.Transport.Endpoint}";
        HeroTitleText.Text = online
            ? $"{status.Transport.Kind} connection is healthy"
            : "Keeping the hub resilient";
        HeroDetailText.Text = string.IsNullOrWhiteSpace(status.Transport.Detail)
            ? "The service is trying your connection priority automatically."
            : status.Transport.Detail;
        MetricTransport.Text = status.Transport.Kind == TransportKind.None
            ? "—"
            : status.Transport.Kind.ToString();
        MetricTransportDetail.Text = status.Transport.Phase.ToString();
        MetricLegacyClients.Text = status.ConnectedLegacyClients.ToString();
        LegacyBridgeStatusText.Text = status.ConnectedLegacyClients > 0
            ? $"{status.ConnectedLegacyClients} client connected"
            : "Ready on localhost:5050";
        DiagFirmwareText.Text = status.Capabilities?.FirmwareVersion ?? "—";
        DiagFirmwareDetail.Text = status.Capabilities is null
            ? "Not reported"
            : $"{status.Capabilities.Board} • protocol v{status.Capabilities.ProtocolVersion}";
        DiagErrorText.Text = string.IsNullOrWhiteSpace(status.LastError)
            ? "None"
            : status.LastError;
        if (online && _clearFooterWhenTransportOnline)
        {
            FooterText.Foreground = FindBrush("TextMuted");
            FooterText.Text =
                $"ESP32 Hub Nexus â€¢ {status.Transport.Kind} {status.Transport.Endpoint} online";
            _clearFooterWhenTransportOnline = false;
        }
    }

    private void SetDevices(IReadOnlyList<DeviceDefinition> devices)
    {
        _devices = devices.ToList();
        var filter = DeviceSearchBox.Text.Trim();
        var shown = string.IsNullOrWhiteSpace(filter)
            ? _devices
            : _devices.Where(device =>
                    device.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    device.Type.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();

        _deviceViews.Clear();
        foreach (var device in shown)
        {
            _deviceViews.Add(new DeviceView(
                device,
                device.Name,
                DeviceTemplates.Get(device.Type).DisplayName,
                string.Join(", ", device.Pins.Select(pin => $"GPIO {pin}")),
                "—",
                device.Enabled ? "Enabled" : "Disabled"));
        }

        MetricDevices.Text = _devices.Count.ToString();
        MetricDevicesDetail.Text = $"{_devices.Count(device => device.Enabled)} enabled";
        DeviceEmptyCard.Visibility = _devices.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        var names = _devices.Select(device => device.Name).Prepend("").ToArray();
        AutomationDeviceCombo.ItemsSource = names;
        AutomationTargetCombo.ItemsSource = names;
    }

    private void UpdateWifi(WifiSettings? wifi)
    {
        if (wifi is null)
        {
            return;
        }

        MetricWifi.Text = wifi.Connected ? $"{wifi.SignalDbm} dBm" : "Offline";
        MetricWifiDetail.Text = string.IsNullOrWhiteSpace(wifi.Ssid) ? "Not configured" : wifi.Ssid;
        CurrentWifiSsidText.Text = string.IsNullOrWhiteSpace(wifi.Ssid) ? "Not configured" : wifi.Ssid;
        CurrentWifiIpText.Text = wifi.Connected
            ? $"{wifi.IpAddress} • {wifi.Hostname}.local"
            : "Not connected";
        CurrentWifiSignalText.Text = wifi.Connected ? $"{wifi.SignalDbm} dBm" : "—";
        CurrentWifiStoredText.Text = wifi.HasStoredPassword ? "Yes" : "No";
    }

    private void UpdateRfid(RfidStatus? rfid)
    {
        if (rfid is null)
        {
            return;
        }

        RfidReadyText.Text = rfid.Ready
            ? "Reader ready"
            : rfid.Configured ? "Reader offline" : "Reader not configured";
        RfidReadyText.Foreground = FindBrush(rfid.Ready ? "Green" : "Amber");
        RfidReaderText.Text = string.IsNullOrWhiteSpace(rfid.DeviceName)
            ? "Add an RC522 device to begin"
            : $"{rfid.DeviceName} • {rfid.ReaderVersion}";
        RfidUidText.Text = string.IsNullOrWhiteSpace(rfid.LastUid) ? "—" : rfid.LastUid;
        RfidScanTimeText.Text = rfid.LastScanAt is null
            ? "Present a card to the reader"
            : $"Scanned {rfid.LastScanAt.Value.ToLocalTime():g}";
    }

    private void PopulateConnectivity(HubServiceConfig config, IReadOnlyList<string> ports)
    {
        UsbEnabledCheck.IsChecked = config.Usb.Enabled;
        WifiEnabledCheck.IsChecked = config.Wifi.Enabled;
        BluetoothEnabledCheck.IsChecked = config.Bluetooth.Enabled;
        var usbPorts = ports.Prepend("AUTO").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        UsbPortCombo.ItemsSource = usbPorts;
        UsbPortCombo.Text = config.Usb.Port;
        BluetoothPortCombo.ItemsSource = ports;
        BluetoothPortCombo.Text = config.Bluetooth.Port;
        WifiHostBox.Text = config.Wifi.Host;
        WifiPortBox.Text = config.Wifi.Port.ToString();
        var preferred = config.TransportPriority.FirstOrDefault(item =>
            item is TransportKind.Usb or TransportKind.Wifi or TransportKind.Bluetooth);
        PreferredTransportCombo.SelectedItem =
            preferred == TransportKind.None ? TransportKind.Usb : preferred;
        UpdatePriorityLabels(BuildTransportPriority(
            (TransportKind)PreferredTransportCombo.SelectedItem));
    }

    private void PreferredTransport_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreferredTransportCombo.SelectedItem is TransportKind preferred &&
            PriorityFirstText is not null)
        {
            UpdatePriorityLabels(BuildTransportPriority(preferred));
        }
    }

    private static List<TransportKind> BuildTransportPriority(TransportKind preferred) =>
        new[] { preferred, TransportKind.Usb, TransportKind.Wifi, TransportKind.Bluetooth }
            .Where(item => item is TransportKind.Usb or TransportKind.Wifi or TransportKind.Bluetooth)
            .Distinct()
            .ToList();

    private void UpdatePriorityLabels(IReadOnlyList<TransportKind> priority)
    {
        var labels = priority.Select(TransportLabel).ToArray();
        PriorityFirstText.Text = $"1  {labels[0]}";
        PrioritySecondText.Text = $"2  {labels[1]}";
        PriorityThirdText.Text = $"3  {labels[2]}";
    }

    private static string TransportLabel(TransportKind kind) =>
        kind == TransportKind.Wifi ? "Wi-Fi" : kind.ToString();

    private void AddActivity(HubEvent hubEvent)
    {
        var detail = hubEvent.Data.ValueKind == JsonValueKind.Object
            ? string.Join(", ", hubEvent.Data.EnumerateObject().Select(property =>
                $"{property.Name}: {FormatJsonValue(property.Value)}"))
            : FormatJsonValue(hubEvent.Data);
        _activity.Insert(0, new ActivityView(
            hubEvent.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
            string.IsNullOrWhiteSpace(hubEvent.Device) ? "Hub" : hubEvent.Device,
            $"{hubEvent.Name} • {detail}"));
        while (_activity.Count > 25)
        {
            _activity.RemoveAt(_activity.Count - 1);
        }
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var pageName = button.Name.Replace("Nav", "", StringComparison.Ordinal);
        ShowPage(pageName, button);
    }

    private void ShowPage(string pageName, Button navigation)
    {
        foreach (var page in _pages.Values)
        {
            page.Visibility = Visibility.Collapsed;
        }

        var selected = _pages[pageName];
        selected.Visibility = Visibility.Visible;
        selected.Opacity = 0;
        PageTranslate.Y = 12;
        selected.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190)));
        PageTranslate.BeginAnimation(
            System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        foreach (var item in _navigation)
        {
            item.Tag = ReferenceEquals(item, navigation) ? "Active" : null;
        }

        if (pageName == "Diagnostics")
        {
            _ = RefreshLogsAsync();
        }
    }

    private void ShowConnectivity_Click(object sender, RoutedEventArgs e) =>
        ShowPage("Connectivity", ConnectivityNav);

    private void ShowRfid_Click(object sender, RoutedEventArgs e) =>
        ShowPage("Rfid", RfidNav);

    // The control app never owns or resets a firmware transport.  It only asks
    // the service for its current state; recovery and failover are service work.
    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAllAsync();
        FooterText.Text = "Status refreshed. The Hub service manages reconnection automatically.";
        FooterText.Foreground = (Brush)FindResource("Cyan");
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RefreshAllAsync();

    private async void AddDevice_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new DeviceWizardWindow(_devices) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
        {
            await SaveDeviceAsync(dialog.Result);
        }
    }

    private async void EditDevice_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesGrid.SelectedItem is not DeviceView selected)
        {
            ShowFooterError("Select a device to edit.");
            return;
        }

        var dialog = new DeviceWizardWindow(_devices, selected.Device) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
        {
            await SaveDeviceAsync(dialog.Result);
        }
    }

    private async Task SaveDeviceAsync(DeviceDefinition device)
    {
        await RunUiActionAsync(
            async () =>
            {
                await _client.RequestAsync("device.upsert", new { device });
                await Task.Delay(200);
                SetDevices((await _client.RequestAsync("devices.list"))
                    .Deserialize<List<DeviceDefinition>>(JsonDefaults.Options) ?? []);
                return JsonDefaults.EmptyObject();
            },
            $"{device.Name} saved.");
    }

    private async void DeleteDevice_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesGrid.SelectedItem is not DeviceView selected)
        {
            ShowFooterError("Select a device to delete.");
            return;
        }

        if (MessageBox.Show(
                $"Remove “{selected.Name}” from the ESP32?",
                "Delete device",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunUiActionAsync(
            () => _client.RequestAsync("device.delete", new { name = selected.Name }),
            $"{selected.Name} removed.");
    }

    private void DevicesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private async void TestDevice_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesGrid.SelectedItem is not DeviceView selected)
        {
            ShowFooterError("Select a device to test.");
            return;
        }

        await RunUiActionAsync(
            () => selected.Device.Type == DeviceType.Buzzer
                ? _client.RequestAsync("device.write", new { name = selected.Name, effect = "beep", pattern = "180" })
                : _client.RequestAsync("device.write", new { name = selected.Name, value = 1, mode = "set" }),
            selected.Device.Type == DeviceType.Buzzer
                ? $"Buzzer test sent to {selected.Name}."
                : $"Test ON sent to {selected.Name}. Turn it OFF from an automation or device control.");
    }

    private void DeviceSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        SetDevices(_devices);

    private async void SaveConnectivity_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(WifiPortBox.Text, out var wifiPort) || wifiPort is < 1 or > 65535)
        {
            ShowFooterError("Wi-Fi port must be from 1 to 65535.");
            return;
        }

        _serviceConfig.Usb.Enabled = UsbEnabledCheck.IsChecked == true;
        _serviceConfig.Usb.Port = string.IsNullOrWhiteSpace(UsbPortCombo.Text)
            ? "AUTO"
            : UsbPortCombo.Text.Trim();
        _serviceConfig.Wifi.Enabled = WifiEnabledCheck.IsChecked == true;
        _serviceConfig.Wifi.Host = WifiHostBox.Text.Trim();
        _serviceConfig.Wifi.Port = wifiPort;
        _serviceConfig.Bluetooth.Enabled = BluetoothEnabledCheck.IsChecked == true;
        _serviceConfig.Bluetooth.Port = BluetoothPortCombo.Text.Trim();
        var preferred = PreferredTransportCombo.SelectedItem is TransportKind selected
            ? selected
            : TransportKind.Usb;
        _serviceConfig.TransportPriority = BuildTransportPriority(preferred);

        await RunUiActionAsync(
            () => _client.RequestAsync("config.save", new { config = _serviceConfig }),
            "Connection settings saved. The active connection was left running.");
    }

    private async void ScanWifi_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(
            async () =>
            {
                var data = await _client.RequestAsync("wifi.scan");
                var networks = data.Deserialize<List<WifiNetwork>>(JsonDefaults.Options) ?? [];
                ProvisionSsidCombo.ItemsSource = networks;
                ProvisionSsidCombo.DisplayMemberPath = nameof(WifiNetwork.Ssid);
                if (networks.Count > 0)
                {
                    ProvisionSsidCombo.SelectedIndex = 0;
                }

                return data;
            },
            "Wi-Fi scan complete.");
    }

    private async void ProvisionWifi_Click(object sender, RoutedEventArgs e)
    {
        var ssid = ProvisionSsidCombo.SelectedItem is WifiNetwork network
            ? network.Ssid
            : ProvisionSsidCombo.Text.Trim();
        await RunUiActionAsync(
            () => _client.RequestAsync("wifi.configure", new
            {
                ssid,
                password = ProvisionPasswordBox.Password,
                hostname = ProvisionHostnameBox.Text.Trim(),
            }),
            "Wi-Fi saved. The ESP32 is restarting and will reconnect automatically.");
        ProvisionPasswordBox.Clear();
    }

    private void RfidText_TextChanged(object sender, TextChangedEventArgs e)
    {
        var bytes = Encoding.UTF8.GetByteCount(RfidTextBox.Text);
        RfidTextCountText.Text = $"{bytes} / 16 bytes";
        RfidTextCountText.Foreground = FindBrush(bytes <= 16 ? "TextMuted" : "Red");
    }

    private async void ReadRfidText_Click(object sender, RoutedEventArgs e) =>
        await ReadRfidAsync((int)(RfidTextBlockCombo.SelectedItem ?? 4), true);

    private async void ReadRfidHex_Click(object sender, RoutedEventArgs e) =>
        await ReadRfidAsync((int)(RfidHexBlockCombo.SelectedItem ?? 4), false);

    private async Task ReadRfidAsync(int block, bool textMode)
    {
        await RunUiActionAsync(
            async () =>
            {
                var result = await _client.RequestAsync("rfid.read", new { block });
                var hex = GetString(result, "hex");
                var textValue = GetString(result, "text");
                if (textMode)
                {
                    RfidTextBox.Text = textValue;
                }
                else
                {
                    RfidHexBox.Text = hex;
                }

                ShowRfidResult(
                    $"Block {block} read successfully. UID {GetString(result, "uid")}");
                return result;
            },
            $"RFID block {block} read.");
    }

    private async void WriteRfidText_Click(object sender, RoutedEventArgs e)
    {
        var bytes = Encoding.UTF8.GetBytes(RfidTextBox.Text);
        if (bytes.Length > 16)
        {
            ShowRfidResult("Text is longer than 16 UTF-8 bytes.", true);
            return;
        }

        var padded = new byte[16];
        Array.Copy(bytes, padded, bytes.Length);
        await WriteRfidAsync(
            (int)(RfidTextBlockCombo.SelectedItem ?? 4),
            Convert.ToHexString(padded));
    }

    private async void WriteRfidHex_Click(object sender, RoutedEventArgs e) =>
        await WriteRfidAsync(
            (int)(RfidHexBlockCombo.SelectedItem ?? 4),
            RfidHexBox.Text);

    private async Task WriteRfidAsync(int block, string hex)
    {
        await RunUiActionAsync(
            async () =>
            {
                var result = await _client.RequestAsync("rfid.write", new { block, hex });
                var verified = !result.TryGetProperty("verified", out var node) || node.GetBoolean();
                ShowRfidResult(
                    verified
                        ? $"Block {block} was written and verified."
                        : $"Block {block} was written but verification did not match.",
                    !verified);
                return result;
            },
            $"RFID block {block} write completed.");
    }

    private void ShowRfidResult(string message, bool error = false)
    {
        RfidResultPanel.Visibility = Visibility.Visible;
        RfidResultPanel.Background = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(error ? "#2A1C24" : "#142B2B"));
        RfidResultText.Foreground = FindBrush(error ? "Red" : "Green");
        RfidResultText.Text = message;
    }

    private void NewAutomation_Click(object sender, RoutedEventArgs e)
    {
        _editingAutomationId = "";
        AutomationList.SelectedItem = null;
        AutomationNameBox.Text = "New automation";
        AutomationTriggerCombo.SelectedIndex = 0;
        AutomationDeviceCombo.Text = "";
        AutomationMatchBox.Text = "";
        AutomationActionCombo.SelectedIndex = 0;
        AutomationTargetCombo.Text = "";
        AutomationValueBox.Text = "";
        AutomationEnabledCheck.IsChecked = true;
        AutomationNameBox.Focus();
        AutomationNameBox.SelectAll();
    }

    private async void SaveAutomation_Click(object sender, RoutedEventArgs e)
    {
        if (AutomationTriggerCombo.SelectedItem is not Choice<AutomationTriggerKind> trigger ||
            AutomationActionCombo.SelectedItem is not Choice<AutomationActionKind> action)
        {
            ShowFooterError("Choose a trigger and action.");
            return;
        }

        var name = AutomationNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowFooterError("Give the automation a name.");
            return;
        }

        var id = string.IsNullOrWhiteSpace(_editingAutomationId)
            ? $"rule-{Guid.NewGuid():N}"
            : _editingAutomationId;
        var rule = new AutomationRule(
            id,
            name,
            AutomationEnabledCheck.IsChecked == true,
            _automations.ActiveProfile,
            trigger.Value,
            AutomationDeviceCombo.Text.Trim(),
            AutomationMatchBox.Text.Trim(),
            750,
            [
                new AutomationAction(
                    action.Value,
                    AutomationTargetCombo.Text.Trim(),
                    AutomationValueBox.Text.Trim()),
            ]);
        _automations.Rules.RemoveAll(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        _automations.Rules.Add(rule);
        await _automationStore.SaveAsync(_automations);
        _editingAutomationId = id;
        RefreshAutomationViews();
        FooterText.Text = $"Automation “{name}” saved for the background Agent.";
    }

    private void AutomationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AutomationList.SelectedItem is not AutomationView selected)
        {
            return;
        }

        var rule = selected.Rule;
        _editingAutomationId = rule.Id;
        AutomationNameBox.Text = rule.Name;
        AutomationTriggerCombo.SelectedItem = AutomationTriggerCombo.Items
            .Cast<Choice<AutomationTriggerKind>>()
            .FirstOrDefault(item => item.Value == rule.Trigger);
        AutomationDeviceCombo.Text = rule.Device;
        AutomationMatchBox.Text = rule.Match;
        var action = rule.Actions.FirstOrDefault();
        if (action is not null)
        {
            AutomationActionCombo.SelectedItem = AutomationActionCombo.Items
                .Cast<Choice<AutomationActionKind>>()
                .FirstOrDefault(item => item.Value == action.Kind);
            AutomationTargetCombo.Text = action.Target;
            AutomationValueBox.Text = action.Value;
        }

        AutomationEnabledCheck.IsChecked = rule.Enabled;
    }

    private async void DeleteAutomation_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_editingAutomationId))
        {
            ShowFooterError("Select an automation to delete.");
            return;
        }

        _automations.Rules.RemoveAll(rule =>
            string.Equals(rule.Id, _editingAutomationId, StringComparison.OrdinalIgnoreCase));
        await _automationStore.SaveAsync(_automations);
        _editingAutomationId = "";
        RefreshAutomationViews();
        NewAutomation_Click(sender, e);
        FooterText.Text = "Automation deleted.";
    }

    private void RefreshAutomationViews()
    {
        _automationViews.Clear();
        foreach (var rule in _automations.Rules.OrderBy(rule => rule.Name))
        {
            var action = rule.Actions.FirstOrDefault();
            var summary = $"{AutomationCatalog.TriggerLabels[rule.Trigger]} → " +
                          (action is null
                              ? "No action"
                              : AutomationCatalog.ActionLabels[action.Kind]);
            _automationViews.Add(new AutomationView(rule, rule.Name, summary));
        }
    }

    private static string TriggerLabel(AutomationTriggerKind value) =>
        AutomationCatalog.TriggerLabels.TryGetValue(value, out var label)
            ? label
            : value switch
            {
                AutomationTriggerKind.MouseLeftClicked => "Windows - Left mouse clicked",
                AutomationTriggerKind.MouseRightClicked => "Windows - Right mouse clicked",
                AutomationTriggerKind.AppStarted => "Windows - Specific app opened",
                _ => value.ToString(),
            };

    private static string ActionLabel(AutomationActionKind value) =>
        AutomationCatalog.ActionLabels.TryGetValue(value, out var label) ? label : value.ToString();

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e) =>
        await RefreshLogsAsync();

    private async Task RefreshLogsAsync()
    {
        if (!_client.IsConnected)
        {
            return;
        }

        try
        {
            var data = await _client.RequestAsync("diagnostics.logs", new { count = 400 });
            _logViews.Clear();
            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in data.EnumerateArray().Reverse())
                {
                    _logViews.Add(new LogView(
                        GetDateTime(entry, "timestamp").ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                        GetString(entry, "level"),
                        GetString(entry, "component"),
                        GetString(entry, "eventId"),
                        GetString(entry, "message")));
                }
            }
        }
        catch (Exception ex)
        {
            ShowFooterError(ex.Message);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ESP32Hub",
            "logs");
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
        {
            UseShellExecute = true,
        });
    }

    private async Task RunUiActionAsync(
        Func<Task<JsonElement>> action,
        string successMessage)
    {
        try
        {
            await action();
            FooterText.Foreground = FindBrush("TextMuted");
            FooterText.Text = successMessage;
        }
        catch (HubControlException ex)
        {
            ShowFooterError($"{ex.Error.Message} {ex.Error.SuggestedAction}".Trim());
        }
        catch (Exception ex)
        {
            ShowFooterError(ex.Message);
        }
    }

    private void ShowFooterError(string message)
    {
        _clearFooterWhenTransportOnline =
            message.Contains("transport disconnected", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("reconnecting", StringComparison.OrdinalIgnoreCase);
        FooterText.Text = message;
        var red = ((SolidColorBrush)FindBrush("Red")).Color;
        var muted = ((SolidColorBrush)FindBrush("TextMuted")).Color;
        var brush = new SolidColorBrush(red);
        FooterText.Foreground = brush;
        brush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new ColorAnimation(red, muted, TimeSpan.FromSeconds(5)));
    }

    private Brush FindBrush(string key) =>
        (Brush)Application.Current.Resources[key];

    private static string FormatJsonValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : value.GetRawText();

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var node)
            ? node.ValueKind == JsonValueKind.String
                ? node.GetString() ?? ""
                : node.GetRawText()
            : "";

    private static DateTimeOffset GetDateTime(JsonElement element, string property) =>
        element.TryGetProperty(property, out var node) &&
        node.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(node.GetString(), out var value)
            ? value
            : DateTimeOffset.MinValue;

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ButtonState == MouseButtonState.Pressed && e.GetPosition(this).Y <= 58)
        {
            DragMove();
        }
    }
}

public sealed record DeviceView(
    DeviceDefinition Device,
    string Name,
    string Type,
    string PinsLabel,
    string State,
    string Status);

public sealed record ActivityView(string Time, string Device, string Detail);

public sealed record LogView(
    string Time,
    string Level,
    string Component,
    string EventId,
    string Message);

public sealed record AutomationView(
    AutomationRule Rule,
    string Name,
    string Summary);

public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}
