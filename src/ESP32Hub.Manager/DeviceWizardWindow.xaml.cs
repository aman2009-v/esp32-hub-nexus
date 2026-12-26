using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ESP32Hub.Protocol;

namespace ESP32Hub.Manager;

public partial class DeviceWizardWindow : Window
{
    private readonly IReadOnlyList<DeviceDefinition> _existing;
    private readonly DeviceDefinition? _editing;
    private DeviceTemplate? _selectedTemplate;
    private List<PinFieldView> _pinFields = [];

    public DeviceWizardWindow(
        IReadOnlyList<DeviceDefinition> existing,
        DeviceDefinition? editing = null)
    {
        InitializeComponent();
        _existing = existing;
        _editing = editing;
        TemplateItems.ItemsSource = DeviceTemplates.All;

        if (editing is not null)
        {
            Title = "Edit Device";
            WizardTitle.Text = "Edit device";
            WizardSubtitle.Text = "Review the module and pins. Changes are validated before they reach the ESP32.";
            SelectTemplate(DeviceTemplates.Get(editing.Type));
        }
    }

    public DeviceDefinition? Result { get; private set; }

    private void Template_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DeviceType type })
        {
            SelectTemplate(DeviceTemplates.Get(type));
        }
    }

    private void SelectTemplate(DeviceTemplate template)
    {
        _selectedTemplate = template;
        SelectedIcon.Text = template.IconGlyph;
        SelectedTypeTitle.Text = template.DisplayName;
        SelectedDescription.Text = template.Description;
        PinGuidanceText.Text = string.Join(
            Environment.NewLine,
            template.Pins.Select((pin, index) =>
                $"{pin.Label}: {pin.Hint}  Suggested GPIO {template.SuggestedPins.ElementAtOrDefault(index)}"));

        var values = _editing?.Type == template.Type
            ? _editing.Pins
            : template.SuggestedPins;
        _pinFields = template.Pins
            .Select((field, index) => new PinFieldView(
                field.Label,
                field.Hint,
                values.ElementAtOrDefault(index).ToString()))
            .ToList();
        PinFieldsItems.ItemsSource = _pinFields;

        DeviceNameBox.Text = _editing?.Name ?? template.DisplayName;
        DeviceEnabledCheck.IsChecked = _editing?.Enabled ?? true;
        ChooseStep.Visibility = Visibility.Collapsed;
        ConfigureStep.Visibility = Visibility.Visible;
        BackButton.Visibility = _editing is null ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = Visibility.Visible;
        DeviceNameBox.Focus();
        DeviceNameBox.SelectAll();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        ConfigureStep.Visibility = Visibility.Collapsed;
        ChooseStep.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;
        SaveButton.Visibility = Visibility.Collapsed;
        ValidationPanel.Visibility = Visibility.Collapsed;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTemplate is null)
        {
            return;
        }

        var name = DeviceNameBox.Text.Trim();
        var messages = new List<string>();
        if (name.Length is < 1 or > 48 || name.Contains('|'))
        {
            messages.Add("Use a device name from 1-48 characters without the | character.");
        }

        if (_existing.Any(device =>
                !string.Equals(device.Id, _editing?.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            messages.Add("Another device already uses this name.");
        }

        var pins = new List<int>();
        foreach (var field in _pinFields)
        {
            if (!int.TryParse(field.Value, out var pin))
            {
                messages.Add($"{field.Label} must be a GPIO number.");
            }
            else
            {
                pins.Add(pin);
            }
        }

        if (messages.Count == 0)
        {
            var pinIssues = PinValidation.Validate(
                _selectedTemplate.Type,
                pins,
                _existing,
                _editing?.Id ?? "");
            messages.AddRange(pinIssues
                .Where(issue => issue.IsBlocking)
                .Select(issue => issue.Message));

            var warnings = pinIssues
                .Where(issue => !issue.IsBlocking)
                .Select(issue => issue.Message)
                .ToArray();
            if (warnings.Length > 0)
            {
                var proceed = MessageBox.Show(
                    string.Join(Environment.NewLine, warnings) +
                    Environment.NewLine + Environment.NewLine +
                    "Save this configuration anyway?",
                    "GPIO warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (proceed != MessageBoxResult.Yes)
                {
                    return;
                }
            }
        }

        if (messages.Count > 0)
        {
            ValidationText.Text = string.Join(Environment.NewLine, messages);
            ValidationPanel.Visibility = Visibility.Visible;
            return;
        }

        Result = new DeviceDefinition(
            _editing?.Id ?? $"dev-{Guid.NewGuid():N}",
            name,
            _selectedTemplate.Type,
            pins,
            DeviceEnabledCheck.IsChecked == true,
            _editing?.Settings ?? JsonDefaults.EmptyObject());
        DialogResult = true;
    }
}

public sealed class PinFieldView : INotifyPropertyChanged
{
    private string _value;

    public PinFieldView(string label, string hint, string value)
    {
        Label = label;
        Hint = hint;
        _value = value;
    }

    public string Label { get; }
    public string Hint { get; }

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
            {
                return;
            }

            _value = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
