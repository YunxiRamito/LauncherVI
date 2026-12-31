using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _onlineStatusMotion;
    private OnlineMode? _shownOnlineMode;
    // Integrity is fixed for the lifetime of the process. Only the isolated UI
    // fixture can override the display, never the actual permission checks.
    private readonly bool _showPermissionWarning = ReadPermissionWarning();

    private static bool ReadPermissionWarning()
    {
#if DEBUG
        if (LauncherSingleInstance.NotificationProbe)
        {
            switch (Environment.GetEnvironmentVariable("LAUNCHER_VI_PERMISSION_PROBE"))
            {
                case "low": return true;
                case "normal": return false;
            }
        }
#endif
        return Engine.LauncherIntegrity.IsLow;
    }

    private bool _onlineRechecking;
    private long _shownAccountRouteVersion;
    private LauncherConnectionRuntime.SiteSnapshot? _displayedSiteRoutes;

    private void InitializeOnlineStatusUi()
    {
        _shownAccountRouteVersion = LauncherOnlineStatus.AccountRouting.AccountRouteVersion;
        LauncherOnlineStatus.Changed += OnlineStatusChanged;
        ApplyOnlineStatusUi();
    }

    private void ApplyOnlineStatusAppearance(bool rounded)
    {
        // The popup is outside the main visual tree. Reuse the live shell brushes,
        // including any theme-pack or plugin overrides, on every appearance change.
        var acrylic = (AcrylicBrush)Root.Resources["OnlinePanelAcrylic"];
        var surface = ((SolidColorBrush)Root.Resources["SurfaceBrush"]).Color;
        acrylic.TintColor = LauncherPalette.WithAlpha(surface, 255);
        acrylic.TintLuminosityOpacity = _palette.IsDark ? 0.90 : 0.95;
        acrylic.FallbackColor = acrylic.TintColor;
        acrylic.AlwaysUseFallback = _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed;
        OnlineStatusFlyout.AreOpenCloseAnimationsEnabled = !_reduceMotion && !_highContrast &&
            _appearance.MotionEffects == AppearanceMotionEffects.Full;
        foreach (var button in new[] { MoveGuideButton, OnlineRecheckButton, OnlineStayOfflineButton, OnlineConnectionButton })
        {
            ApplyDesignCornerRadius(button, Control.CornerRadiusProperty, ControlDesignCornerRadius, rounded);
            button.FocusVisualPrimaryBrush = (Brush)Root.Resources["FocusBrush"];
            button.FocusVisualSecondaryBrush = (Brush)Root.Resources["FocusHaloBrush"];
        }
        if (OnlineStatusFlyout.IsOpen)
        {
            OnlineStatusPanel.RequestedTheme = Root.ActualTheme;
            ApplyOnlinePanelCorners(rounded);
        }
    }

    private void ApplyOnlinePanelCorners(bool rounded)
    {
        // The presenter belongs to the popup and is outside the main window's corner sweep.
        for (DependencyObject? parent = OnlineStatusPanel; parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not FlyoutPresenter presenter) continue;
            presenter.CornerRadius = new CornerRadius(rounded ? _skinPolicy.Radius ?? 10 : 0);
            break;
        }
    }

    private void DisposeOnlineStatusUi()
    {
        LauncherOnlineStatus.Changed -= OnlineStatusChanged;
        if (_onlineStatusTimer is { } timer) timer.Tick -= UpdateVisibleOnlineRoutes;
        Root.SizeChanged -= OnlineStatusRoot_SizeChanged;
        Root.ActualThemeChanged -= OnlineStatusRoot_ActualThemeChanged;
        _onlineStatusMotion?.Stop();
        _onlineStatusMotion = null;
        OnlineStatusFlyout.Hide();
    }

    private void OnlineStatusChanged()
    {
        if (!_closed) DispatcherQueue.TryEnqueue(ApplyOnlineStatusUi);
    }

    private void ApplyOnlineStatusUi()
    {
        if (_closed) return;
        var status = LauncherOnlineStatus.Current;
        // A change between direct IP and a domain can leave the overall mode unchanged.
        if (_shownAccountRouteVersion != status.AccountRouteVersion)
        {
            _shownAccountRouteVersion = status.AccountRouteVersion;
            if (status.AccountsDisabled)
            {
                _ = _signIn?.CancelAsync();
                PreferencesPane.SetAuthorizationPageReady(false);
            }
            RefreshAvatarAvailability();
            PreferencesPane.RefreshAccountAvailability();
            NotifyAccountConsumers();
            if (!status.AccountsDisabled && !status.ManualOffline)
                AccountRenewalTick();
        }
        bool network = status.Mode != OnlineMode.Normal;
        bool offline = status.Mode == OnlineMode.Offline;
        bool show = network || _showPermissionWarning;
        if (status.Mode != _shownOnlineMode)
        {
            bool reconnected = _shownOnlineMode == OnlineMode.Offline && !offline;
            _shownOnlineMode = status.Mode;
            if (reconnected && (_scoutFailed || _scoutData?.FromCache == true))
            {
                _nextScoutRefresh = 0;
                if (OnLaunchPage && !PreferencesPane.IsOpen && UsesScoutSummary) _ = RefreshDatabaseAsync();
            }
            if (offline) ShowGreetingPresence(null);
            else UpdatePresenceDot(status.Mode);
            TransitionHomeWarning(show);
        }
        if (!show) return;

        PermissionSection.Visibility = _showPermissionWarning ? Visibility.Visible : Visibility.Collapsed;
        NetworkActions.Visibility = NetworkSection.Visibility = network ? Visibility.Visible : Visibility.Collapsed;
        PermissionTitle.Text = _text.Get("launchStatusLowIntegrity");
        PermissionReason.Text = OnlineText("请将启动器移到用户目录后重新打开，无需管理员权限。",
            "請將啟動器移到使用者目錄後重新開啟，無需系統管理員權限。",
            "Move Launcher VI to your user folder and reopen it. No administrator rights are needed.",
            "ランチャーをユーザーフォルダーに移動し、開き直してください。管理者権限は不要です。");
        MoveGuideLabel.Text = _text.Get("homeMoveGuide");
        AutomationProperties.SetName(MoveGuideButton, MoveGuideLabel.Text);
        if (network)
        {
            OnlineStatusTitle.Text = offline
                ? OnlineText("离线模式", "離線模式", "Offline mode", "オフラインモード")
                : OnlineText("受限模式", "受限模式", "Limited mode", "制限モード");
            OnlineStatusReason.Text = OnlineStatusDescription(status);
        }

        bool both = network && _showPermissionWarning;
        string title = network ? OnlineStatusTitle.Text : PermissionTitle.Text;
        string reason = network ? OnlineStatusReason.Text : PermissionReason.Text;
        InstallWarningText.Text = both ? OnlineText("2 项异常", "2 項異常", "2 issues", "問題 2 件")
            : network ? $"{title} · {reason.Split('\n')[0]}" : title;
        if (both)
        {
            title = $"{PermissionTitle.Text} · {title}";
            reason = $"{PermissionReason.Text}\n{reason}";
        }
        AutomationProperties.SetName(InstallWarningButton, title);
        AutomationProperties.SetName(OnlineStatusDetails, title);
        AutomationProperties.SetHelpText(InstallWarningButton, reason);
        if (ToolTipService.GetToolTip(InstallWarningButton) is not TextBlock tip)
        {
            tip = new TextBlock { MaxWidth = 282, TextWrapping = TextWrapping.Wrap };
            ToolTipService.SetToolTip(InstallWarningButton, tip);
        }
        tip.Text = title + "\n" + reason;
        if (!network)
        {
            if (OnlineStatusFlyout.IsOpen && MoveGuideButton.IsLoaded)
                MoveGuideButton.Focus(FocusState.Programmatic);
            return;
        }

        OnlineStatusRoutes.Visibility = status.ManualOffline ? Visibility.Collapsed : Visibility.Visible;
        _displayedSiteRoutes = status.ManualOffline ? null : LauncherConnectionRuntime.SiteRouting;
        OnlineStatusRoutes.Text = _displayedSiteRoutes is null ? string.Empty : OnlineRouteSummary(_displayedSiteRoutes);
        OnlineRecheckButton.IsEnabled = !_onlineRechecking;
        OnlineRecheckLabel.Text = _onlineRechecking
            ? OnlineText("正在检测…", "正在檢測…", "Checking…", "確認中…")
            : status.ManualOffline
                ? OnlineText("恢复在线", "恢復連線", "Go online", "オンラインに戻る")
                : OnlineText("重新检测", "重新檢測", "Check again", "再確認");
        OnlineStayOfflineButton.Visibility = offline && !status.ManualOffline ? Visibility.Visible : Visibility.Collapsed;
        OnlineStayOfflineButton.IsEnabled = !_onlineRechecking;
        OnlineStayOfflineLabel.Text = OnlineText("本次启动保持离线", "本次啟動保持離線",
            "Stay offline for this session", "今回はオフラインのままにする");
        OnlineConnectionLabel.Text = OnlineText("连接设置", "連線設定", "Connection settings", "接続設定");
        AutomationProperties.SetName(OnlineRecheckButton, OnlineRecheckLabel.Text);
        AutomationProperties.SetName(OnlineStayOfflineButton, OnlineStayOfflineLabel.Text);
        AutomationProperties.SetName(OnlineConnectionButton, OnlineConnectionLabel.Text);
    }

    private string OnlineStatusDescription(OnlineStatusSnapshot status)
    {
        if (status.ManualOffline)
            return OnlineText("已暂停启动器内置联网功能和自动重连。仍可启动已安装的版本、查看本地资料。重启启动器后将恢复联网。",
                "已暫停啟動器內建連線功能和自動重新連線。仍可啟動已安裝的版本、查看本機資料。重新啟動後將恢復連線。",
                "Built-in online features and automatic retries are paused until you go online or restart Launcher VI. Installed versions and local data are still available.",
                "再接続するかランチャーを再起動するまで、内蔵の通信機能と自動再接続を停止します。インストール済みのバージョンとローカルデータは引き続き利用できます。");
        if (status.Mode == OnlineMode.Offline)
            return OnlineText("四条网站线路连续两次连接失败。每 60 秒自动重连。仍可启动已安装的版本或尝试其他下载源。",
                "四條網站線路連續兩次連線失敗。每 60 秒自動重新連線。仍可啟動已安裝的版本或嘗試其他下載來源。",
                "All four site routes failed twice. Launcher VI retries every 60 seconds. You can still launch installed versions or try other download sources.",
                "4 つの接続先すべてで 2 回続けて接続に失敗しました。60 秒ごとに再接続します。インストール済みのバージョンの起動や、ほかのダウンロード元の利用は可能です。");
        List<string> reasons = [];
        if (status.DirectIp)
            reasons.Add(OnlineText("IP 直连时暂停账号服务和官方 AI，CC 仓库下载按访客额度计算。切换到域名线路后自动恢复。",
                "IP 直連時暫停帳號服務和官方 AI，CC 儲存庫下載按訪客額度計算。切換到網域線路後自動恢復。",
                "Direct IP pauses account services and official AI. CC downloads use the guest allowance. Switching to a domain restores access.",
                "IP 直接接続中はアカウント機能と公式 AI を停止し、CC のダウンロードにはゲスト枠を適用します。ドメイン経由に戻すと自動で再開します。"));
        if (status.Failures.Count != 0)
        {
            string affected = string.Join(_text.Language == "en" ? ", " : "、", status.Failures.Select(OnlineFeatureName));
            reasons.Add(string.Format(OnlineText("{0}暂时无法连接。", "{0}暫時無法連線。", "Connection issues with {0}.", "{0}に接続できません。"), affected));
        }
        reasons.Add(OnlineText("每 60 秒自动重新检测。", "每 60 秒自動重新檢測。",
            "Launcher VI rechecks every 60 seconds.", "60 秒ごとに接続を再確認します。"));
        return string.Join("\n", reasons);
    }

    private string OnlineRouteSummary(LauncherConnectionRuntime.SiteSnapshot routes)
    {
        List<(string Label, string Detail)> lines = [];
        foreach (var route in LauncherSiteRoutes.All)
        {
            string label = route.Source switch
            {
                LauncherSiteSource.ViTop => "VI",
                LauncherSiteSource.VixTop => "VIX",
                LauncherSiteSource.ViCc => "VI-CC",
                _ => OnlineText("IP 直连", "IP 直連", "Direct IP", "IP 直接接続")
            };
            string detail = !routes.Results.TryGetValue(route.Source, out var result)
                ? LauncherConnectionText.Get(_text.Language, "testNotRun")
                : result.State switch
                {
                    LauncherProbeState.Reachable => $"{result.Milliseconds} ms",
                    LauncherProbeState.TimedOut => LauncherConnectionText.Get(_text.Language, "testTimeout"),
                    LauncherProbeState.Unreachable => OnlineText("无法连接", "無法連線", "Unreachable", "接続できません"),
                    _ => LauncherConnectionText.Get(_text.Language, "testUnavailable")
                };
            if (route.Source == routes.Decision.EffectiveSource && (!routes.Decision.Automatic || routes.Decision.Measured))
                label += " · " + (routes.Decision.Automatic
                    ? OnlineText("自动选择", "自動選擇", "Auto", "自動選択")
                    : OnlineText("手动首选", "手動首選", "Preferred", "手動設定"));
            lines.Add((label, detail));
        }
        return string.Join("\n", lines.GroupBy(line => line.Detail)
            .Select(group => $"{string.Join(" / ", group.Select(line => line.Label))}  ·  {group.Key}"));
    }

    private string OnlineFeatureName(OnlineFeature feature) => feature switch
    {
        OnlineFeature.Account => OnlineText("账号", "帳號", "account services", "アカウント"),
        OnlineFeature.Presence => OnlineText("在线人数", "線上人數", "online count", "オンライン人数"),
        OnlineFeature.Danmaku => OnlineText("弹幕", "彈幕", "danmaku", "弾幕"),
        OnlineFeature.Ai => OnlineText("官方 AI", "官方 AI", "official AI", "公式 AI"),
        OnlineFeature.Repository => OnlineText("仓库目录", "儲存庫目錄", "repository catalog", "リポジトリ一覧"),
        OnlineFeature.Dependencies => OnlineText("依赖下载", "相依檔案下載", "dependencies", "依存ファイル"),
        OnlineFeature.Workshop => OnlineText("创意工坊", "創意工坊", "Workshop", "ワークショップ"),
        OnlineFeature.Updates => OnlineText("启动器更新", "啟動器更新", "Launcher VI updates", "ランチャーの更新"),
        OnlineFeature.Profiles => OnlineText("启动配置", "啟動設定", "launch profiles", "起動プロファイル"),
        OnlineFeature.Themes => OnlineText("主题", "佈景主題", "themes", "テーマ"),
        OnlineFeature.Website => OnlineText("官网", "官網", "website", "公式サイト"),
        _ => OnlineText("文件下载", "檔案下載", "downloads", "ダウンロード")
    };

    private string OnlineText(string zh, string hant, string en, string ja) =>
        _text.Language switch { "zh-Hant" => hant, "en" => en, "ja" => ja, _ => zh };

    private void UpdateHomeHint()
    {
        if (_closed || LaunchHintHost is null) return;
        bool warning = InstallWarningButton.Visibility == Visibility.Visible;
        bool failed = !warning && _titleUpdates?.HasUnseenFailure == true;
        LaunchHintHost.Visibility = warning || failed ? Visibility.Collapsed : Visibility.Visible;
        TaskWarningButton.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed)
        {
            TaskWarningText.Text = _text.Get("homeTaskFailed");
            AutomationProperties.SetName(TaskWarningButton, TaskWarningText.Text);
            ToolTipService.SetToolTip(TaskWarningButton, TaskWarningText.Text);
        }
    }

    private void TaskWarning_Click(object sender, RoutedEventArgs args)
    {
        if (_titleUpdates is not null) ShowTaskCenterAt(_titleUpdates.Buttons[0]);
    }

    private void TaskWarning_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) TaskWarning_Click(sender, new RoutedEventArgs());
    }

    private void HomeWarning_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown && !OnlineStatusFlyout.IsOpen) OnlineStatusFlyout.ShowAt(InstallWarningButton);
    }

    private void FitOnlineStatusPanel()
    {
        // Flyout content is measured in window DIPs, outside the scaled homepage.
        // Leave room for the presenter padding and the anchor above the bottom edge.
        OnlineStatusPanel.Width = Math.Clamp(Root.ActualWidth - 64, 160, 288);
        OnlineStatusPanel.MaxHeight = Math.Clamp(Root.ActualHeight - 64, 160, 440);
    }

    private void OnlineStatusRoot_SizeChanged(object sender, SizeChangedEventArgs args) => FitOnlineStatusPanel();
    private void OnlineStatusRoot_ActualThemeChanged(FrameworkElement sender, object args) =>
        OnlineStatusPanel.RequestedTheme = Root.ActualTheme;

    private void UpdateVisibleOnlineRoutes(DispatcherQueueTimer timer, object args)
    {
        // A fresh measurement need not change the mode. Reuse the shell timer and
        // the published snapshot only, without issuing new probes from the UI.
        if (_closed || !OnlineStatusFlyout.IsOpen || _shownOnlineMode == OnlineMode.Normal || LauncherOnlineStatus.ManualOffline) return;
        var routes = LauncherConnectionRuntime.SiteRouting;
        if (ReferenceEquals(_displayedSiteRoutes, routes)) return;
        _displayedSiteRoutes = routes;
        OnlineStatusRoutes.Text = OnlineRouteSummary(routes);
    }

    private void OnlineStatusFlyout_Opening(object? sender, object args)
    {
        OnlineStatusPanel.RequestedTheme = Root.ActualTheme;
        FitOnlineStatusPanel();
        ApplyOnlineStatusUi();
        PlayThemeSound("selected");
    }

    private void OnlineStatusFlyout_Opened(object? sender, object args)
    {
        if (_closed || (!_showPermissionWarning && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal))
        {
            OnlineStatusFlyout.Hide();
            return;
        }
        Root.SizeChanged += OnlineStatusRoot_SizeChanged;
        Root.ActualThemeChanged += OnlineStatusRoot_ActualThemeChanged;
        _onlineStatusTimer.Tick += UpdateVisibleOnlineRoutes;
        SyncBackgroundTimers();
        ApplyOnlinePanelCorners(EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
        SyncCornerRadiiAfterLayout(OnlineStatusPanel);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !OnlineStatusFlyout.IsOpen || !OnlineStatusPanel.IsLoaded) return;
            OnlineStatusDetails.ChangeView(null, 0, null, true);
            var first = _showPermissionWarning ? MoveGuideButton :
                OnlineRecheckButton.IsEnabled ? OnlineRecheckButton : OnlineConnectionButton;
            first.Focus(FocusState.Programmatic);
        });
    }

    private void OnlineStatusFlyout_Closed(object? sender, object args)
    {
        _onlineStatusTimer.Tick -= UpdateVisibleOnlineRoutes;
        SyncBackgroundTimers();
        Root.SizeChanged -= OnlineStatusRoot_SizeChanged;
        Root.ActualThemeChanged -= OnlineStatusRoot_ActualThemeChanged;
        if (!_closed && !_showPermissionWarning && _shownOnlineMode == OnlineMode.Normal && !MainInteractionBlocked)
            RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
    }

    private async void OnlineRecheck_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _onlineRechecking) return;
        PlayThemeSound("selected");
        _onlineRechecking = true;
        ApplyOnlineStatusUi();
        try
        {
            if (LauncherOnlineStatus.ManualOffline)
                LauncherOnlineStatus.SetManualOffline(false);
            LauncherOnlineStatus.TryBeginReconnect(immediate: true);
            await RefreshOnlineStatusAsync();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _onlineRechecking = false;
            ApplyOnlineStatusUi();
        }
    }

    private void OnlineStayOffline_Click(object sender, RoutedEventArgs args)
    {
        if (_onlineRechecking || LauncherOnlineStatus.Current.Mode != OnlineMode.Offline) return;
        PlayThemeSound("toggle");
        LauncherOnlineStatus.SetManualOffline(true);
        ApplyOnlineStatusUi();
        OnlineRecheckButton.Focus(FocusState.Programmatic);
    }

    private void OnlineConnection_Click(object sender, RoutedEventArgs args)
    {
        OnlineStatusFlyout.Hide();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && !PreferencesPane.IsOpen)
                OpenSettingsCategory(PreferencesPane.SelectConnectionCategory,
                    InstallWarningButton.IsEnabled ? InstallWarningButton : RepositoryPicker.FocusTargetButton, "connection");
        });
    }

    private void TransitionHomeWarning(bool show)
    {
        bool wasVisible = InstallWarningButton.Visibility == Visibility.Visible;
        _onlineStatusMotion?.Stop();
        _onlineStatusMotion = null;
        if (show)
        {
            InstallWarningButton.Visibility = Visibility.Visible;
            UpdateHomeHint();
        }
        else
        {
            bool restore = !OnlineStatusFlyout.IsOpen && InstallWarningButton.FocusState != FocusState.Unfocused;
            if (OnlineStatusFlyout.IsOpen) OnlineStatusFlyout.Hide();
            if (restore && !MainInteractionBlocked) RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
        }
        InstallWarningButton.IsEnabled = show;
        void Finish()
        {
            InstallWarningButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            InstallWarningButton.Opacity = 1;
            UpdateHomeHint();
            UpdateFocusTargets();
        }
        if (_reduceMotion || _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed || !RepositoryStatusRow.IsLoaded)
        {
            Finish();
            return;
        }
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame { Value = show ? (wasVisible ? 0.45 : 0) : 1, KeyTime = TimeSpan.Zero });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            Value = show ? 1 : 0,
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(show ? 200 : 145)),
            KeySpline = new KeySpline { ControlPoint1 = new Point(.22, .8), ControlPoint2 = new Point(.28, 1) }
        });
        Storyboard.SetTarget(fade, InstallWarningButton);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var motion = _onlineStatusMotion = new Storyboard();
        motion.Children.Add(fade);
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_onlineStatusMotion, motion)) return;
            _onlineStatusMotion = null;
            motion.Stop();
            if (!_closed) Finish();
        };
        motion.Begin();
    }
}
