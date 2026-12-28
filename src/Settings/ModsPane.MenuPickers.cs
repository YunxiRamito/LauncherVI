using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace LauncherVI;

public sealed partial class ModsPane
{
    // The enclosing settings dialog guards its own save, reset and dismissal while a
    // native picker owns the window. At most one focused button can be recording.
    private bool _menuPickingPath;
    private Action? _cancelMenuRecording;

    private Control CreateMenuPicker(ModMenu.Field field, string label, string current,
        out Func<string> read, out Action<string> write)
    {
        bool animate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        string id = "ModSetting_" + field.Key;
        string caption = field.Type switch
        {
            "color" => T("modsMenuPickColor", "选择颜色"),
            "hotkey" => T("modsMenuRecordKey", "绑定按键"),
            "file" => T("modsMenuChooseFile", "选择文件"),
            "folder" => T("modsMenuChooseFolder", "选择文件夹"),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        Button MakeButton(string title, string suffix)
        {
            var button = new Button
            {
                Style = Resources["ModsSecondaryButtonStyle"] as Style,
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            };
            AutomationProperties.SetName(button, $"{label} · {title}");
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
            AutomationProperties.SetAutomationId(button, id + suffix);
            // Use the row's transitions. Implicit hide animations can retain a button
            // while ContentDialog moves its content into the popup visual tree.
            return button;
        }

        var pick = MakeButton(caption, "_Pick");
        var clear = MakeButton(T("modsMenuClearValue", "清空"), "_Clear");
        bool binding = field.Type == "hotkey";
        string initial = field.Default.GetString() ?? "";
        Button? restore = null;
        var actions = new Grid { ColumnSpacing = 6 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.Children.Add(pick);
        if (field.Type != "color")
        {
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(clear, 1);
            actions.Children.Add(clear);
        }

        var valueText = new TextBlock { Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(valueText, id + "_Value");
        AutomationProperties.SetAutomationId(detail, id + "_Notice");
        AutomationProperties.SetLiveSetting(valueText, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        // Build the final parent once. AddDeleteThemeTransition retains a removed child
        // until the exit animation completes, so reparenting a live value label fails.
        var body = new StackPanel { Spacing = 5 };
        if (!binding)
        {
            body.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Foreground = _textBrush });
            if (field.Type != "color") body.Children.Add(valueText);
        }
        if (animate)
            body.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 5 },
                new RepositionThemeTransition(), new AddDeleteThemeTransition(),
            };
        var host = new ContentControl
        {
            Content = body, IsTabStop = false, MinWidth = 0,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        long revision = 0;
        string value = current;
        bool recording = false;
        SolidColorBrush? swatch = null;
        void UpdateBinding()
        {
            if (!binding) return;
            bool modified = value != initial;
            valueText.Text = recording ? T("keybindsCaptureWaiting", "请按键…") :
                value.Length == 0 ? T("keybindsUnbound", "未绑定") : value;
            valueText.Foreground = recording || modified ? _onAccentSoftBrush : value.Length == 0 ? _mutedBrush : _textBrush;
            pick.Background = recording || modified ? _accentSoftBrush : (Brush)Resources["ModsCommandBrush"];
            pick.BorderBrush = recording || modified ? _accentBrush : (Brush)Resources["ModsCommandStrokeBrush"];
            clear.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (restore != null) restore.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(pick, $"{label} · {caption} · {valueText.Text}");
        }
        void Hint(string text = "")
        {
            detail.Text = text;
            detail.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        void StopRecording()
        {
            if (!recording) return;
            recording = false;
            _cancelMenuRecording = null;
            UpdateBinding();
            Hint();
        }
        void SetValue(string next)
        {
            ++revision;
            StopRecording();
            Hint();
            value = next;
            valueText.Text = value.Length == 0 ? T("modsMenuUnset", "未设置") : value;
            AutomationProperties.SetName(pick, $"{label} · {caption} · {valueText.Text}");
            clear.IsEnabled = value.Length != 0;
            UpdateBinding();
            if (swatch is not null) swatch.Color = MenuColor(value);
        }
        read = () => value;
        write = SetValue;
        host.Unloaded += (_, _) => { ++revision; StopRecording(); };
        clear.Click += (_, _) =>
        {
            SetValue("");
            SoundRequested?.Invoke(this, "selected");
        };

        if (field.Type == "color")
        {
            swatch = new SolidColorBrush();
            var sample = new Border
            {
                Width = 24, Height = 18, Background = swatch, BorderBrush = _lineBrush,
                BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            };
            var colorRow = new Grid { ColumnSpacing = 8 };
            LauncherCornerStyle.Apply(sample, Border.CornerRadiusProperty, new CornerRadius(4), _rounded);
            colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            colorRow.Children.Add(sample);
            Grid.SetColumn(valueText, 1);
            colorRow.Children.Add(valueText);
            body.Children.Add(colorRow);

            // Defer the spectrum until opened. The parent can contain many color fields.
            var flyout = new Flyout();
            pick.Flyout = flyout;
            flyout.Opening += (_, _) =>
            {
                var size = host.XamlRoot.Size;
                var picker = new ColorPicker
                {
                    RequestedTheme = pick.ActualTheme,
                    MinWidth = 0, Width = Math.Clamp(size.Width - 64, 180, 280),
                    IsAlphaEnabled = true, IsHexInputVisible = true,
                    Color = MenuColor(value),
                };
                AutomationProperties.SetName(picker, label);
                AutomationProperties.SetAutomationId(picker, id + "_Color");
                bool keepAlpha = value.Length == 9;
                picker.ColorChanged += (_, e) =>
                {
                    var c = e.NewColor;
                    string rgb = $"{c.R:X2}{c.G:X2}{c.B:X2}";
                    SetValue(keepAlpha || c.A != 255 ? $"#{c.A:X2}{rgb}" : "#" + rgb);
                };
                var palette = CreateMenuPalette(field, label, hex =>
                {
                    picker.Color = MenuColor(hex);
                    SetValue(hex);
                });
                var content = new StackPanel { Spacing = 10, Width = picker.Width, Children = { palette, picker } };
                flyout.Content = LauncherDialog.Scroll(content, Math.Clamp(size.Height - 90, 110, 490));
                LauncherDialog.ApplyFlyoutPalette(flyout, DialogTheme);
            };
            flyout.Closed += (_, _) => flyout.Content = null;
        }
        else if (field.Type == "hotkey")
        {
            // Follow LaunchParamsPane's action row: text on the left, then the bound
            // key itself, clear if bound, and reset only for a modified binding.
            var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = label, Foreground = _textBrush, FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            string fallback = string.Format(T("modsKeyDefault", "默认按键 {0}"),
                initial.Length == 0 ? T("keybindsUnbound", "未绑定") : initial);
            labels.Children.Add(new TextBlock { Foreground = _mutedBrush, FontSize = 11.5,
                Text = field.Description is { } description
                    ? WorkshopItem.PickLocalized(description, _language, fallback) : fallback,
                TextWrapping = TextWrapping.Wrap });
            valueText.FontFamily = new FontFamily("Consolas");
            valueText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            valueText.TextAlignment = TextAlignment.Center;
            pick.Content = valueText;
            pick.MinHeight = 30;
            pick.MinWidth = 68;
            LauncherFocusFrost.SetContentPadding(pick, new Thickness(10, 4, 10, 4));
            ToolTipService.SetToolTip(pick, caption);
            restore = MakeButton(T("modsMenuResetOne", "恢复此项默认值"), "_Reset");
            AutomationProperties.SetAutomationId(restore, "ModReset_" + field.Key);
            restore.Click += (_, _) => { SetValue(initial); SoundRequested?.Invoke(this, "selected"); };
            foreach (var small in new[] { clear, restore })
            {
                small.Height = small.MinHeight = 28;
                LauncherFocusFrost.SetContentPadding(small, new Thickness(6, 2, 6, 2));
                small.Style = (Style)Resources["ModsIconButtonStyle"];
                small.Content = new FontIcon { Glyph = small == clear ? "\uE711" : "\uE7A7", FontSize = 11 };
                ToolTipService.SetToolTip(small, AutomationProperties.GetName(small));
                LauncherCornerStyle.Apply(small, Control.CornerRadiusProperty, new CornerRadius(5), _rounded);
            }
            actions.ColumnSpacing = 5;
            actions.ColumnDefinitions[0].Width = GridLength.Auto;
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(restore, 2);
            actions.Children.Add(restore);
            actions.VerticalAlignment = VerticalAlignment.Center;
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            var row = new Grid { ColumnSpacing = 8, RowSpacing = 4, Children = { labels, actions } };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            void Arrange(double width)
            {
                bool slim = width < 290;
                Grid.SetColumnSpan(labels, slim ? 2 : 1);
                Grid.SetRow(actions, slim ? 1 : 0);
                Grid.SetColumn(actions, slim ? 0 : 1);
                Grid.SetColumnSpan(actions, slim ? 2 : 1);
                pick.MaxWidth = Math.Clamp(slim ? width - 72 : width * .48, 68, 194);
            }
            Arrange(320);
            row.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
            body.Children.Add(row);
            pick.Click += (_, _) =>
            {
                if (recording) { StopRecording(); return; }
                _cancelMenuRecording?.Invoke();
                if (!pick.Focus(FocusState.Programmatic)) return;
                recording = true;
                UpdateBinding();
                _cancelMenuRecording = StopRecording;
                Hint(T("modsMenuPressKey", "按下单键或组合键。Esc 取消，退格键清空。"));
                SoundRequested?.Invoke(this, "selected");
            };
            pick.LostFocus += (_, _) => StopRecording();
            pick.PreviewKeyDown += (_, e) =>
            {
                if (!recording) return;
                // Tab remains available to keyboard users even while capturing arrows.
                if (e.Key == VirtualKey.Tab) { StopRecording(); return; }
                e.Handled = true;
                if (e.KeyStatus.WasKeyDown) return;
                if (e.Key == VirtualKey.Escape) { StopRecording(); return; }
                if (e.Key == VirtualKey.Back) { SetValue(""); return; }
                if (e.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
                    or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
                    or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift) return;
                var shortcut = MenuShortcut(e.Key, e.KeyStatus.IsExtendedKey);
                if (shortcut is null || !field.Accepts(JsonSerializer.SerializeToElement(shortcut)))
                {
                    Hint(T("modsMenuInvalidKey", "不支持此按键。请换一个键，或按 Esc 取消。"));
                    return;
                }
                SetValue(shortcut);
                SoundRequested?.Invoke(this, "selected");
            };
        }
        else
        {
            pick.Click += async (_, _) =>
            {
                if (_menuPickingPath) return;
                _menuPickingPath = true;
                long ticket = ++revision;
                bool Current() => ticket == revision && host.IsLoaded;
                try
                {
                    pick.IsEnabled = clear.IsEnabled = false;
                    Hint();
                    string? path = await PickModMenuPathAsync(field.Type == "folder");
                    if (!Current() || path is null) return;
                    if (path.Length == 0 || !field.Accepts(JsonSerializer.SerializeToElement(path)))
                    {
                        Hint(T("modsMenuInvalidPath", "请选择本机磁盘上的有效路径。"));
                        return;
                    }
                    SetValue(path);
                    SoundRequested?.Invoke(this, "selected");
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    if (Current()) Hint(T("modsMenuPickerFailed", "无法打开选择器，请重试。"));
                }
                finally
                {
                    _menuPickingPath = false;
                    if (host.IsLoaded)
                    {
                        pick.IsEnabled = true;
                        clear.IsEnabled = value.Length != 0;
                    }
                }
            };
        }
        if (!binding) body.Children.Add(actions);
        body.Children.Add(detail);
        SetValue(current);
        return host;
    }

    private static Color MenuColor(string value)
    {
        uint argb = uint.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Color.FromArgb(value.Length == 7 ? (byte)255 : (byte)(argb >> 24),
            (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    private static string? MenuShortcut(VirtualKey key, bool extended)
    {
        static bool Down(VirtualKey k) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return null;
        string? main = key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z or >= VirtualKey.Number0 and <= VirtualKey.Number9 =>
                ((char)key).ToString(),
            >= VirtualKey.F1 and <= VirtualKey.F12 => key.ToString(),
            VirtualKey.Enter => extended ? "NumPadEnter" : "Enter",
            VirtualKey.Space or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
                or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown
                or VirtualKey.Insert or VirtualKey.Delete => key.ToString(),
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 =>
                "NumPad" + ((int)key - (int)VirtualKey.NumberPad0).ToString(CultureInfo.InvariantCulture),
            VirtualKey.Add or VirtualKey.Subtract or VirtualKey.Multiply or VirtualKey.Divide or VirtualKey.Decimal =>
                "NumPad" + key,
            _ => null,
        };
        if (main is null) return null;
        return (Down(VirtualKey.Control) ? "Ctrl+" : "") + (Down(VirtualKey.Menu) ? "Alt+" : "") +
            (Down(VirtualKey.Shift) ? "Shift+" : "") + main;
    }

    private static async Task<string?> PickModMenuPathAsync(bool folder)
    {
        nint handle = App.MainWindowHandle();
        if (handle == 0) throw new InvalidOperationException();
        if (folder)
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            return (await picker.PickSingleFolderAsync())?.Path;
        }
        else
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            return (await picker.PickSingleFileAsync())?.Path;
        }
    }
}
