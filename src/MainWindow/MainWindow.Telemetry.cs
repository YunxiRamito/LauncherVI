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
    private readonly ScoutSyncReceipt _scoutReceipt = new();
    private CancellationTokenSource? _activeScoutGrant;

    private void InitializeTelemetryUi()
    {
        Closed += (_, _) => LauncherSettingsStore.RetryScoutWithdrawal();
        if (LauncherSettingsStore.RetryScoutWithdrawal() != ScoutChoiceSave.Saved)
            _ = RetryScoutWithdrawalAsync(Volatile.Read(ref _scoutEpoch));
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
        _activeScoutGrant?.Cancel();
        bool retry = false;
        while (!_closed && epoch == Volatile.Read(ref _scoutEpoch) && uid == (_account?.Uid ?? 0))
        {
            var result = retry && !accepted
                ? LauncherSettingsStore.RetryScoutWithdrawal()
                : LauncherSettingsStore.CommitScoutChoice(accepted, initialPrompt, uid);
            PreferencesPane.SetStarScoutConsent(LauncherRuntime.Settings.Telemetry.ConsentState == "accepted");
            if (result == ScoutChoiceSave.Saved)
            {
                await SyncStarScoutAsync();
                return;
            }

            // Do not wait for local write access before sending an account withdrawal.
            if (!accepted && !retry) _ = SyncStarScoutAsync();
            string message = accepted
                ? GameText("未能保存授权，尚未开始采集。", "未能儲存授權，尚未開始收集。",
                    "Consent could not be saved. Collection has not started.",
                    "同意を保存できなかったため、収集を開始していません。")
                : result == ScoutChoiceSave.MarkerOnly
                    ? GameText("已停止采集，撤回决定已单独保存。请重试写入设置文件。",
                        "已停止收集，撤回決定已另行儲存。請重試寫入設定檔。",
                        "Collection stopped. Your opt-out was saved separately. Retry saving the settings file.",
                        "収集を停止し、撤回の選択を別途保存しました。設定ファイルへの保存を再試行してください。")
                    : GameText("本次运行已停采。数据目录无法写入，重启后可能恢复采集。请在关闭前恢复写入权限并重试。",
                        "本次執行已停止收集。資料夾無法寫入，重新啟動後可能恢復收集。請在關閉前恢復寫入權限並重試。",
                        "Collection stopped for this session and may resume on restart. Restore write access to the data folder and retry before closing.",
                        "今回は収集を停止しましたが、再起動後に再開する可能性があります。終了前にデータフォルダーの書き込み権限を戻し、再試行してください。");
            if (!retry) _ = RetryScoutWithdrawalAsync(epoch);
            retry = true;
            if (Root.XamlRoot is not { } root)
            {
                ShowLauncherNotice("scout.save", _text.Get("scoutTitle"), message);
                return;
            }
            var theme = LauncherDialogTheme.FromPalette(_palette,
                _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(root, theme, _text.Get("scoutTitle"),
                LauncherDialog.Text(message, theme), primaryButtonText: _text.Get("themeStoreRetry"),
                closeButtonText: _text.Get("close"));
            var choice = await LauncherDialog.TryShowSerializedAsync(dialog, "telemetry");
            if (choice is null && !_closed) ShowLauncherNotice("scout.save", _text.Get("scoutTitle"), message);
            if (choice != ContentDialogResult.Primary) return;
        }
    }

    private async Task RetryScoutWithdrawalAsync(int epoch)
    {
        try
        {
            for (int seconds = 5; !_closed && epoch == Volatile.Read(ref _scoutEpoch); seconds = Math.Min(60, seconds * 2))
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), _lifetime.Token);
                if (_closed || epoch != Volatile.Read(ref _scoutEpoch)) return;
                if (LauncherSettingsStore.RetryScoutWithdrawal() != ScoutChoiceSave.Saved) continue;
                if (LauncherRuntime.Settings.Telemetry.ConsentState == "declined") await SyncStarScoutAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (_closed) { }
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
            long uid = _account?.Uid ?? 0;
            if (!_scoutReceipt.Retry(LauncherRuntime.Settings.Telemetry, uid))
            {
                ScoutSyncSaveFailed();
                return;
            }
            var telemetry = LauncherRuntime.Settings.Telemetry;
            bool accepted = telemetry.ConsentState == "accepted";
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            if (accepted) _activeScoutGrant = request;
            bool StillCurrent() => !_closed && epoch == Volatile.Read(ref _scoutEpoch)
                && uid == (_account?.Uid ?? 0) && ReferenceEquals(telemetry, LauncherRuntime.Settings.Telemetry);
            string? token = LauncherAccountClient.CurrentAccessToken;
            var action = ScoutConsentPlan.Resolve(accepted, telemetry.StarScoutChoicePending,
                telemetry.StarScoutSynced, telemetry.StarScoutSyncUid, uid);
            if (action != ScoutAccountAction.None && !string.IsNullOrWhiteSpace(token))
            {
                if (action == ScoutAccountAction.Grant && telemetry.StarScoutSyncUid == 0)
                {
                    if (!LauncherSettingsChanges.EditScoutSync(telemetry, t => t.StarScoutSyncUid = uid))
                    {
                        ScoutSyncSaveFailed();
                        return;
                    }
                    telemetry = LauncherRuntime.Settings.Telemetry;
                }
                // Existing installations only reconcile existing grants. Only a new explicit
                // choice may grant access, so an older device cannot restore a revoked badge.
                if (!StillCurrent()) return;
                bool synced = await LauncherTelemetryClient.UpdateStarScoutConsentAsync(
                    accepted, token, syncOnly: action == ScoutAccountAction.Reconcile, request.Token).ConfigureAwait(true);
                if (!StillCurrent()) return;
                if (synced)
                {
                    if (!_scoutReceipt.Record(telemetry, uid, t =>
                    {
                        t.StarScoutSynced = accepted;
                        t.StarScoutChoicePending = false;
                        t.StarScoutSyncUid = uid;
                    }))
                    {
                        ScoutSyncSaveFailed();
                        return;
                    }
                    telemetry = LauncherRuntime.Settings.Telemetry;
                    if (_account?.Uid == uid)
                    {
                        RefreshAccountPreferences(force: true);
                        UpdateAccountDisplay();
                    }
                }
            }

            if (!accepted || telemetry.StarScoutHardwareV2Sent || !StillCurrent() || telemetry.ConsentState != "accepted") return;
            var spec = LauncherBenchmarkCollector.GetHardwareSpec() with { ConsentVersion = telemetry.ConsentVersion };
            if (!StillCurrent()) return;
            bool sent = await LauncherTelemetryClient.ReportHardwareAsync(spec, request.Token).ConfigureAwait(true);
            if (sent && StillCurrent())
            {
                if (!_scoutReceipt.Record(telemetry, uid, t => t.StarScoutHardwareV2Sent = true))
                    ScoutSyncSaveFailed();
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"consent sync skipped: {error.GetType().Name}");
        }
        finally
        {
            _activeScoutGrant = null;
            _scoutSync.Release();
        }
    }

    private void ScoutSyncSaveFailed() =>
        ShowLauncherNotice("scout.save", _text.Get("scoutTitle"),
            string.Format(_text.Get("portProfileSaveFailedFormat"), "settings.json"));
}
