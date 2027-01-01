using System.Globalization;
using System.IO;
using LauncherVI.Engine;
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
    private Engine.LauncherJobManager _jobManager = null!;
    private Engine.LauncherPortOperation _deployment = null!;
    private GameSettingsSession _gameSession = null!;
    internal void AttachServices(Engine.LauncherJobManager jobManager, Engine.LauncherPortOperation deployment, GameSettingsSession game)
    {
        _gameSession = game;
        _jobManager = jobManager;
        _deployment = deployment;
    }

    internal LauncherDialogTheme DialogTheme { get; set; }
    internal event Action? BrowsePluginsRequested;
    internal Button BrowsePluginsControl => BrowsePluginsButton;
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
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibility = new();
    private bool _syncingPermissions;

    private readonly SolidColorBrush _cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush, _softBrush;
    private string? _renderedLanguage;

    public PluginsPane()
    {
        InitializeComponent();
        // Dynamic rows and the XAML header share the same live palette brushes.
        _cardBrush = (SolidColorBrush)Resources["PluginCardBrush"];
        _lineBrush = (SolidColorBrush)Resources["PluginLineBrush"];
        _textBrush = (SolidColorBrush)Resources["PluginTextBrush"];
        _mutedBrush = (SolidColorBrush)Resources["PluginMutedBrush"];
        _accentBrush = (SolidColorBrush)Resources["PluginAccentBrush"];
        _softBrush = (SolidColorBrush)Resources["PluginAccentSoftBrush"];
        InitializeListMotion();
        Loaded += (_, _) => FocusButtonCreated?.Invoke(PolicyToggle);
        Unloaded += (_, _) => FocusButtonRemoved?.Invoke(PolicyToggle);
        StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            StatusText.Visibility = string.IsNullOrWhiteSpace(StatusText.Text) ? Visibility.Collapsed : Visibility.Visible);
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _textSource = text;
        _text = text.Get;
        HeadingText.Text = _text("pluginsHeading");
        InstallLabel.Text = _text("pluginsInstall");
        OpenFolderLabel.Text = _text("pluginsOpenFolder");
        AutomationProperties.SetName(InstallButton, InstallLabel.Text);
        AutomationProperties.SetName(OpenFolderButton, OpenFolderLabel.Text);
        ToolTipService.SetToolTip(InstallButton, InstallLabel.Text);
        ToolTipService.SetToolTip(OpenFolderButton, OpenFolderLabel.Text);
        ArrangeCommands(PluginHeader.ActualWidth);
        EmptyHeading.Text = _text("pluginsEmptyHeading");
        EmptyText.Text = _text("pluginsEmpty");
        BrowsePluginsButton.Content = _text("pluginsBrowse");
        PermissionsHeading.Text = _text("pluginsPermissionsHeading");
        PermissionsHint.Text = _text("pluginsPermissionsHint");
        NonSandboxTitle.Text = _text("pluginsNotSandboxTitle");
        NonSandboxBody.Text = _text("pluginsNotSandboxBody");
        AllowModsLabel.Text = _text("pluginsAllowMods");
        AllowThemeLabel.Text = _text("pluginsAllowTheme");
        AllowStorageLabel.Text = _text("pluginsAllowStorage");
        AutomationProperties.SetName(AllowModsToggle, AllowModsLabel.Text);
        AutomationProperties.SetName(AllowThemeToggle, AllowThemeLabel.Text);
        AutomationProperties.SetName(AllowStorageToggle, AllowStorageLabel.Text);
        AutomationProperties.SetName(PolicyToggle, PermissionsHeading.Text);
        if (_renderedLanguage != text.Language)
        {
            _renderedLanguage = text.Language;
            Refresh();
        }
    }

    /// <summary>Real brushes from the settings shell; the XAML starts transparent.</summary>
    private void BrowsePlugins_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "selected");
        BrowsePluginsRequested?.Invoke();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush soft, Brush onSoft)
    {
        // Rebuilding the list would close the flyout and commit unfinished edits.
        SetPaletteColor(_cardBrush, card);
        SetPaletteColor(_lineBrush, line);
        SetPaletteColor(_textBrush, text);
        SetPaletteColor(_mutedBrush, muted);
        SetPaletteColor(_accentBrush, accent);
        SetPaletteColor(_softBrush, soft);
        SetPaletteColor((SolidColorBrush)Resources["PluginOnSoftBrush"], onSoft);

        bool highContrast = _accessibility.HighContrast;
        bool dark = LauncherControlFill.IsDark(card);
        ((SolidColorBrush)Resources["PluginCommandBrush"]).Color = highContrast
            ? ((SolidColorBrush)Resources["PluginCardBrush"]).Color : LauncherControlFill.Rest(dark);
        ((SolidColorBrush)Resources["PluginCommandStrokeBrush"]).Color = highContrast
            ? ((SolidColorBrush)Resources["PluginLineBrush"]).Color : LauncherControlFill.Stroke(dark);

        UpdatePluginSkinColors();
    }

    private static void SetPaletteColor(SolidColorBrush target, Brush brush)
    {
        if (brush is SolidColorBrush source && target.Color != source.Color) target.Color = source.Color;
    }

    /// <summary>Set by the main window once the plugin host exists.</summary>
    internal void AttachHost(LauncherPluginHost host)
    {
        _host = host;
        Refresh();
    }

    private string? _lastRenderedSignature;

    private string ComputeRenderSignature()
    {
        var plugins = _host?.Plugins.Where(p => !p.IsDanmakuWidget)
            .Select(p => $"{p.Manifest.Id}:{p.Manifest.Version}:{p.Enabled}:{p.UserDisabled}:{p.EntryBlocked}:{p.Error}")
            ?? [];
        return string.Join("|", plugins) + "||"
               + string.Join(",", _updateIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)) + "||"
               + string.Join(",", _expanded.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)) + "||"
               + (_host?.Plugins.Count ?? 0);
    }

    /// <summary>Skip full DOM clear/rebuild when nothing relevant changed since the last render.</summary>
    internal void RefreshIfChanged()
    {
        if (PluginList is null)
            return;
        if (PluginList.Children.Count > 0 && _lastRenderedSignature == ComputeRenderSignature())
        {
                return;
        }
        Refresh();
    }

    /// <summary>Rebuild the list from the host's current state.</summary>
    internal void Refresh()
    {
        if (PluginList is null)
            return;
        _lastRenderedSignature = ComputeRenderSignature();

        string? restore = XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Control focused &&
            _focusStops.Contains(focused) ? AutomationProperties.GetAutomationId(focused) : null;
        foreach (var button in _focusStops.OfType<Button>())
            FocusButtonRemoved?.Invoke(button);
        PluginList.Children.Clear();
        _focusStops.Clear();

        var plugins = _host?.Plugins.Where(plugin => !plugin.IsDanmakuWidget).ToList() ?? [];
        _expanded.RemoveWhere(id => !plugins.Any(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        SyncPermissions();
        UpdatePolicyBanner(plugins);

        _syncingPermissions = true;
        try
        {
            foreach (var plugin in plugins)
                PluginList.Children.Add(BuildRow(plugin));
            if (_host is not null) AddUnloadedRollbackRows(_host);
            int count = PluginList.Children.Count;
            PluginCount.Text = count.ToString(CultureInfo.CurrentCulture);
            EmptyLibrary.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PluginListFrame.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (PluginList.Children.LastOrDefault() is Border last) last.BorderThickness = new Thickness(0);
        }
        finally
        {
            _syncingPermissions = false;
        }
        LauncherCornerStyle.Sweep(PermissionsCard);
        ApplyPluginPageSkin();
        if (!string.IsNullOrEmpty(restore)) RestoreFocusByAutomationId(restore);
    }

    internal Control[] FocusStops()
    {
        var controls = new List<Control> { InstallButton, OpenFolderButton, BrowsePluginsButton };
        controls.AddRange(_focusStops);
        controls.Add(PolicyToggle);
        if (PolicyBody.Visibility == Visibility.Visible)
            controls.AddRange([AllowModsToggle, AllowThemeToggle, AllowStorageToggle]);
        return controls.Where(IsFocusable).Distinct().ToArray();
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

    private ToggleSwitch BuildToggle(LoadedPlugin plugin, string displayName, bool editable)
    {
        var toggle = RegisterFocusStop(new ToggleSwitch
        {
            IsOn = plugin.Enabled,
            MinWidth = 0,
            OnContent = string.Empty,
            OffContent = string.Empty,
            IsEnabled = editable,
        });
        AutomationProperties.SetAutomationId(toggle, $"PluginToggle_{plugin.Manifest.Id}");
        AutomationProperties.SetName(toggle,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsToggle"), displayName));
        string pluginId = plugin.Manifest.Id;
        toggle.Toggled += (_, _) =>
        {
            if (_busy || _host is null || _syncingPermissions)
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
        return toggle;
    }

    private Button BuildRemoveButton(LoadedPlugin plugin, string displayName)
    {
        string pluginId = plugin.Manifest.Id;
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
        });
        AutomationProperties.SetAutomationId(remove, $"PluginRemove_{pluginId}");
        AutomationProperties.SetName(remove,
            _text("pluginsRemove") + " · " + displayName);
        remove.Click += async (_, _) =>
        {
            // async void: anything that escapes here terminates the process, so the whole
            // body is guarded.
            SoundRequested?.Invoke(this, "selected");
            try
            {
                if (_host is null || XamlRoot is null ||
                    !await ConfirmRemoveAsync(_host, displayName, XamlRoot, DialogTheme, _text,
                        () => SoundRequested?.Invoke(this, "back")))
                    return;
                using var operation = _deployment.TryEnter();
                if (operation is null || !_host.Plugins.Contains(plugin))
                {
                    StatusText.Text = _text(operation is null ? "repoAdoptBusy" : "workshopModUpdateChanged");
                    return;
                }
                var (_, message) = _host.Remove(pluginId, UiLanguage);
                StatusText.Text = message;
                Refresh();
                PluginsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                StatusText.Text = error.Message;
            }
        };
        return remove;
    }

    /// <summary>当前界面语言，用于选插件清单里的本地化标签。</summary>
    private string UiLanguage => _textSource?.Language ?? "zh-CN";

    /// <summary>
    /// 插件详情中的设置入口。菜单内容由清单决定：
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
            Content = _text("pluginsSettings"),
            MinHeight = 30, MinWidth = 0, Padding = new Thickness(10, 5, 10, 5),
            FontSize = 12, CornerRadius = new CornerRadius(6),
            Style = (Style)Resources["PluginCommandButtonStyle"],
            IsEnabled = !_busy,
        };
        AutomationProperties.SetAutomationId(button, $"PluginsMore_{plugin.Manifest.Id}");
        AutomationProperties.SetName(button,
            _text("pluginsSettings") + " · " + displayName);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        // 每次打开都重建：设置值可能被手改过 settings.json，缓存表单会显示旧值。
        flyout.Opening += (_, _) =>
        {
            flyout.Content = LauncherDialog.Scroll(BuildMoreMenu(plugin, displayName),
                Math.Clamp((XamlRoot?.Size.Height ?? 560) - 120, 160, 520));
            LauncherDialog.ApplyFlyoutPalette(flyout, DialogTheme);
        };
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

        if (!plugin.NativeWidget && plugin.Identity.Length > 0 && plugin.Manifest.EntryAssembly.Length > 0 &&
            _host is { } host)
        {
            bool allow = !host.LegacyRequested(plugin);
            panel.Children.Add(BuildMenuAction(_text(allow ? "pluginsUseLegacy" : "pluginWorkerOne"),
                $"PluginMenu_{plugin.Manifest.Id}_legacy", async () =>
                {
                    if (XamlRoot is not { } root) return;
                    try
                    {
                        if (allow)
                        {
                            var dialog = LauncherDialog.Create(root, DialogTheme, displayName,
                                LauncherDialog.Text(_text("pluginLegacyOneRisk"), DialogTheme),
                                primaryButtonText: _text("pluginsConfirmLegacy"), closeButtonText: _text("cancel"),
                                defaultButton: ContentDialogButton.Close);
                            if (await LauncherDialog.ShowSerializedAsync(dialog, "plugins") != ContentDialogResult.Primary ||
                                host != _host || root != XamlRoot) return;
                        }
                        StatusText.Text = host.RequestLegacy(plugin, allow)
                            ? _text("pluginRestartOne") : _text("pluginsModeFailure");
                    }
                    catch (Exception) { StatusText.Text = _text("pluginsModeFailure"); }
                }));
        }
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
        TrackPluginEditor(panel);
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
            Style = (Style)Resources["PluginCommandButtonStyle"],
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

    private bool _restartingLauncher;

    private async Task ConfirmAndRestartLauncherAsync()
    {
        if (_restartingLauncher || XamlRoot is not { } root)
            return;
        if (_deployment.IsBusy || _gameSession.IsRunning || _jobManager.Active().Count > 0)
        {
            StatusText.Text = _text("shaderCleanupBusy");
            return;
        }
        _restartingLauncher = true;
        try
        {
            SoundRequested?.Invoke(this, "selected");
            string title = PluginTextOr("pluginsRestartConfirmTitle",
                "重启 Launcher VI？", "重新啟動 Launcher VI？", "Restart Launcher VI?", "Launcher VI を再起動しますか？");
            string body = PluginTextOr("pluginsRestartConfirmBody",
                "将关闭当前窗口并立即重新启动，以完成待处理的插件更新、卸载或回退操作。",
                "將關閉目前視窗並立即重新啟動，以完成待處理的外掛更新、移除或還原操作。",
                "This closes the current window and relaunches Launcher VI to finish pending plugin updates, removals, or rollbacks.",
                "現在のウィンドウを閉じて再起動し、保留中のプラグイン更新・削除・ロールバックを完了します。");
            string primary = PluginTextOr("pluginsRestartNow",
                "立即重启启动器", "立即重新啟動啟動器", "Restart launcher now", "今すぐランチャーを再起動");
            var dialog = LauncherDialog.Create(
                root,
                DialogTheme,
                title,
                LauncherDialog.Text(body, DialogTheme),
                primaryButtonText: primary,
                closeButtonText: _text("cancel"),
                defaultButton: ContentDialogButton.Close);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "plugins") != ContentDialogResult.Primary)
            {
                SoundRequested?.Invoke(this, "back");
                return;
            }
            if (_deployment.IsBusy || _gameSession.IsRunning || _jobManager.Active().Count > 0)
            {
                StatusText.Text = _text("shaderCleanupBusy");
                return;
            }
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                StatusText.Text = _text("workshopPluginRestartHint");
                return;
            }
            int pid = Environment.ProcessId;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c \"for /L %i in (1,1,20) do (tasklist /FI \"PID eq {pid}\" /NH 2>nul | find \"{pid}\" >nul && (ping -n 2 127.0.0.1 >nul) || (start \"\" \"%LAUNCHER_VI_RESTART_EXE%\" & exit /b 0))\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.Environment["LAUNCHER_VI_RESTART_EXE"] = exe;
            System.Diagnostics.Process.Start(psi);
            Application.Current?.Exit();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"Restart launcher failed: {error.Message}");
            StatusText.Text = _text("workshopPluginRestartHint");
        }
        finally
        {
            _restartingLauncher = false;
        }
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
            body.Children.Add(BuildSettingRow(widget, field, status));
        body.Children.Add(status);
        LauncherCornerStyle.Sweep(body);
        TrackPluginEditor(body);
        var theme = LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush, _textBrush, _textBrush, _mutedBrush,
            _accentBrush, LauncherCornerStyle.RoundedFor(this));
        var dialog = LauncherDialog.Create(root, theme, settings.TitleFor(UiLanguage),
            LauncherDialog.Scroll(body, Math.Clamp(root.Size.Height - 196, 150, 490)),
            closeButtonText: _text("close"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, "WidgetDanmakuSettings");
        await LauncherDialog.ShowSerializedAsync(dialog, "widgets");
    }

    /// <summary>一行：标签 + 控件（+ 提示）。控件直接写 <c>settings.json</c>，没有确认按钮。</summary>
    private FrameworkElement BuildSettingRow(LoadedPlugin plugin, PluginSettingDefinition field, TextBlock status)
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

        // Flyouts and dialogs have a separate focus scope. Do not keep their inputs in the page.
        var control = BuildSettingControl(plugin, field, current, status, language);
        AutomationProperties.SetName(control, field.LabelFor(language));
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
                var combo = new LauncherComboBox { MinWidth = 170, IsEnabled = usable };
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

    private string DescribeState(LoadedPlugin plugin)
    {
        // 类型标签独立于启停状态：一个默认关闭的浮层插件，列表里也得看得出它是浮层，
        // 而不是只写一句「已停用」。停用的插件不会被实例化，所以类型只有清单说得出来。
        bool overlay = plugin.OverlayProvider is not null || plugin.Manifest.Overlay;
        string type = overlay ? _text("pluginsStateOverlay")
            : plugin.SurfaceProvider is not null ? _text("pluginsStateSurface")
            : string.Empty;

        string state;
        if (plugin.UserDisabled)
            state = _text("pluginsStateDisabled");
        else if (plugin.EntryBlocked)
            state = _text("pluginsStateBlocked");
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
    internal static async Task<bool> ConfirmRemoveAsync(LauncherPluginHost host, string pluginName, XamlRoot root,
        LauncherDialogTheme theme, Func<string, string> text, Action cancelled)
    {
        if (host.GetPreference(LauncherPluginHost.SkipRemoveWarningKey, false))
            return true;
        var checkbox = new CheckBox
        {
            Content = text("pluginsRemoveDontAsk"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
        };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, text("pluginsRemoveBody"), pluginName),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        });
        body.Children.Add(checkbox);

        AutomationProperties.SetAutomationId(checkbox, "PluginRemoveDontAsk");
        var dialog = LauncherDialog.Create(root, theme, text("pluginsRemoveTitle"), body,
            primaryButtonText: text("pluginsRemove"), closeButtonText: text("cancel"),
            defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, "PluginRemoveConfirm");

        var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "plugins");
        if (shown is not { } result)
            return false;

        if (result != ContentDialogResult.Primary)
        {
            cancelled();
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
