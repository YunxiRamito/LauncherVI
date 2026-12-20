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

    private static Grid MenuGrid(ModMenu.Field[] fields, bool animate, Func<ModMenu.Field, FrameworkElement> build)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        for (int i = 0; i < 2; ++i)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (animate)
            grid.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 6 }, new RepositionThemeTransition(),
            };

        // Keep controls attached when resizing. Only the cell assignments change.
        bool? wide = null;
        void Arrange(double width)
        {
            bool next = width >= 416;
            if (wide == next) return;
            wide = next;
            int row = -1, previous = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                var layout = fields[i].Layout;
                if (!next || layout.Row != previous) row++;
                previous = layout.Row;
                var child = (FrameworkElement)grid.Children[i];
                Grid.SetRow(child, row);
                Grid.SetColumn(child, next ? layout.Column - 1 : 0);
                Grid.SetColumnSpan(child, next ? layout.Span : 2);
            }
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            while (grid.RowDefinitions.Count > row + 1)
                grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        }
        // Margins collapse with hidden cells. RowSpacing would leave empty gaps.
        foreach (var field in fields)
        {
            var cell = build(field);
            cell.Margin = new Thickness(0, 0, 0, 12);
            grid.Children.Add(cell);
        }
        Arrange(0);
        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return grid;
    }

    private Button MenuNavigationButton(string label, bool back)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = back ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = back ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var icon = new FontIcon { Glyph = back ? "\uE72B" : "\uE72A", FontSize = 14 };
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(icon, back ? 0 : 1);
        Grid.SetColumn(text, back ? 1 : 0);
        row.Children.Add(icon);
        row.Children.Add(text);
        var button = new Button
        {
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        AutomationProperties.SetName(button, label);
        return button;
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
        var pages = new Grid();
        var panel = Section();
        pages.Children.Add(panel);
        var activePage = panel;
        // Animate the page opacity explicitly. An implicit hide animation would also
        // hold the dialog's visual tree alive while WinUI detaches the popup.
        void SetPageVisible(StackPanel page, bool show)
        {
            page.IsHitTestVisible = show;
            if (!animate)
            {
                page.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            page.Visibility = Visibility.Visible;
            var fade = new DoubleAnimation
            {
                From = show ? 0 : 1, To = show ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(show ? 175 : 110),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            Storyboard.SetTarget(fade, page);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var transition = new Storyboard { Children = { fade } };
            if (!show) transition.Completed += (_, _) =>
            {
                if (page != activePage) page.Visibility = Visibility.Collapsed;
            };
            transition.Begin();
        }
        var warning = LauncherDialog.Text("", theme);
        warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(warning, "ModMenuWarning");
        void Navigate(StackPanel destination, Control? focus = null)
        {
            if (_menuPickingPath || destination == activePage) return;
            _cancelMenuRecording?.Invoke();
            warning.Visibility = Visibility.Collapsed;
            var previous = activePage;
            activePage = destination;
            SetPageVisible(previous, false);
            SetPageVisible(destination, true);
            if (focus != null)
            {
                SoundRequested?.Invoke(this, "selected");
                focus.Focus(FocusState.Programmatic);
                focus.StartBringIntoView();
            }
        }
        panel.Children.Add(LauncherDialog.Text(T("modsMenuShared", "此 Mod 的所有仓库和版本共用以下设置。"), theme));
        var readers = new Dictionary<string, Func<JsonElement>>();
        var inputs = new Dictionary<string, (Control Control, StackPanel Page, Expander? Group, string Label)>();
        var resets = new Dictionary<string, Action>();
        var cells = new Dictionary<string, FrameworkElement>();
        var submenus = new Dictionary<string, StackPanel>();
        var hidden = new HashSet<string>();
        bool ready = false;
        void RefreshConditions()
        {
            if (!ready) return;
            warning.Visibility = Visibility.Collapsed;
            hidden.Clear();
            void Apply(ModMenu.Field field, bool parentVisible)
            {
                bool visible = parentVisible;
                if (visible && field.VisibleWhen is { } condition)
                {
                    var actual = readers[condition.Key]();
                    var expected = condition.EqualsValue;
                    visible = actual.ValueKind == expected.ValueKind &&
                        (actual.ValueKind != JsonValueKind.String || actual.GetString() == expected.GetString());
                }
                if (!visible)
                {
                    hidden.Add(field.Key);
                    if (submenus.TryGetValue(field.Key, out var subpage) && activePage == subpage) Navigate(panel);
                }
                cells[field.Key].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (field.Fields is { } children)
                    foreach (var child in children) Apply(child, visible);
            }
            foreach (var field in menu.Fields) Apply(field, true);
        }
        Grid BuildFields(ModMenu.Field[] fields, StackPanel page, Expander? group = null) =>
            MenuGrid(fields, animate, field => cells[field.Key] = BuildControl(field, page, group));
        FrameworkElement BuildControl(ModMenu.Field field, StackPanel page, Expander? group)
        {
            string label = WorkshopItem.PickLocalized(field.Label, _language, field.Key);
            var current = values.TryGetValue(field.Key, out var value) && field.Accepts(value) ? value : field.Default;
            TextBlock Header(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
            Control control;
            switch (field.Type)
            {
                case "submenu":
                    var childPage = Section();
                    submenus.Add(field.Key, childPage);
                    childPage.Visibility = Visibility.Collapsed;
                    var enter = MenuNavigationButton(label, false);
                    var back = MenuNavigationButton($"{T("back", "返回")} · {label}", true);
                    AutomationProperties.SetAutomationId(back, "ModMenuBack_" + field.Key);
                    enter.Click += (_, _) => Navigate(childPage, back);
                    back.Click += (_, _) => Navigate(panel, enter);
                    childPage.Children.Add(back);
                    childPage.Children.Add(BuildFields(field.Fields!, childPage));
                    pages.Children.Add(childPage);
                    control = enter;
                    break;
                case "group":
                    var expander = new Expander
                    {
                        Header = Header(label), IsExpanded = field.Expanded,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    expander.Content = BuildFields(field.Fields!, page, expander);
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
                    resets[field.Key] = () =>
                    {
                        number.Value = field.Default.GetDouble();
                        number.Text = format.FormatDouble(number.Value);
                    };
                    control = number;
                    break;
                case "text":
                    var text = new TextBox
                    {
                        Header = Header(label), MaxLength = field.MaxLength, Text = current.GetString()!,
                        AcceptsReturn = false, IsSpellCheckEnabled = false,
                    };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(text.Text);
                    resets[field.Key] = () => text.Text = field.Default.GetString()!;
                    control = text;
                    break;
                case "font":
                    control = CreateMenuFont(field, label, current.GetString()!, out var font, out var resetFont);
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(font());
                    resets[field.Key] = resetFont;
                    break;
                case "color":
                case "hotkey":
                case "file":
                case "folder":
                    control = CreateMenuPicker(field, label, current.GetString()!, out var read, out var reset);
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(read());
                    resets[field.Key] = reset;
                    break;
                case "toggle":
                    var toggle = new ToggleSwitch { Header = Header(label), IsOn = current.GetBoolean() };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(toggle.IsOn);
                    resets[field.Key] = () => toggle.IsOn = field.Default.GetBoolean();
                    toggle.Toggled += (_, _) => RefreshConditions();
                    control = toggle;
                    break;
                case "slider":
                    var caption = Header($"{label} · {current.GetInt32()}");
                    var slider = new Slider { Minimum = field.Min, Maximum = field.Max, StepFrequency = 1,
                        Value = current.GetInt32(), Header = caption };
                    slider.ValueChanged += (_, e) => caption.Text = $"{label} · {e.NewValue:0}";
                    readers[field.Key] = () => JsonSerializer.SerializeToElement((int)Math.Round(slider.Value));
                    resets[field.Key] = () => slider.Value = field.Default.GetInt32();
                    control = slider;
                    break;
                case "choice":
                    var combo = new ComboBox { Header = Header(label), ItemsSource = field.Choices,
                        SelectedItem = current.GetString(), HorizontalAlignment = HorizontalAlignment.Stretch };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(combo.SelectedItem as string);
                    resets[field.Key] = () => combo.SelectedItem = field.Default.GetString();
                    combo.SelectionChanged += (_, _) => RefreshConditions();
                    control = combo;
                    break;
                default: throw new InvalidDataException();
            }
            AutomationProperties.SetName(control, label);
            AutomationProperties.SetAutomationId(control, "ModSetting_" + field.Key);
            if (field.Layout.MinHeight > 0) control.MinHeight = Math.Max(control.MinHeight, field.Layout.MinHeight);
            if (field.Fields is not null) return control;
            inputs[field.Key] = (control, page, group, label);
            var restore = new Button
            {
                Style = Resources["ModsSecondaryButtonStyle"] as Style,
                Width = 30, Height = 30, MinHeight = 0, Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = new FontIcon { Glyph = "\uE777", FontSize = 14 },
            };
            var hint = $"{T("modsMenuResetOne", "恢复此项默认值")} · {label}";
            AutomationProperties.SetName(restore, hint);
            AutomationProperties.SetAutomationId(restore, "ModReset_" + field.Key);
            ToolTipService.SetToolTip(restore, hint);
            LauncherCornerStyle.Apply(restore, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
            restore.Click += (_, _) =>
            {
                if (_menuPickingPath) return;
                _cancelMenuRecording?.Invoke();
                resets[field.Key]();
                warning.Visibility = Visibility.Collapsed;
                SoundRequested?.Invoke(this, "selected");
            };
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(restore, 1);
            row.Children.Add(control);
            row.Children.Add(restore);
            return row;
        }
        panel.Children.Add(BuildFields(menu.Fields, panel));
        ready = true;
        RefreshConditions();
        LauncherCornerStyle.Sweep(pages, _rounded);
        var scroll = LauncherDialog.Scroll(pages, 380);
        scroll.Padding = new Thickness(0, 0, 12, 0);
        var body = new StackPanel { Spacing = 8, Children = { scroll, warning } };
        var dialog = LauncherDialog.Create(root, theme, title, body,
            primaryButtonText: T("modsMenuSave", "保存"), secondaryButtonText: T("modsMenuDefaults", "恢复默认"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModSettingsDialog");
        ApplyMenuPalette(dialog.Resources);
        dialog.Resources["ContentDialogMaxWidth"] = 600d;
        // The intrinsic width of a short label can otherwise keep a two-column page
        // below the breakpoint even when the launcher window is maximized.
        void ResizeMenu() => body.Width = Math.Clamp(root.Size.Width - 96, 1, 520);
        ResizeMenu();
        dialog.SizeChanged += (_, _) => ResizeMenu();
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
            foreach (var reset in resets.Values) reset();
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
                // A half-typed hidden number must never block saving or erase the previous value.
                if (hidden.Contains(field.Key) && !field.Accepts(value))
                    value = values.TryGetValue(field.Key, out var saved) && field.Accepts(saved) ? saved : field.Default;
                if (!field.Accepts(value))
                {
                    var input = inputs[field.Key];
                    Navigate(input.Page);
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
