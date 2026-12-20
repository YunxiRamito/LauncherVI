using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Globalization.NumberFormatting;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<WorkshopInstalledRecord, Task>? CheckUpdateAsync { get; set; }
    private bool _modActionBusy;

    private StackPanel BuildModActions(string key, Func<Task>? menu, Func<Task>? check, Func<Task> uninstall)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Add(string label, string action, Func<Task> handler)
        {
            var button = CreateActionButton(label, $"Mod{action}_{key}");
            button.Click += async (_, _) =>
            {
                if (_modActionBusy) return;
                _modActionBusy = true;
                SoundRequested?.Invoke(this, "selected");
                try { await handler(); }
                catch (Exception error)
                {
                    LauncherLog.Write("workshop", $"Mod action {action} failed: {error.Message}");
                    StatusText.Text = T("modsActionFailed", "无法完成操作，请检查模组文件后重试。");
                }
                finally { _modActionBusy = false; }
            };
            actions.Children.Add(button);
        }
        if (menu is not null) Add(T("modsMenu", "菜单"), "Menu", menu);
        Add(T("aiCheckUpdate", "检查更新"), "Check", check ?? (() =>
        {
            StatusText.Text = T("modsNoUpdateSource", "此 Mod 没有独立更新源，请从原安装来源检查更新。");
            return Task.CompletedTask;
        }));
        Add(T("workshopUninstall", "卸载"), "Uninstall", uninstall);
        return actions;
    }

    private async Task<bool> ConfirmRemovalAsync(WorkshopInstalledRecord mod)
    {
        if (XamlRoot is not { } root) return false;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        var dialog = LauncherDialog.Create(root, theme, T("modsLocalConfirmUninstall", "确认卸载此 Mod 吗？"),
            LauncherDialog.Text($"{mod.EffectiveDisplayName}\n{mod.TargetRepo} · {mod.TargetVersion}\n{mod.InstalledPath}", theme),
            primaryButtonText: T("workshopUninstall", "卸载"), closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        return await LauncherDialog.ShowSerializedAsync(dialog, "mods") == ContentDialogResult.Primary;
    }

    // ContentDialog and Flyout are separate popup roots, outside SettingsPane's accent resources.
    private void ApplyMenuPalette(ResourceDictionary resources)
    {
        if (_menuHighContrast) return;
        resources["TextFillColorPrimaryBrush"] = _textBrush;
        resources["TextFillColorSecondaryBrush"] = _mutedBrush;
        resources["TextControlBorderBrushFocused"] = _accentBrush;
        resources["TextControlSelectionHighlightColor"] = _accentBrush;
        resources["ComboBoxItemPillFillBrush"] = _accentBrush;
        resources["ComboBoxItemBackgroundSelected"] = _accentSoftBrush;
        resources["ComboBoxItemForegroundSelected"] = _onAccentSoftBrush;
        var onAccent = new SolidColorBrush(LauncherDialogTheme.ContrastOn(((SolidColorBrush)_accentBrush).Color));
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            var brush = state switch
            {
                "PointerOver" => Resources["ModsAccentHoverBrush"],
                "Pressed" => Resources["ModsAccentPressedBrush"],
                _ => _accentBrush,
            };
            resources["ToggleSwitchFillOn" + state] = brush;
            resources["ToggleSwitchStrokeOn" + state] = brush;
            resources["ToggleSwitchKnobFillOn" + state] = onAccent;
            resources["SliderThumbBackground" + state] = brush;
            resources["SliderTrackValueFill" + state] = brush;
        }
    }

    private async Task ShowMenuAsync(ModMenu menu, string title)
    {
        if (XamlRoot is not { } root) return;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        var values = menu.Read();
        bool animate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        StackPanel Section()
        {
            var section = new StackPanel { Spacing = 12 };
            if (animate)
                section.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
            return section;
        }
        var panel = Section();
        panel.Children.Add(LauncherDialog.Text(T("modsMenuShared", "此 Mod 的所有仓库和版本共用以下设置。"), theme));
        var readers = new Dictionary<string, Func<JsonElement>>();
        var inputs = new Dictionary<string, (Control Control, Expander? Group, string Label)>();
        var resets = new List<Action>();
        void AddField(ModMenu.Field field, StackPanel parent, Expander? group = null)
        {
            string label = WorkshopItem.PickLocalized(field.Label, _language, field.Key);
            var current = values.TryGetValue(field.Key, out var value) && field.Accepts(value) ? value : field.Default;
            TextBlock Header(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
            Control control;
            switch (field.Type)
            {
                case "group":
                    var section = Section();
                    var expander = new Expander
                    {
                        Header = Header(label), IsExpanded = field.Expanded, Content = section,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    foreach (var child in field.Fields!) AddField(child, section, expander);
                    expander.Expanding += (_, _) => SoundRequested?.Invoke(this, "toggle");
                    expander.Collapsed += (_, _) => SoundRequested?.Invoke(this, "toggle");
                    control = expander;
                    break;
                case "number":
                    var format = new DecimalFormatter { IntegerDigits = 1, FractionDigits = 0, IsGrouped = false };
                    var number = new NumberBox
                    {
                        Header = Header(label), NumberFormatter = format, Minimum = field.Min, Maximum = field.Max,
                        SmallChange = field.Step, LargeChange = field.Step * 10,
                        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                        ValidationMode = NumberBoxValidationMode.Disabled, Value = current.GetDouble(),
                    };
                    readers[field.Key] = () => format.ParseDouble(number.Text) is double parsed && double.IsFinite(parsed)
                        ? JsonSerializer.SerializeToElement(parsed) : default;
                    resets.Add(() =>
                    {
                        number.Value = field.Default.GetDouble();
                        number.Text = format.FormatDouble(number.Value);
                    });
                    control = number;
                    break;
                case "text":
                    var text = new TextBox
                    {
                        Header = Header(label), MaxLength = field.MaxLength, Text = current.GetString()!,
                        AcceptsReturn = false, IsSpellCheckEnabled = false,
                    };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(text.Text);
                    resets.Add(() => text.Text = field.Default.GetString()!);
                    control = text;
                    break;
                case "color":
                case "hotkey":
                case "file":
                case "folder":
                    control = CreateMenuPicker(field, label, current.GetString()!, out var read, out var reset);
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(read());
                    resets.Add(reset);
                    break;
                case "toggle":
                    var toggle = new ToggleSwitch { Header = Header(label), IsOn = current.GetBoolean() };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(toggle.IsOn);
                    resets.Add(() => toggle.IsOn = field.Default.GetBoolean());
                    control = toggle;
                    break;
                case "slider":
                    var caption = Header($"{label} · {current.GetInt32()}");
                    var slider = new Slider { Minimum = field.Min, Maximum = field.Max, StepFrequency = 1,
                        Value = current.GetInt32(), Header = caption };
                    slider.ValueChanged += (_, e) => caption.Text = $"{label} · {e.NewValue:0}";
                    readers[field.Key] = () => JsonSerializer.SerializeToElement((int)Math.Round(slider.Value));
                    resets.Add(() => slider.Value = field.Default.GetInt32());
                    control = slider;
                    break;
                case "choice":
                    var combo = new ComboBox { Header = Header(label), ItemsSource = field.Choices,
                        SelectedItem = current.GetString(), HorizontalAlignment = HorizontalAlignment.Stretch };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(combo.SelectedItem as string);
                    resets.Add(() => combo.SelectedItem = field.Default.GetString());
                    control = combo;
                    break;
                default: throw new InvalidDataException();
            }
            AutomationProperties.SetName(control, label);
            AutomationProperties.SetAutomationId(control, "ModSetting_" + field.Key);
            if (field.Type != "group") inputs[field.Key] = (control, group, label);
            parent.Children.Add(control);
        }
        foreach (var field in menu.Fields) AddField(field, panel);
        LauncherCornerStyle.Sweep(panel, _rounded);
        var warning = LauncherDialog.Text("", theme);
        warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(warning, "ModMenuWarning");
        var scroll = LauncherDialog.Scroll(panel, 380);
        scroll.Padding = new Thickness(0, 0, 12, 0);
        var body = new StackPanel { Spacing = 8, Children = { scroll, warning } };
        var dialog = LauncherDialog.Create(root, theme, title, body,
            primaryButtonText: T("modsMenuSave", "保存"), secondaryButtonText: T("modsMenuDefaults", "恢复默认"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModSettingsDialog");
        ApplyMenuPalette(dialog.Resources);
        dialog.Closing += (_, e) =>
        {
            if (_menuPickingPath) e.Cancel = true;
            else if (e.Result == ContentDialogResult.None && _cancelMenuRecording is { } cancel)
            {
                e.Cancel = true;
                cancel();
            }
        };
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            if (_menuPickingPath) return;
            warning.Visibility = Visibility.Collapsed;
            foreach (var reset in resets) reset();
        };
        dialog.PrimaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            if (_menuPickingPath) return;
            _cancelMenuRecording?.Invoke();
            var edited = new Dictionary<string, JsonElement>();
            foreach (var field in menu.Inputs)
            {
                var value = readers[field.Key]();
                if (!field.Accepts(value))
                {
                    var input = inputs[field.Key];
                    if (input.Group is not null) input.Group.IsExpanded = true;
                    warning.Text = string.Format(T("modsMenuInvalid", "请检查「{0}」的值。"), input.Label);
                    if (field.Type == "number")
                        warning.Text += " " + string.Format(T("modsMenuNumberRange", "请输入 {0} 至 {1} 之间的数字。"),
                            field.Min, field.Max);
                    warning.Visibility = Visibility.Visible;
                    input.Control.Focus(FocusState.Programmatic);
                    input.Control.StartBringIntoView();
                    return;
                }
                edited.Add(field.Key, value);
            }
            try
            {
                menu.Save(edited);
                e.Cancel = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                warning.Text = T("modsMenuWriteFailed", "无法保存设置，请检查数据目录和文件权限。");
                warning.Visibility = Visibility.Visible;
            }
        };
        if (await LauncherDialog.ShowSerializedAsync(dialog, "mods") == ContentDialogResult.Primary)
            StatusText.Text = T("modsMenuSaved", "已保存此 Mod 的共享设置。");
    }
}
