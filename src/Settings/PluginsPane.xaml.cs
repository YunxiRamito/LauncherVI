using System.Globalization;
using System.IO;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// The 插件 settings page: list what is installed, switch it on or off, install a folder
/// and remove it again.
///
/// Kept as its own <see cref="UserControl"/> — the same shape as ConnectionPane and
/// GameDirectoryPane — so the settings shell only needs a one-line reference and this
/// feature stays self-contained.
/// </summary>
public sealed partial class PluginsPane : UserControl
{
    internal Button InstallButtonControl => InstallButton;
    internal Button OpenFolderButtonControl => OpenFolderButton;
    /// <summary>Raised when a plugin was enabled, disabled, installed or removed.</summary>
    internal event EventHandler? PluginsChanged;

    /// <summary>面板不自己播音效，只发事件，由主窗口统一播（见 agent.md 第 4 节）。</summary>
    internal event EventHandler<string>? SoundRequested;

    /// <summary>通知设置外壳把动态创建的可聚焦控件接入焦点霜化。</summary>
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    private Func<string, string> _text = static key => key;
    private LauncherText? _textSource;
    private LauncherPluginHost? _host;
    private bool _busy;
    private readonly List<Control> _focusStops = new();
    private bool _syncingPermissions;

    private Brush _cardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _lineBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _textBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _accentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _softBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public PluginsPane()
    {
        InitializeComponent();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _textSource = text;
        _text = text.Get;
        HeadingText.Text = _text("pluginsHeading");
        HintText.Text = _text("pluginsHint");
        InstallButton.Content = _text("pluginsInstall");
        OpenFolderButton.Content = _text("pluginsOpenFolder");
        EmptyText.Text = _text("pluginsEmpty");
        PermissionsHeading.Text = _text("pluginsPermissionsHeading");
        PermissionsHint.Text = _text("pluginsPermissionsHint");
        NonSandboxTitle.Text = _text("pluginsNotSandboxTitle");
        NonSandboxBody.Text = _text("pluginsNotSandboxBody");
        AllowModsToggle.Header = _text("pluginsAllowMods");
        AllowThemeToggle.Header = _text("pluginsAllowTheme");
        AllowStorageToggle.Header = _text("pluginsAllowStorage");
        Refresh();
    }

    /// <summary>Real brushes from the settings shell; the XAML starts transparent.</summary>
    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush soft)
    {
        // 颜色没变就不重建列表：ApplyPalette 会随每次外壳重绘被调用（主题包、DPI、
        // 插件改画刷……），每次 Children.Clear() 重建会把正在输入的表单值、焦点和滚动位置一起丢掉。
        bool changed = SetPaletteColor("PluginCardBrush", card)
                       | SetPaletteColor("PluginLineBrush", line)
                       | SetPaletteColor("PluginTextBrush", text)
                       | SetPaletteColor("PluginMutedBrush", muted)
                       | SetPaletteColor("PluginAccentBrush", accent)
                       | SetPaletteColor("PluginAccentSoftBrush", soft);

        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _softBrush = soft;

        if (changed)
            Refresh();
    }

    /// <summary>Updates one resource brush colour; returns true when it actually changed.</summary>
    private bool SetPaletteColor(string key, Brush brush)
    {
        if (brush is not SolidColorBrush source || Resources[key] is not SolidColorBrush target)
            return false;
        if (target.Color == source.Color)
            return false;
        target.Color = source.Color;
        return true;
    }

    /// <summary>Set by the main window once the plugin host exists.</summary>
    internal void AttachHost(LauncherPluginHost host)
    {
        _host = host;
        Refresh();
    }

    /// <summary>Rebuild the list from the host's current state.</summary>
    internal void Refresh()
    {
        if (PluginList is null)
            return;

        foreach (var button in _focusStops.OfType<Button>())
            FocusButtonRemoved?.Invoke(button);
        PluginList.Children.Clear();
        _focusStops.Clear();

        var plugins = _host?.Plugins.Where(plugin => !plugin.IsDanmakuWidget).ToList() ?? [];
        EmptyText.Visibility = plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncPermissions();
        UpdatePolicyBanner(plugins);

        _syncingPermissions = true;
        try
        {
            foreach (var plugin in plugins)
                PluginList.Children.Add(BuildRow(plugin));
        }
        finally
        {
            _syncingPermissions = false;
        }
        LauncherCornerStyle.Sweep(PermissionsCard);
    }

    internal Control[] FocusStops()
    {
        var controls = new List<Control> { InstallButton, OpenFolderButton, AllowModsToggle, AllowThemeToggle, AllowStorageToggle };
        controls.AddRange(_focusStops);
        return controls.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled)
            .Distinct()
            .ToArray();
    }

    private T RegisterFocusStop<T>(T control) where T : Control
    {
        _focusStops.Add(control);
        if (control is Button button)
            FocusButtonCreated?.Invoke(button);
        return control;
    }

    /// <summary>
    /// Mirrors the host's switches without letting the assignment itself count as a user
    /// action — <see cref="ToggleSwitch.Toggled"/> fires for programmatic changes too.
    /// </summary>
    private void SyncPermissions()
    {
        if (_host is null)
            return;
        _syncingPermissions = true;
        try
        {
            AllowModsToggle.IsOn = _host.AllowMods;
            AllowThemeToggle.IsOn = _host.AllowThemeOverrides;
            AllowStorageToggle.IsOn = _host.AllowStorage;
        }
        finally
        {
            _syncingPermissions = false;
        }
    }

    private void AllowModsToggle_Toggled(object sender, RoutedEventArgs args) =>
        ApplyPermission(AllowModsToggle.IsOn, "pluginsModsPermissionChanged",
            value => _host!.SetAllowMods(value));

    private void AllowThemeToggle_Toggled(object sender, RoutedEventArgs args) =>
        ApplyPermission(AllowThemeToggle.IsOn, "pluginsThemePermissionChanged",
            value => _host!.SetAllowThemeOverrides(value));

    private void AllowStorageToggle_Toggled(object sender, RoutedEventArgs args) =>
        ApplyPermission(AllowStorageToggle.IsOn, "pluginsStoragePermissionChanged",
            value => _host!.SetAllowStorage(value));

    private void ApplyPermission(bool value, string statusKey, Action<bool> apply)
    {
        if (_syncingPermissions || _host is null)
            return;
        SoundRequested?.Invoke(this, "toggle");
        apply(value);
        StatusText.Text = _text(statusKey);
        Refresh();
        // A capability switch can change what a running plugin is allowed to do, so the
        // shell re-mounts surfaces on the same path as enabling or disabling one.
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private FrameworkElement BuildRow(LoadedPlugin plugin)
    {
        var manifest = plugin.Manifest;
        string displayName = manifest.Name.Length > 0 ? manifest.Name : manifest.Id;

        var card = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _lineBrush,
            Background = _cardBrush,
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 3 };
        info.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        string meta = string.Format(CultureInfo.CurrentCulture, "{0} · v{1}", manifest.Id,
            manifest.Version.Length > 0 ? manifest.Version : "1.0.0");
        if (manifest.Author.Length > 0)
            meta += $" · {manifest.Author}";
        if (plugin.IsBuiltIn)
            meta += $" · {_text("pluginsBuiltInBadge")}";
        info.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        if (manifest.Mods.Count > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, _text("pluginsModCountFormat"), manifest.Mods.Count),
                FontSize = 11,
                Foreground = _accentBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            });
        }

        if (manifest.Description.Length > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = manifest.Description,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        info.Children.Add(new TextBlock
        {
            Text = DescribeState(plugin),
            FontSize = 11,
            Foreground = plugin.Enabled ? _accentBrush : _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        grid.Children.Add(info);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var toggle = RegisterFocusStop(new ToggleSwitch
        {
            IsOn = plugin.Enabled,
            MinWidth = 0,
            OnContent = string.Empty,
            OffContent = string.Empty,
            IsEnabled = !_busy,
        });
        AutomationProperties.SetAutomationId(toggle, $"PluginToggle_{manifest.Id}");
        AutomationProperties.SetName(toggle,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsToggle"), displayName));
        string pluginId = manifest.Id;
        toggle.Toggled += (_, _) =>
        {
            if (_busy || _host is null)
                return;
            SoundRequested?.Invoke(this, "toggle");
            _busy = true;
            try
            {
                bool ok = _host.SetEnabled(pluginId, toggle.IsOn);
                StatusText.Text = ok
                    ? (toggle.IsOn ? _text("pluginsEnabled") : _text("pluginsDisabled"))
                    : _text("pluginsToggleFailed");
            }
            finally
            {
                _busy = false;
            }
            Refresh();
            PluginsChanged?.Invoke(this, EventArgs.Empty);
        };
        actions.Children.Add(RegisterFocusStop(BuildMoreButton(plugin, displayName)));
        actions.Children.Add(toggle);

        var remove = RegisterFocusStop(new Button
        {
            Content = _text("pluginsRemove"),
            MinHeight = 30,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 11,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = _softBrush,
            Foreground = _accentBrush,
            IsEnabled = !_busy,
            Visibility = plugin.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible,
        });
        AutomationProperties.SetAutomationId(remove, $"PluginRemove_{manifest.Id}");
        AutomationProperties.SetName(remove,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsRemove"), displayName));
        remove.Click += async (_, _) =>
        {
            // async void: anything that escapes here terminates the process, so the whole
            // body is guarded.
            SoundRequested?.Invoke(this, "selected");
            try
            {
                if (_host is null || !await ConfirmRemoveAsync(_host, displayName))
                    return;
                var (_, message) = _host.Remove(pluginId);
                StatusText.Text = message;
                Refresh();
                PluginsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                StatusText.Text = error.Message;
            }
        };
        actions.Children.Add(remove);

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(grid);
        if (BuildCapabilitiesSection(plugin, displayName) is { } capabilitySection)
            body.Children.Add(capabilitySection);

        card.Child = body;
        LauncherCornerStyle.Sweep(card);
        return card;
    }

    /// <summary>当前界面语言，用于选插件清单里的本地化标签。</summary>
    private string UiLanguage => _textSource?.Language ?? "zh-CN";

    /// <summary>
    /// 插件行右侧的「⋯」。菜单内容全部由清单决定：
    /// <list type="bullet">
    /// <item>清单声明了 <c>settings</c> → 插件自己的表单；</item>
    /// <item>没有声明 → 只有通用项（打开目录 / 启停 / 重新加载），不显示空表单。</item>
    /// </list>
    /// 停用的插件也会实例化不出对象，所以表单只读清单、不碰插件代码。
    /// </summary>
    private Button BuildMoreButton(LoadedPlugin plugin, string displayName)
    {
        var button = new Button
        {
            Content = new FontIcon
            {
                Glyph = "\uE712",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
            },
            Width = 34,
            Height = 30,
            MinWidth = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = _softBrush,
            Foreground = _accentBrush,
            IsEnabled = !_busy,
        };
        AutomationProperties.SetAutomationId(button, $"PluginsMore_{plugin.Manifest.Id}");
        AutomationProperties.SetName(button,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsMore"), displayName));

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        // 每次打开都重建：设置值可能被手改过 settings.json，缓存表单会显示旧值。
        flyout.Opening += (_, _) => flyout.Content = BuildMoreMenu(plugin, displayName);
        // 弹出层不在主可视树上，打开后补一次圆角扫描（agent.md 第 2 节）。
        flyout.Opened += (_, _) => LauncherCornerStyle.Sweep(flyout.Content as DependencyObject);
        button.Flyout = flyout;
        button.Click += (_, _) => SoundRequested?.Invoke(this, "selected");
        return button;
    }

    private FrameworkElement BuildMoreMenu(LoadedPlugin plugin, string displayName)
    {
        var panel = new StackPanel
        {
            Spacing = 8,
            MinWidth = 264,
            MaxWidth = 340,
        };

        panel.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        var section = plugin.Manifest.Settings;
        var fields = section?.UsableFields() ?? [];
        string heading = section?.TitleFor(UiLanguage) ?? string.Empty;
        panel.Children.Add(new TextBlock
        {
            Text = heading.Length > 0 ? heading : _text("pluginsSettings"),
            FontSize = 11,
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        var saved = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = _accentBrush,
            TextWrapping = TextWrapping.Wrap,
        };

        if (fields.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = _text("pluginsSettingsEmpty"),
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (var field in fields)
                panel.Children.Add(BuildSettingRow(plugin, field, saved));
            panel.Children.Add(saved);
        }

        panel.Children.Add(new Border
        {
            Height = 1,
            Background = _lineBrush,
            Margin = new Thickness(0, 2, 0, 2),
        });

        panel.Children.Add(BuildMenuAction(_text("pluginsOpenFolder"),
            $"PluginMenu_{plugin.Manifest.Id}_openFolder", () => OpenPluginFolder(plugin)));

        bool enabled = plugin.Enabled;
        panel.Children.Add(BuildMenuAction(
            enabled ? _text("pluginsDisableAction") : _text("pluginsEnableAction"),
            $"PluginMenu_{plugin.Manifest.Id}_toggle",
            () => TogglePlugin(plugin, !enabled)));

        // 没有实现 IPluginSettingsObserver 的插件（以及在磁盘上手改过清单的插件）
        // 靠这一项拿到新值，同样不需要重启启动器。
        panel.Children.Add(BuildMenuAction(_text("pluginsReload"),
            $"PluginMenu_{plugin.Manifest.Id}_reload", () => ReloadPlugin(plugin)));

        LauncherCornerStyle.Sweep(panel);
        return panel;
    }

    private Button BuildMenuAction(string label, string automationId, Action action)
    {
        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 30,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Background = _softBrush,
            Foreground = _accentBrush,
        };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "selected");
            try
            {
                action();
            }
            catch (Exception error)
            {
                StatusText.Text = error.Message;
            }
        };
        return button;
    }

    private void OpenPluginFolder(LoadedPlugin plugin)
    {
        string folder = plugin.Folder;
        try
        {
            Directory.CreateDirectory(folder);
            Engine.LauncherPaths.RevealInExplorer(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
        }
    }

    private void TogglePlugin(LoadedPlugin plugin, bool enabled)
    {
        if (_host is null)
            return;
        SoundRequested?.Invoke(this, "toggle");
        StatusText.Text = _host.SetEnabled(plugin.Manifest.Id, enabled)
            ? (enabled ? _text("pluginsEnabled") : _text("pluginsDisabled"))
            : _text("pluginsToggleFailed");
        Refresh();
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReloadPlugin(LoadedPlugin plugin)
    {
        if (_host is null)
            return;
        bool ok = _host.Reload(plugin.Manifest.Id);
        StatusText.Text = ok ? _text("pluginsReloaded") : _text("pluginsToggleFailed");
        Refresh();
        if (ok)
            PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Use the same manifest-backed editor as the plugin flyout, without its
    // management actions, capabilities or entries in the plugin page focus chain.
    internal async Task ShowDanmakuWidgetSettingsAsync(XamlRoot root)
    {
        if (_host?.DanmakuWidget is not { } widget || widget.Manifest.Settings is not { } settings)
            return;
        var body = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 12, 0) };
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        foreach (var field in settings.UsableFields())
            body.Children.Add(BuildSettingRow(widget, field, status, registerFocus: false));
        body.Children.Add(status);
        LauncherCornerStyle.Sweep(body);
        var theme = LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush, _textBrush, _textBrush, _mutedBrush,
            _accentBrush, LauncherDialogTheme.RoundedFromResources());
        var dialog = LauncherDialog.Create(root, theme, settings.TitleFor(UiLanguage),
            LauncherDialog.Scroll(body, Math.Clamp(root.Size.Height - 196, 150, 490)),
            closeButtonText: _text("close"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "WidgetDanmakuSettings");
        await LauncherDialog.ShowSerializedAsync(dialog, "widgets");
    }

    /// <summary>一行：标签 + 控件（+ 提示）。控件直接写 <c>settings.json</c>，没有确认按钮。</summary>
    private FrameworkElement BuildSettingRow(LoadedPlugin plugin, PluginSettingDefinition field, TextBlock status, bool registerFocus = true)
    {
        string language = UiLanguage;
        string current = _host?.SettingsFor(plugin.Manifest.Id).Get(field.Key, field.DefaultText())
                         ?? field.DefaultText();

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = field.LabelFor(language),
            FontSize = 12,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        // 动态控件同样要进焦点链：外框的焦点霜化与方向键顺序只认 RegisterFocusStop 过的控件。
        var control = BuildSettingControl(plugin, field, current, status, language);
        AutomationProperties.SetName(control, field.LabelFor(language));
        if (registerFocus && control is Control focusable)
            RegisterFocusStop(focusable);
        stack.Children.Add(control);

        string hint = field.HintFor(language);
        if (hint.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return stack;
    }

    private FrameworkElement BuildSettingControl(LoadedPlugin plugin, PluginSettingDefinition field,
        string current, TextBlock status, string language)
    {
        string automationId = $"PluginSetting_{plugin.Manifest.Id}_{field.Key}";
        bool usable = !_busy;
        // NumberBox 的 ValueChanged 会为同一个值连发两次（输入一次、提交一次），
        // 不去重的话日志里就是两条一模一样的「已应用新设置」。所有控件统一过这一层。
        var push = Dedup(current, value => WriteSetting(plugin, field, value, status));

        switch (field.NormalizedType)
        {
            case PluginSettingTypes.Bool:
            {
                var toggle = new ToggleSwitch
                {
                    IsOn = string.Equals(current, "true", StringComparison.OrdinalIgnoreCase),
                    OnContent = string.Empty,
                    OffContent = string.Empty,
                    MinWidth = 0,
                    IsEnabled = usable,
                };
                AutomationProperties.SetAutomationId(toggle, automationId);
                toggle.Toggled += (_, _) => push(toggle.IsOn ? "true" : "false");
                return toggle;
            }

            case PluginSettingTypes.Number:
            {
                double value = double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double parsed) ? parsed : 0;
                var box = new NumberBox
                {
                    MinWidth = 150,
                    IsEnabled = usable,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    SmallChange = field.Step is { } step && step > 0 ? step : 1,
                };
                // 清单写反了上下限（min > max）就当没写，免得 NumberBox 抛。
                if (field.Min is { } min && (field.Max is not { } maxEdge || min <= maxEdge))
                    box.Minimum = min;
                if (field.Max is { } max)
                    box.Maximum = max;
                box.Value = Math.Clamp(value, box.Minimum, box.Maximum);
                AutomationProperties.SetAutomationId(box, automationId);
                box.ValueChanged += (_, args) =>
                {
                    if (double.IsNaN(args.NewValue))
                        return;
                    push(args.NewValue.ToString("0.###", CultureInfo.InvariantCulture));
                };
                return box;
            }

            case PluginSettingTypes.Enum:
            {
                var combo = new ComboBox { MinWidth = 170, IsEnabled = usable };
                AutomationProperties.SetAutomationId(combo, automationId);
                int selected = -1;
                int index = 0;
                foreach (var option in field.Options ?? [])
                {
                    if (option is null)
                        continue;
                    combo.Items.Add(new ComboBoxItem { Content = option.LabelFor(language), Tag = option.Value });
                    if (selected < 0 && string.Equals(option.Value, current, StringComparison.Ordinal))
                        selected = index;
                    index++;
                }
                if (selected < 0 && combo.Items.Count > 0)
                {
                    // 存着的值不在清单里（插件升级/手改）：照样显示出来，别悄悄改成第一项。
                    combo.Items.Insert(0, new ComboBoxItem { Content = current, Tag = current });
                    selected = 0;
                }
                combo.SelectedIndex = selected;
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is ComboBoxItem { Tag: string value })
                        push(value);
                };
                return combo;
            }

            default:
            {
                var text = new TextBox
                {
                    Text = current,
                    MinWidth = 190,
                    IsEnabled = usable,
                    TextWrapping = TextWrapping.Wrap,
                };
                AutomationProperties.SetAutomationId(text, automationId);
                text.LostFocus += (_, _) => push(text.Text);
                return text;
            }
        }
    }

    /// <summary>
    /// 同一个值连续写两次不算一次修改：<see cref="NumberBox"/> 的 <c>ValueChanged</c> 会为
    /// 一次输入发两遍，日志里就会重复「已应用新设置」。这里记住上次写出去的值，重复的丢掉。
    /// </summary>
    private static Action<string> Dedup(string initial, Action<string> write)
    {
        string last = initial;
        return value =>
        {
            if (string.Equals(value, last, StringComparison.Ordinal))
                return;
            last = value;
            write(value);
        };
    }

    /// <summary>
    /// 写一个值：存盘 → 通知插件 → 在菜单里回一行「已保存」。
    /// 插件没实现 <c>IPluginSettingsObserver</c> 时，通知是空操作，新值在下次加载时生效。
    /// </summary>
    private void WriteSetting(LoadedPlugin plugin, PluginSettingDefinition field, string value, TextBlock status)
    {
        if (_host is null)
            return;
        try
        {
            var store = _host.SettingsFor(plugin.Manifest.Id);
            store.Set(field.Key, value);
            store.Save();
            _host.NotifySettingsChanged(plugin.Manifest.Id);
            status.Text = _text("pluginsSettingsSaved");
            status.Foreground = _accentBrush;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = error.Message;
            status.Foreground = _mutedBrush;
        }
    }

    private string DescribeState(LoadedPlugin plugin)    {
        // 类型标签独立于启停状态：一个默认关闭的浮层插件，列表里也得看得出它是浮层，
        // 而不是只写一句「已停用」。停用的插件不会被实例化，所以类型只有清单说得出来。
        bool overlay = plugin.OverlayProvider is not null || plugin.Manifest.Overlay;
        string type = overlay ? _text("pluginsStateOverlay")
            : plugin.SurfaceProvider is not null ? _text("pluginsStateSurface")
            : string.Empty;

        string state;
        if (plugin.UserDisabled)
            state = _text("pluginsStateDisabled");
        else if (!plugin.Enabled)
            state = plugin.Error.Length > 0
                ? string.Format(CultureInfo.CurrentCulture, _text("pluginsStateFailed"), plugin.Error)
                : _text("pluginsStateInactive");
        else if (type.Length > 0)
            // An enabled surface / overlay contributes an interface, not widgets — saying
            // "0 widgets" would read like something failed.
            state = type;
        else
            state = string.Format(CultureInfo.CurrentCulture, _text("pluginsStateActive"),
                plugin.CodeWidgets.Count + plugin.DeclarativeWidgets.Count, plugin.Commands.Count);

        return type.Length > 0 && state != type ? $"{state} · {type}" : state;
    }

    /// <summary>
    /// Ask before removing a plugin. The dialog explains that the files may outlive the
    /// session, and can be told to stop asking.
    /// </summary>
    private async Task<bool> ConfirmRemoveAsync(LauncherPluginHost host, string pluginName)
    {
        if (host.GetPreference(LauncherPluginHost.SkipRemoveWarningKey, false))
            return true;
        if (XamlRoot is null)
            return true;

        var checkbox = new CheckBox
        {
            Content = _text("pluginsRemoveDontAsk"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
        };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _text("pluginsRemoveBody"), pluginName),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        });
        body.Children.Add(checkbox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _text("pluginsRemoveTitle"),
            Content = body,
            PrimaryButtonText = _text("pluginsRemove"),
            CloseButtonText = _text("cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "plugins");
        if (shown is not { } result)
            return false;

        if (result != ContentDialogResult.Primary)
        {
            SoundRequested?.Invoke(this, "back");
            return false;
        }

        if (checkbox.IsChecked == true)
            host.SetPreference(LauncherPluginHost.SkipRemoveWarningKey, true);
        return true;
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "selected");
        try
        {
            await InstallAsync();
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
        }
    }

    private async Task InstallAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        picker.FileTypeFilter.Add("*");
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);

        Windows.Storage.StorageFolder? folder;
        try
        {
            folder = await picker.PickSingleFolderAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
            return;
        }
        if (folder is null || _host is null)
            return;

        var (_, message) = _host.Install(folder.Path);
        StatusText.Text = message;
        Refresh();
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "selected");
        try
        {
            string root = LauncherPluginHost.PluginRootForManagement();
            Directory.CreateDirectory(root);
            Engine.LauncherPaths.RevealInExplorer(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
        }
    }
}
