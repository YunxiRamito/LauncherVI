using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherTelemetryClient.ScoutTotals _scoutTotals;
    private TextBlock? _welcomeScoutStats;
    private int _scoutEpoch;
    private readonly SemaphoreSlim _scoutSync = new(1, 1);

    private void InitializeTelemetryUi()
    {
        var telemetry = LauncherRuntime.Settings.Telemetry;
        PreferencesPane.SetStarScoutConsent(string.Equals(telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase));
        PreferencesPane.StarScoutConsentChanged += StarScoutConsentChanged;
        PreferencesPane.StarScoutAdviceRequested += (_, _) =>
        {
            bool accepted = LauncherRuntime.Settings.Telemetry.ConsentState == "accepted";
            string? repo = accepted && SelectedRepository is { Length: > 0 } selected && selected != CustomRepositoryId
                ? ActiveRepositoryCatalog?.Find(selected)?.Repo : null;
            string? gpu = accepted ? LauncherBenchmarkCollector.GetHardwareSpec().Gpu : null;
            SettingsPane.OpenExternalUrl(LauncherTelemetryClient.BuildScoutAdviceUrl(accepted, repo, gpu));
        };
    }

    private async Task InitializeTelemetryConsentAsync()
    {
        if (_closed)
            return;

        _ = StartupStepAsync("scout-count", RefreshStarScoutCountAsync());
        if (WelcomeHost.Visibility == Visibility.Visible)
        {
            try { await ShowWelcomeAsync(); }
            finally { _welcomeScoutStats = null; }
        }
        // A theme-only upgrade must continue normal syncing without changing the existing choice.
        if (!_closed && !WelcomeShowScout && LauncherRuntime.Settings.Telemetry.ConsentState != "unset")
            _ = StartupStepAsync("scout-sync", SyncStarScoutAsync());
    }

    private async Task RefreshStarScoutCountAsync()
    {
        var totals = await LauncherTelemetryClient.FetchStarScoutTotalsAsync(_lifetime.Token).ConfigureAwait(true);
        if (_closed) return;
        _scoutTotals = totals;
        if (totals.Devices > 0)
            PreferencesPane.SetStarScoutCount(totals.Devices);
        RefreshWelcomeScoutStats();
    }

    private void RefreshWelcomeScoutStats()
    {
        if (_welcomeScoutStats is not { } label) return;
        var parts = new List<string>();
        void Add(string key, int count)
        {
            if (count > 0) parts.Add(string.Format(_text.Get(key), count));
        }
        Add("welcomeScoutAccounts", _scoutTotals.Accounts);
        Add("welcomeScoutDevices", _scoutTotals.Devices);
        Add("welcomeScoutSamples", _scoutTotals.Samples);
        label.Text = string.Join("  ·  ", parts);
        label.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private StackPanel CreateScoutInformation(LauncherDialogTheme theme, CheckBox? choice = null)
    {
        var bodyStack = new StackPanel { Spacing = 12 };

        // Keep the badge preview and a plain-language upload summary in view.
        var scopeStack = new StackPanel { Spacing = 10 };

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE950", _text.Get("scoutHardware"),
            _text.Get("scoutHardwareDetail"),
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE9D9", _text.Get("scoutRun"),
            _text.Get("scoutRunDetail"),
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(theme.Line),
            Margin = new Thickness(0, 1, 0, 1),
        });

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uEA18", _text.Get("scoutPrivacyTitle"),
            _text.Get("scoutPrivacy"),
            theme.Accent, theme.Text, theme.Muted, _text.Get("scoutSource")));

        var incentiveCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(0x44, theme.Accent.R, theme.Accent.G, theme.Accent.B)),
            Background = new SolidColorBrush(ColorHelper.FromArgb(0x18, theme.Accent.R, theme.Accent.G, theme.Accent.B)),
            Padding = new Thickness(13, 10, 13, 10),
        };
        var incentiveGrid = new Grid { ColumnSpacing = 12 };
        incentiveGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        incentiveGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Preview the same animated rank awarded to the account, with its own motion policy.
        if (CreateRankBadge("star-scout", null, 15) is { } badge)
        {
            badge.VerticalAlignment = VerticalAlignment.Center;
            incentiveGrid.Children.Add(badge);
        }

        var incentiveTitleRow = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        incentiveTitleRow.Children.Add(new TextBlock
        {
            Text = _text.Get("scoutBadge"), TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(theme.Text),
            VerticalAlignment = VerticalAlignment.Center,
        });
        _welcomeScoutStats = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = new SolidColorBrush(theme.Muted),
        };
        incentiveTitleRow.Children.Add(_welcomeScoutStats);
        RefreshWelcomeScoutStats();
        Grid.SetColumn(incentiveTitleRow, 1);
        incentiveGrid.Children.Add(incentiveTitleRow);

        incentiveCard.Child = incentiveGrid;
        bodyStack.Children.Add(incentiveCard);
        bodyStack.Children.Add(LauncherDialog.Text(_text.Get("scoutLead"), theme with { Text = theme.Muted }));
        if (choice is not null)
            bodyStack.Children.Add(WelcomeChoiceCard(choice, theme));
        var details = new Expander
        {
            Header = _text.Get("welcomeScoutDetails"),
            Content = scopeStack,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Foreground = new SolidColorBrush(theme.Text),
            Background = new SolidColorBrush(theme.Surface),
            BorderBrush = new SolidColorBrush(theme.Line),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(details, "WelcomeScoutDetails");
        details.Expanding += (_, _) => PlayThemeSound("selected");
        details.Collapsed += (_, _) => PlayThemeSound("back");
        bodyStack.Children.Add(details);
        LauncherCornerStyle.Sweep(bodyStack, theme.Rounded);
        return bodyStack;

        static FrameworkElement MakeTelemetryRow(string glyph, string title, string detail,
            Windows.UI.Color accent, Windows.UI.Color text, Windows.UI.Color muted, string? sourceLabel = null)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(text),
            });
            stack.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 12,
                Foreground = new SolidColorBrush(muted),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            });
            if (sourceLabel is not null)
            {
                var source = new Microsoft.UI.Xaml.Documents.Hyperlink
                {
                    NavigateUri = new Uri("https://github.com/YunxiRamito/LauncherVI"),
                    Foreground = new SolidColorBrush(accent),
                };
                source.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = sourceLabel });
                var link = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
                link.Inlines.Add(source);
                stack.Children.Add(link);
            }
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
            return row;
        }
    }

    private void StarScoutConsentChanged(object? sender, bool accepted)
    {
        if (!_closed) _ = SetStarScoutChoiceAsync(accepted, initialPrompt: false);
    }

    private async Task SetStarScoutChoiceAsync(bool accepted, bool initialPrompt)
    {
        // A run spanning any change of consent is never uploaded, even after quick off/on.
        int epoch = Interlocked.Increment(ref _scoutEpoch);
        long uid = _account?.Uid ?? 0;
        while (!_closed && epoch == Volatile.Read(ref _scoutEpoch) && uid == (_account?.Uid ?? 0))
        {
            var saved = LauncherSettingsStore.CommitScoutChoice(accepted, initialPrompt, uid);
            PreferencesPane.SetStarScoutConsent(accepted && saved == ScoutChoiceSave.Saved);
            if (saved == ScoutChoiceSave.Saved)
            {
                await SyncStarScoutAsync();
                return;
            }

            // A failed local write must not hold up withdrawal or start a new grant.
            if (!accepted) _ = SyncStarScoutAsync();
            if (!await RetryScoutSaveAsync(accepted, saved)) return;
        }
    }

    private async Task<bool> RetryScoutSaveAsync(bool accepted, ScoutChoiceSave result)
    {
        string title = _text.Get("scoutTitle");
        string detail = accepted
            ? GameText("无法保存参与设置，未开启采集。请检查数据目录的写入权限后重试。",
                "無法儲存參與設定，未開啟收集。請檢查資料目錄的寫入權限後重試。",
                "Could not save your choice. Collection remains off. Check write access to the data folder and retry.",
                "設定を保存できず、収集を開始しませんでした。データフォルダーの書き込み権限を確認し、再試行してください。")
            : result == ScoutChoiceSave.WithdrawalMarkerOnly
                ? GameText("已停止采集并单独保存退出选择。设置文件写入失败，请重试。",
                    "已停止收集並單獨儲存退出選擇。設定檔寫入失敗，請重試。",
                    "Collection stopped and your opt-out was saved separately. Retry saving the settings file.",
                    "収集を停止し、参加の取り消しを個別に保存しました。設定ファイルの保存を再試行してください。")
                : GameText("本次运行已停止采集，但无法保存退出选择。重启后可能恢复采集，请在关闭前重试。",
                    "本次執行已停止收集，但無法儲存退出選擇。重新啟動後可能恢復收集，請在關閉前重試。",
                    "Collection stopped for this session. Your opt-out could not be saved and collection may resume on restart. Retry before closing.",
                    "今回は収集を停止しましたが、参加の取り消しを保存できません。再起動後に収集が再開される可能性があります。終了前に再試行してください。");
        if (Root.XamlRoot is { } root)
        {
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Text(detail, theme),
                primaryButtonText: _text.Get("welcomeThemeRetry"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            var choice = await LauncherDialog.TryShowSerializedAsync(dialog, "telemetry");
            if (choice.HasValue) return choice == ContentDialogResult.Primary;
        }
        if (!_closed) ShowLauncherNotice("scout.save", title, detail);
        return false;
    }

    // Ignore stale acknowledgments after a settings reload, sign-out or new choice.
    // Keep a successful remote acknowledgment in memory even when its local receipt fails.
    private bool CommitScoutSync(TelemetrySettings telemetry, int epoch, long uid, Action<TelemetrySettings> mutate)
    {
        if (_closed || epoch != Volatile.Read(ref _scoutEpoch) || uid != (_account?.Uid ?? 0)) return false;
        bool? saved = LauncherSettingsStore.WithCurrent<bool?>(settings =>
        {
            if (!ReferenceEquals(settings.Telemetry, telemetry)) return null;
            mutate(telemetry);
            return LauncherSettingsStore.Save(settings);
        });
        if (saved == false)
            ShowLauncherNotice("scout.save", _text.Get("scoutTitle"),
                GameText("无法保存同步状态，请检查数据目录的写入权限。",
                    "無法儲存同步狀態，請檢查資料目錄的寫入權限。",
                    "Could not save sync status. Check write access to the data folder.",
                    "同期状態を保存できません。データフォルダーの書き込み権限を確認してください。"));
        return saved == true;
    }

    private async Task SyncStarScoutAsync()
    {
        // Serialize login, startup and toggle requests. Re-read the latest desired state
        // after waiting. An obsolete grant response must never overwrite a newer refusal.
        await _scoutSync.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_closed) return;
            int epoch = Volatile.Read(ref _scoutEpoch);
            var telemetry = LauncherRuntime.Settings.Telemetry;
            bool accepted = telemetry.ConsentState == "accepted";
            long uid = _account?.Uid ?? 0;
            string? token = LauncherAccountClient.CurrentAccessToken;
            var action = ScoutConsentPlan.Resolve(accepted, telemetry.StarScoutChoicePending,
                telemetry.StarScoutSynced, telemetry.StarScoutSyncUid, uid);
            if (action != ScoutAccountAction.None && !string.IsNullOrWhiteSpace(token))
            {
                // Persist the account binding before issuing a grant, even after
                // a previous attempt failed to write the guest's target account.
                if (action == ScoutAccountAction.Grant &&
                    !CommitScoutSync(telemetry, epoch, uid, current => current.StarScoutSyncUid = uid))
                    return;
                // Existing installations only reconcile existing grants. Only a new explicit
                // choice may grant access, so an older device cannot restore a revoked badge.
                bool synced = await LauncherTelemetryClient.UpdateStarScoutConsentAsync(
                    accepted, token, syncOnly: action == ScoutAccountAction.Reconcile, _lifetime.Token).ConfigureAwait(true);
                if (_closed || epoch != Volatile.Read(ref _scoutEpoch) || uid != (_account?.Uid ?? 0)) return;
                if (synced)
                {
                    if (!CommitScoutSync(telemetry, epoch, uid, current =>
                    {
                        current.StarScoutSynced = accepted;
                        current.StarScoutChoicePending = false;
                        current.StarScoutSyncUid = uid;
                    })) return;
                    if (_account?.Uid == uid)
                    {
                        RefreshAccountPreferences(force: true);
                        UpdateAccountDisplay();
                    }
                }
            }

            if (!accepted || telemetry.StarScoutHardwareV2Sent || epoch != Volatile.Read(ref _scoutEpoch)
                || !ReferenceEquals(LauncherRuntime.Settings.Telemetry, telemetry)) return;
            var spec = LauncherBenchmarkCollector.GetHardwareSpec() with { ConsentVersion = telemetry.ConsentVersion };
            bool sent = await LauncherTelemetryClient.ReportHardwareAsync(spec, _lifetime.Token).ConfigureAwait(true);
            if (sent && !_closed && epoch == Volatile.Read(ref _scoutEpoch))
            {
                CommitScoutSync(telemetry, epoch, uid, current => current.StarScoutHardwareV2Sent = true);
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"consent sync skipped: {error.GetType().Name}");
        }
        finally
        {
            _scoutSync.Release();
        }
    }
}
