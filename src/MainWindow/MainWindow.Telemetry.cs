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
    private readonly ScoutConsentSession _scout;

    private void InitializeTelemetryUi()
    {
        _scout.Initialize();
        var telemetry = _settingsSession.Current.Telemetry;
        PreferencesPane.SetStarScoutConsent(string.Equals(telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase));
        PreferencesPane.StarScoutConsentChanged += StarScoutConsentChanged;
        _modules.Account.OnClose("scout.consent.detach", () => PreferencesPane.StarScoutConsentChanged -= StarScoutConsentChanged);
        PreferencesPane.StarScoutAdviceRequested += Advice;
        _modules.Account.OnClose("scout.advice.detach", () => PreferencesPane.StarScoutAdviceRequested -= Advice);
        void Advice(object? sender, EventArgs args) => _ = _modules.Account.RunAsync("scout.advice", async () =>
        {
            string? selected = SelectedRepository;
            string? repo = selected is { Length: > 0 } && selected != CustomRepositoryId
                ? ActiveRepositoryCatalog?.Find(selected)?.Repo : null;
            if (await _scout.AdviceAsync(repo) is { } url && !_closed && !_modules.Account.Token.IsCancellationRequested && selected == SelectedRepository)
                SettingsPane.OpenExternalUrl(url);
        });
    }

    private async Task InitializeTelemetryConsentAsync()
    {
        if (_closed)
            return;

        _ = _modules.Account.RunAsync("scout-count", () => RefreshStarScoutCountAsync());
        if (WelcomeHost.Visibility == Visibility.Visible)
        {
            try { await ShowWelcomeAsync(); }
            finally { _welcomeScoutStats = null; }
        }
        // A theme-only upgrade must continue normal syncing without changing the existing choice.
        if (!_closed && !WelcomeShowScout && _settingsSession.Current.Telemetry.ConsentState != "unset")
            _ = _modules.Account.RunAsync("scout-sync", () => _scout.SyncAsync());
    }

    private async Task RefreshStarScoutCountAsync()
    {
        if (await _scout.ReadTotalsAsync() is not { } totals || _closed) return;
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
        if (!_closed) _ = _modules.Account.RunAsync("scout.choice", () => _scout.ChooseAsync(accepted, initialPrompt: false));
    }

    private async Task<bool> AskScoutRetryAsync(bool accepted, ScoutChoiceSave result, Func<bool> current)
    {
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
        if (Root.XamlRoot is not { } root)
        {
            ShowLauncherNotice("scout.save", _text.Get("scoutTitle"), message);
            return false;
        }
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(root, theme, _text.Get("scoutTitle"),
            LauncherDialog.Text(message, theme), primaryButtonText: _text.Get("themeStoreRetry"),
            closeButtonText: _text.Get("close"));
        var choice = await LauncherDialog.TryShowSerializedAsync(dialog, "telemetry", current, _modules.Account.Token);
        if (choice is null && current()) ShowLauncherNotice("scout.save", _text.Get("scoutTitle"), message);
        return choice == ContentDialogResult.Primary;
    }

    private void ScoutSyncSaveFailed() =>
        ShowLauncherNotice("scout.save", _text.Get("scoutTitle"),
            string.Format(_text.Get("portProfileSaveFailedFormat"), "settings.json"));
}
