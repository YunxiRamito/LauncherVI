using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _telemetryDialogOpen;
    private int _starScoutCount;

    private void InitializeTelemetryUi()
    {
        var telemetry = LauncherRuntime.Settings.Telemetry;
        PreferencesPane.SetStarScoutConsent(string.Equals(telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase));
        PreferencesPane.StarScoutConsentChanged += StarScoutConsentChanged;
    }

    private async Task InitializeTelemetryConsentAsync()
    {
        if (_closed)
            return;

        // Fetch participant count quietly in background and update Settings → Account card.
        int count = await LauncherTelemetryClient.FetchStarScoutCountAsync(_lifetime.Token).ConfigureAwait(true);
        if (_closed)
            return;

        if (count >= 0)
        {
            _starScoutCount = count;
            PreferencesPane.SetStarScoutCount(count);
        }

        var settings = LauncherRuntime.Settings;
        if (string.Equals(settings.Telemetry.ConsentState, "unset", StringComparison.OrdinalIgnoreCase))
        {
            // Skip auto-popup during automated UI probes so scripted screenshots are not blocked.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")))
                return;

            await ShowTelemetryConsentDialogAsync().ConfigureAwait(true);
            return;
        }

        if (string.Equals(settings.Telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase) &&
            !settings.Telemetry.StarScoutSynced &&
            !string.IsNullOrWhiteSpace(LauncherAccountClient.CurrentAccessToken))
        {
            await SyncHardwareTelemetryAsync().ConfigureAwait(true);
        }
    }

    private async Task ShowTelemetryConsentDialogAsync()
    {
        if (_closed || _telemetryDialogOpen || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        var bodyStack = new StackPanel { Spacing = 12 };

        // 1. Concise intro line
        bodyStack.Children.Add(new TextBlock
        {
            Text = "为帮助社区建立更准确的硬件兼容与帧率数据库，Launcher VI 希望在您运行游戏时匿名采集以下非个人隐私数据：",
            FontSize = 13,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        });

        // 2. Structured WinUI 3 subtle info card: scope + privacy promise
        var scopeCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(theme.Line),
            Background = new SolidColorBrush(_palette.IsDark
                ? ColorHelper.FromArgb(0x12, 0xFF, 0xFF, 0xFF)
                : ColorHelper.FromArgb(0x0A, 0x00, 0x00, 0x00)),
            Padding = new Thickness(13, 11, 13, 11),
        };
        var scopeStack = new StackPanel { Spacing = 10 };

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE950", "硬件配置",
            "显卡（GPU、显存与驱动）、处理器（CPU）、内存（容量/代数/频率）与系统版本",
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE9D9", "运行性能与画质",
            "所选仓库/构建版本、渲染与输出分辨率、超分/光追/插帧状态、平均帧率与 1% Low 帧、显存与 GPU 负载、脱敏报错信息等",
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(theme.Line),
            Margin = new Thickness(0, 1, 0, 1),
        });

        var promiseGrid = new Grid { ColumnSpacing = 8 };
        promiseGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        promiseGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var shieldIcon = new FontIcon
        {
            Glyph = "\uEA18",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new SolidColorBrush(theme.Muted),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(shieldIcon, 0);
        promiseGrid.Children.Add(shieldIcon);

        var promiseText = new TextBlock
        {
            Text = "不采集任何个人文件、账号密码或隐私信息；仅在进入游戏并开始实际操作后才采样（自动跳过菜单与管线编译期），退出后静默上报，不影响游戏性能，随时可在「设置 → 账号」一键关闭。",
            FontSize = 12,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        Grid.SetColumn(promiseText, 1);
        promiseGrid.Children.Add(promiseText);
        scopeStack.Children.Add(promiseGrid);

        scopeCard.Child = scopeStack;
        bodyStack.Children.Add(scopeCard);

        // 3. Highlighted Star-Scout reward banner with native metallic badge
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

        if (CreateRankBadge("star-scout", null, 13) is { } starScoutBadge)
        {
            starScoutBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(starScoutBadge, 0);
            incentiveGrid.Children.Add(starScoutBadge);
        }

        var incentiveTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var incentiveTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        incentiveTitleRow.Children.Add(new TextBlock
        {
            Text = "星探激励 · 点亮专属身份头衔",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(theme.Text),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (_starScoutCount >= 0)
        {
            incentiveTitleRow.Children.Add(new TextBlock
            {
                Text = $"· 已有 {_starScoutCount:N0} 人加入",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(theme.Muted),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        incentiveTextStack.Children.Add(incentiveTitleRow);
        incentiveTextStack.Children.Add(new TextBlock
        {
            Text = "同意并绑定网站账号后，将自动点亮官网与弹幕的「星探」专属徽章。",
            FontSize = 12,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
        });
        Grid.SetColumn(incentiveTextStack, 1);
        incentiveGrid.Children.Add(incentiveTextStack);

        incentiveCard.Child = incentiveGrid;
        bodyStack.Children.Add(incentiveCard);

        static FrameworkElement MakeTelemetryRow(string glyph, string title, string detail,
            Windows.UI.Color accent, Windows.UI.Color text, Windows.UI.Color muted)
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
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
            return row;
        }

        var dialog = LauncherDialog.Create(
            xamlRoot,
            theme,
            "加入星探众测计划（隐私授权）",
            LauncherDialog.Scroll(bodyStack, maxHeight: 380),
            primaryButtonText: "同意并加入星探",
            closeButtonText: "暂不开启",
            defaultButton: ContentDialogButton.Primary);
        AttachDialogBackSound(dialog);

        _telemetryDialogOpen = true;
        try
        {
            var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "telemetry");
            if (shown is not { } result)
                return;
            var settings = LauncherRuntime.Settings;
            bool accepted = result == ContentDialogResult.Primary;
            settings.Telemetry.ConsentState = accepted ? "accepted" : "declined";
            settings.Telemetry.ConsentVersion = 2;
            if (!accepted)
                settings.Telemetry.StarScoutSynced = false;
            LauncherRuntime.Save();
            PreferencesPane.SetStarScoutConsent(accepted);

            if (accepted)
                _ = SyncHardwareTelemetryAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("telemetry", $"隐私授权弹窗未能打开：{error.Message}");
        }
        finally
        {
            _telemetryDialogOpen = false;
        }
    }

    private async void StarScoutConsentChanged(object? sender, bool accepted)
    {
        if (_closed)
            return;

        var settings = LauncherRuntime.Settings;
        settings.Telemetry.ConsentState = accepted ? "accepted" : "declined";
        settings.Telemetry.ConsentVersion = Math.Max(1, settings.Telemetry.ConsentVersion);
        if (!accepted)
            settings.Telemetry.StarScoutSynced = false;
        LauncherRuntime.Save();

        if (accepted)
        {
            await SyncHardwareTelemetryAsync().ConfigureAwait(true);
            return;
        }

        string? token = LauncherAccountClient.CurrentAccessToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            await LauncherTelemetryClient.UpdateStarScoutConsentAsync(false, token, _lifetime.Token).ConfigureAwait(true);
            if (!_closed)
            {
                RefreshAccountPreferences(force: true);
                UpdateAccountDisplay();
            }
        }
    }

    private async Task SyncHardwareTelemetryAsync()
    {
        if (_closed)
            return;

        var spec = LauncherBenchmarkCollector.GetHardwareSpec();
        string? token = LauncherAccountClient.CurrentAccessToken;
        bool starScoutGranted = await LauncherTelemetryClient
            .ReportHardwareAsync(spec, token, _lifetime.Token)
            .ConfigureAwait(true);

        if (_closed)
            return;

        if (starScoutGranted)
        {
            var settings = LauncherRuntime.Settings;
            settings.Telemetry.StarScoutSynced = true;
            LauncherRuntime.Save();
            RefreshAccountPreferences(force: true);
            UpdateAccountDisplay();
        }
    }
}
