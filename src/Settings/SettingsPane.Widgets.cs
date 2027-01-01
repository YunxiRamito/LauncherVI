using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

/// <summary>
/// 设置 → 小组件（widgets）：锁定排版 / 复位位置、内置小组件开关、显卡型号覆盖，
/// 以及由已启用插件注册的小组件独立开关列表。
/// </summary>
public sealed partial class SettingsPane
{
    private readonly ModuleEvent<EventArgs> _widgetsSettingsChanged = new();
    internal IModuleNotifications<EventArgs> WidgetsSettingsChanged => _widgetsSettingsChanged;
    private readonly ModuleEvent<EventArgs> _widgetsResetRequested = new();
    internal IModuleNotifications<EventArgs> WidgetsResetRequested => _widgetsResetRequested;
    private event EventHandler? DanmakuWidgetChanged;

    private LauncherPluginHost? _pluginHost;
    private bool _widgetsSyncing;
    private string? _widgetsLanguage;
    private readonly List<ToggleSwitch> _pluginWidgetToggles = [];

    private string WidgetText(string key, string fallback)
    {
        string text = _text(key);
        return string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
    }

    internal void ApplyWidgetsLocalization()
    {
        if (WidgetsLockLayoutLabel is null)
            return;

        WidgetsLockLayoutLabel.Text = WidgetText("widgetsLockLayout", "锁定排版");
        WidgetsLockLayoutDescription.Text = WidgetText("widgetsLockLayoutDescription",
            "长按小组件，待它轻微放大后拖动。锁定后仍可点按。");
        string resetLabel = WidgetText("widgetsResetLayout", "复位位置");
        WidgetsResetLayoutButton.Content = resetLabel;

        BuiltInWidgetsHeading.Text = WidgetText("widgetsBuiltInHeading", "内置小组件");
        WidgetDanmakuLabel.Text = WidgetText("pluginsDanmakuName", "原生弹幕");
        WidgetPlayabilityLabel.Text = WidgetText("widgetPlayabilityLabel", "PortWatch 可玩性榜单");
        WidgetPlayabilityDescription.Text = WidgetText("widgetPlayabilityDescription",
            "在主页显示各移植仓库的可玩性评分与最新状态");
        WidgetFpsLabel.Text = WidgetText("widgetFpsLabel", "仓库 FPS 估算");
        WidgetFpsDescription.Text = WidgetText("widgetFpsDescription",
            "根据当前选中的仓库估算本机帧率（仅在有数据时显示）");
        WidgetGpuOverrideLabel.Text = WidgetText("widgetGpuOverrideLabel",
            "手动指定显卡型号（留空自动检测）");
        WidgetGpuOverrideBox.PlaceholderText = WidgetText("widgetGpuOverridePlaceholder",
            "如 RTX 4070 / RX 7800 XT");

        PluginWidgetsHeading.Text = WidgetText("widgetsPluginHeading", "插件小组件");
        PluginWidgetsEmptyText.Text = WidgetText("widgetsPluginEmpty",
            "当前没有插件注册的小组件，启用提供小组件的插件后会自动显示在这里");

        AutomationProperties.SetName(WidgetsLockLayoutToggle, WidgetsLockLayoutLabel.Text);
        AutomationProperties.SetName(WidgetsResetLayoutButton, resetLabel);
        AutomationProperties.SetName(WidgetDanmakuToggle, WidgetDanmakuLabel.Text);
        AutomationProperties.SetName(WidgetPlayabilityToggle, WidgetPlayabilityLabel.Text);
        AutomationProperties.SetName(WidgetFpsToggle, WidgetFpsLabel.Text);
        AutomationProperties.SetLabeledBy(WidgetGpuOverrideBox, WidgetGpuOverrideLabel);

        string language = _launcherText?.Language ?? string.Empty;
        if (_widgetsLanguage != language)
        {
            _widgetsLanguage = language;
            RefreshWidgetsPage();
        }
    }

    internal void RefreshWidgetsPage()
    {
        if (WidgetsLockLayoutToggle is null)
            return;

        var settings = LauncherWidgetSettingsStore.Load();
        _widgetsSyncing = true;
        try
        {
            WidgetsLockLayoutToggle.IsOn = settings.LockLayout;
            WidgetPlayabilityToggle.IsOn = settings.EnablePlayability;
            WidgetFpsToggle.IsOn = settings.EnableFps;
            string gpuOverride = settings.GpuOverride ?? string.Empty;
            if (WidgetGpuOverrideBox.FocusState == FocusState.Unfocused &&
                !string.Equals(WidgetGpuOverrideBox.Text, gpuOverride, StringComparison.Ordinal))
                WidgetGpuOverrideBox.Text = gpuOverride;
        }
        finally
        {
            _widgetsSyncing = false;
        }

        RebuildPluginWidgetsList(settings);
    }

    internal void RebuildPluginWidgetsList() => RebuildPluginWidgetsList(LauncherWidgetSettingsStore.Load());

    private void RebuildPluginWidgetsList(LauncherWidgetSettings settings)
    {
        if (PluginWidgetsList is null)
            return;

        SyncDanmakuWidget();
        PluginWidgetsList.Children.Clear();
        _pluginWidgetToggles.Clear();

        var widgets = _pluginHost?.AllWidgets().Where(item => !item.Plugin.IsDanmakuWidget).ToList() ?? [];
        PluginWidgetsEmptyText.Visibility = widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (widgets.Count == 0)
        {
            ApplyPluginWidgetSkin();
            InvalidateSettingIndex();
            return;
        }

        string language = _launcherText?.Language ?? string.Empty;
        var textBrush = (Brush)Resources["TextBrush"];
        var mutedBrush = (Brush)Resources["MutedBrush"];
        var lineBrush = (Brush)Resources["LineBrush"];
        var surfaceBrush = (Brush)Resources["SurfaceBrush"];

        foreach (var (plugin, descriptor) in widgets)
        {
            string key = $"{plugin.Manifest.Id}/{descriptor.Id}";
            string localizedTitle = PluginSettingText.Pick(descriptor.Titles, descriptor.Title, language);
            string title = string.IsNullOrWhiteSpace(localizedTitle) ? descriptor.Id : localizedTitle;
            string pluginName = string.IsNullOrWhiteSpace(plugin.Manifest.Name) ? plugin.Manifest.Id : plugin.Manifest.Name;

            bool isEnabled = settings.IsPluginWidgetEnabled(key);

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool samePluginName = string.Equals(title.Trim(), pluginName.Trim(), StringComparison.OrdinalIgnoreCase);

            var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = textBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!samePluginName)
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = pluginName,
                    FontSize = 12,
                    Foreground = mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            Grid.SetColumn(textStack, 0);
            grid.Children.Add(textStack);

            var toggle = new ToggleSwitch
            {
                IsOn = isEnabled,
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(toggle, samePluginName ? title : $"{title} ({pluginName})");
            string capturedKey = key;
            toggle.Toggled += (_, _) =>
            {
                if (_widgetsSyncing)
                    return;
                SaveWidgetsSettings(current => current.SetPluginWidgetEnabled(capturedKey, toggle.IsOn));
            };
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);
            _pluginWidgetToggles.Add(toggle);

            var rowCard = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = lineBrush,
                Background = surfaceBrush,
                Child = grid,
            };
            LauncherCornerStyle.Sweep(rowCard);
            PluginWidgetsList.Children.Add(rowCard);
        }
        ApplyPluginWidgetSkin();
        InvalidateSettingIndex();
    }

    private Control[] WidgetsFocusStops()
    {
        var stops = new List<Control>
        {
            WidgetsLockLayoutToggle,
            WidgetsResetLayoutButton,
            WidgetDanmakuToggle,
            WidgetDanmakuSettingsButton,
            WidgetPlayabilityToggle,
            WidgetFpsToggle,
            WidgetGpuOverrideBox,
        };
        stops.AddRange(_pluginWidgetToggles);
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    private void SaveWidgetsSettings(Action<LauncherWidgetSettings> mutate)
    {
        if (LauncherWidgetSettingsStore.Update(mutate, out _))
            _widgetsSettingsChanged.Publish(EventArgs.Empty);
        else
            RefreshWidgetsPage();
    }

    private void WidgetsLockLayoutToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_widgetsSyncing)
            return;
        SaveWidgetsSettings(settings => settings.LockLayout = WidgetsLockLayoutToggle.IsOn);
    }

    private void WidgetsResetLayoutButton_Click(object sender, RoutedEventArgs args) =>
        _widgetsResetRequested.Publish(EventArgs.Empty);

    internal void SyncDanmakuWidget()
    {
        if (WidgetDanmakuToggle is null) return;
        var widget = _pluginHost?.DanmakuWidget;
        _widgetsSyncing = true;
        try
        {
            WidgetDanmakuToggle.IsEnabled = widget is not null;
            WidgetDanmakuToggle.IsOn = widget?.Enabled == true;
            WidgetDanmakuDescription.Text = widget switch
            {
                null => WidgetText("widgetDanmakuUnavailable", "原生弹幕未能加载，请检查启动器安装是否完整。"),
                { UserDisabled: false, Enabled: false } => WidgetText("widgetDanmakuRetry", "弹幕未能加载，请重新打开开关再试。"),
                _ => WidgetText("pluginsDanmakuDescription", "默认开启，联网收发主页弹幕。可随时关闭。")
            };
            WidgetDanmakuSettingsButton.Visibility = widget?.Manifest.Settings is null
                ? Visibility.Collapsed : Visibility.Visible;
            WidgetDanmakuSettingsButton.Content = widget?.Manifest.Settings?.TitleFor(_launcherText?.Language ?? "zh-CN");
        }
        finally { _widgetsSyncing = false; }
    }

    private void WidgetDanmakuToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_widgetsSyncing || _pluginHost is null)
            return;
        // The existing host preference also remembers a previous explicit opt-out.
        // Do not add a second and potentially conflicting switch to widgets.json.
        _pluginHost.SetDanmakuWidgetEnabled(WidgetDanmakuToggle.IsOn);
        SyncDanmakuWidget();
        DanmakuWidgetChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void WidgetDanmakuSettingsButton_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is { } root)
            await PluginsControl.ShowDanmakuWidgetSettingsAsync(root);
    }

    private void WidgetPlayabilityToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_widgetsSyncing)
            return;
        SaveWidgetsSettings(settings => settings.EnablePlayability = WidgetPlayabilityToggle.IsOn);
    }

    private void WidgetFpsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_widgetsSyncing)
            return;
        SaveWidgetsSettings(settings => settings.EnableFps = WidgetFpsToggle.IsOn);
    }

    private void CommitGpuOverride()
    {
        if (_widgetsSyncing)
            return;
        string trimmed = (WidgetGpuOverrideBox.Text ?? string.Empty).Trim();
        var current = LauncherWidgetSettingsStore.Load();
        if (string.Equals(current.GpuOverride ?? string.Empty, trimmed, StringComparison.Ordinal))
            return;
        SaveWidgetsSettings(settings => settings.GpuOverride = trimmed);
    }

    private void WidgetGpuOverrideBox_LostFocus(object sender, RoutedEventArgs args) => CommitGpuOverride();

    private void WidgetGpuOverrideBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            CommitGpuOverride();
        }
    }
}
