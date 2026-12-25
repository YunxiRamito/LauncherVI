using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置页 →「仓库」完整健康检查界面交互（只读诊断，不执行任何自动修复或文件写入）。
/// 支持当前选中仓库完整检查与无仓库场景的运行环境检查，保留原有逐版本简查不受影响。
/// </summary>
public sealed partial class RepositoryManagePane
{
    private readonly HealthCheckRunTracker _healthTracker = new();
    private Storyboard? _healthResultsStoryboard;
    private bool _reduceMotion;

    /// <summary>固定引擎入口（测试可替换，生产默认直调 <see cref="LauncherHealthCheck.RunAsync"/>）。</summary>
    internal Func<LauncherSettings, RepositoryCatalog?, string, CancellationToken, Task<IReadOnlyList<LauncherHealthItem>>> HealthCheckRunner { get; set; }
        = LauncherHealthCheck.RunAsync;

    private void ApplyHealthLocalization()
    {
        HealthCheckHeading.Text = _loc("healthCheckHeading");
        HealthCheckSubtitle.Text = _loc("healthCheckSubtitle");
        EmptyHealthHeading.Text = _loc("healthCheckEnvHeading");
        EmptyHealthSubtitle.Text = _loc("healthCheckEnvSubtitle");

        HealthCheckCancelButtonText.Text = _loc("healthCheckCancel");
        AutomationProperties.SetName(HealthCheckCancelButton, _loc("healthCheckCancel"));
        ToolTipService.SetToolTip(HealthCheckCancelButton, _loc("healthCheckCancel"));

        EmptyHealthCheckCancelButtonText.Text = _loc("healthCheckCancel");
        AutomationProperties.SetName(EmptyHealthCheckCancelButton, _loc("healthCheckCancel"));
        ToolTipService.SetToolTip(EmptyHealthCheckCancelButton, _loc("healthCheckCancel"));

        AutomationProperties.SetHelpText(HealthCheckRunButton, _loc("healthCheckSubtitle"));
        AutomationProperties.SetHelpText(EmptyHealthCheckButton, _loc("healthCheckEnvSubtitle"));

        RenderHealthCheckUi(animate: false);
    }

    private void ApplyHealthPalette(bool isDark, bool highContrast, Color surfaceColor)
    {
        Color mutedColor = LauncherDialogTheme.ColorOf(_mutedBrush, Color.FromArgb(0xFF, 0xBC, 0xA6, 0xB6));
        Color passColor = ResolveSemanticColor("SystemFillColorSuccessBrush",
            isDark ? Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F) : Color.FromArgb(0xFF, 0x0F, 0x7B, 0x0F));
        Color warnColor = ResolveSemanticColor("SystemFillColorCautionBrush",
            isDark ? Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00) : Color.FromArgb(0xFF, 0x9D, 0x5D, 0x00));
        Color errorColor = ResolveDangerColor(isDark, highContrast);
        Color unknownColor = mutedColor;

        double tint = isDark ? 0.16 : 0.10;
        Color passBg = highContrast ? surfaceColor : LauncherPalette.Mix(surfaceColor, passColor, tint);
        Color warnBg = highContrast ? surfaceColor : LauncherPalette.Mix(surfaceColor, warnColor, tint);
        Color errorBg = highContrast ? surfaceColor : LauncherPalette.Mix(surfaceColor, errorColor, tint);
        Color unknownBg = surfaceColor;

        SetResourceColor("RepoHealthPassBrush", passColor);
        SetResourceColor("RepoHealthPassBgBrush", passBg);
        SetResourceColor("RepoHealthWarnBrush", warnColor);
        SetResourceColor("RepoHealthWarnBgBrush", warnBg);
        SetResourceColor("RepoHealthErrorBrush", errorColor);
        SetResourceColor("RepoHealthErrorBgBrush", errorBg);
        SetResourceColor("RepoHealthUnknownBrush", unknownColor);
        SetResourceColor("RepoHealthUnknownBgBrush", unknownBg);

        if (_ready)
            RenderHealthCheckUi(animate: false);
    }

    private static Color ResolveSemanticColor(string resourceKey, Color fallback) =>
        LookupBrush(resourceKey) is SolidColorBrush brush ? brush.Color : fallback;

    private HealthCheckScope ComputeCurrentHealthScope(LocalRepository? repository) =>
        repository is null
            ? HealthCheckScope.ForEnvironment()
            : HealthCheckScope.ForRepository(repository.Repo, repository.CurrentVersion);

    private void SyncHealthScope(LocalRepository? repository)
    {
        var nextScope = ComputeCurrentHealthScope(repository);
        bool searching = (SearchBox.Text?.Trim().Length ?? 0) > 0;
        if (_busy || (repository is null && searching))
            _healthTracker.Deactivate();
        else
            _healthTracker.SyncScope(nextScope);

        RenderHealthCheckUi(animate: false);
    }

    private void DeactivateHealthCheck()
    {
        _healthResultsStoryboard?.Stop();
        _healthResultsStoryboard = null;
        _healthTracker.Deactivate();
        if (_ready)
            RenderHealthCheckUi(animate: false);
    }

    private async void HealthCheckRun_Click(object sender, RoutedEventArgs args)
    {
        if (_busy)
        {
            Notice(_loc("healthCheckUnavailableBusy"));
            return;
        }
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        if (repository is null)
            return;
        await RunHealthCheckAsync(HealthCheckScope.ForRepository(repository.Repo, repository.CurrentVersion));
    }

    private async void EmptyHealthCheckRun_Click(object sender, RoutedEventArgs args)
    {
        if (_busy)
        {
            Notice(_loc("healthCheckUnavailableBusy"));
            return;
        }
        if (_repositories.Count > 0)
            return;
        await RunHealthCheckAsync(HealthCheckScope.ForEnvironment());
    }

    private void HealthCheckCancel_Click(object sender, RoutedEventArgs args)
    {
        bool emptyMode = _healthTracker.Scope.IsEnvironmentOnly;
        if (!_healthTracker.CancelByUser())
            return;

        RenderHealthCheckUi(animate: false);
        RestoreHealthRunFocus(emptyMode);
    }

    private async Task RunHealthCheckAsync(HealthCheckScope scope)
    {
        if (!_ready || _busy || !IsLoaded || Visibility != Visibility.Visible)
            return;

        bool wasCancelFocused = ReferenceEquals(FocusedElement(), scope.IsEnvironmentOnly ? EmptyHealthCheckCancelButton : HealthCheckCancelButton);
        var (generation, token) = _healthTracker.BeginRun(scope);
        RenderHealthCheckUi(animate: false);

        var runButton = scope.IsEnvironmentOnly ? EmptyHealthCheckButton : HealthCheckRunButton;
        var cancelButton = scope.IsEnvironmentOnly ? EmptyHealthCheckCancelButton : HealthCheckCancelButton;
        if (ReferenceEquals(FocusedElement(), runButton) && cancelButton.Visibility == Visibility.Visible && cancelButton.IsEnabled)
            cancelButton.Focus(FocusState.Keyboard);

        var settings = LauncherRuntime.Settings;
        var catalog = LauncherRuntime.RepositoryCatalog ?? _catalog;

        try
        {
            var items = await HealthCheckRunner(settings, catalog, scope.Repo, token).ConfigureAwait(true);
            if (!IsLoaded || Visibility != Visibility.Visible || _busy)
                return;
            var liveScope = ComputeCurrentHealthScope(_repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo)));
            if (!_healthTracker.TryComplete(generation, liveScope, token, items, DateTimeOffset.Now))
                return;

            RenderHealthCheckUi(animate: true);
            if (wasCancelFocused || ReferenceEquals(FocusedElement(), cancelButton))
                RestoreHealthRunFocus(scope.IsEnvironmentOnly);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 用户主动取消、换仓/换版本或关页中止；状态已由追踪器收口，不覆盖界面。
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or OperationCanceledException
            or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("health", $"Health check failed ({error.GetType().Name})");
            if (!IsLoaded || Visibility != Visibility.Visible || _busy)
                return;
            var liveScope = ComputeCurrentHealthScope(_repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo)));
            if (!_healthTracker.TryFail(generation, liveScope, token))
                return;

            RenderHealthCheckUi(animate: false);
            if (ReferenceEquals(FocusedElement(), cancelButton))
                RestoreHealthRunFocus(scope.IsEnvironmentOnly);
        }
    }

    private void RestoreHealthRunFocus(bool emptyMode)
    {
        var target = emptyMode ? EmptyHealthCheckButton : HealthCheckRunButton;
        if (target.Visibility == Visibility.Visible && target.IsEnabled)
        {
            if (!target.Focus(FocusState.Keyboard))
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () =>
                    {
                        if (target.Visibility == Visibility.Visible && target.IsEnabled)
                            target.Focus(FocusState.Keyboard);
                    });
        }
    }

    private void RenderHealthCheckUi(bool animate)
    {
        if (!_ready)
            return;

        bool detailVisible = DetailCard.Visibility == Visibility.Visible;
        bool searching = (SearchBox.Text?.Trim().Length ?? 0) > 0;
        bool showEmptyEntry = !detailVisible && _repositories.Count == 0 && !searching;
        bool running = _healthTracker.IsRunning;
        bool hasOutcome = _healthTracker.State is HealthCheckRunState.Completed
            or HealthCheckRunState.Cancelled or HealthCheckRunState.Failed;

        // 1) 右侧仓库详情里的完整健康检查区
        if (detailVisible)
        {
            bool activeInDetail = !_healthTracker.Scope.IsEnvironmentOnly;
            bool detailRunning = activeInDetail && running;
            bool detailHasOutcome = activeInDetail && hasOutcome;

            string runLabel = detailRunning
                ? _loc("healthCheckRunningShort")
                : detailHasOutcome ? _loc("healthCheckRerun") : _loc("healthCheckRun");
            HealthCheckRunButtonText.Text = runLabel;
            HealthCheckRunButton.IsEnabled = !_busy && !detailRunning;
            AutomationProperties.SetName(HealthCheckRunButton, runLabel);
            ToolTipService.SetToolTip(HealthCheckRunButton, _loc("healthCheckSubtitle"));

            HealthCheckCancelButton.Visibility = detailRunning ? Visibility.Visible : Visibility.Collapsed;
            HealthCheckCancelButton.IsEnabled = detailRunning;

            RenderHealthBody(
                isActiveScope: activeInDetail,
                isEnvironmentOnly: false,
                progressPanel: HealthCheckProgressPanel,
                progressText: HealthCheckProgressText,
                progressBar: HealthCheckProgressBar,
                summaryBanner: HealthCheckSummaryBanner,
                summaryIcon: HealthCheckSummaryIcon,
                summaryText: HealthCheckSummaryText,
                summaryMetaText: HealthCheckSummaryMetaText,
                guidanceText: HealthCheckGuidanceText,
                resultsHost: HealthCheckResultsHost,
                resultsMotion: HealthResultsMotion,
                animate: animate);
        }
        else
        {
            HealthCheckProgressBar.IsIndeterminate = false;
            HealthCheckProgressPanel.Visibility = Visibility.Collapsed;
            HealthCheckSummaryBanner.Visibility = Visibility.Collapsed;
            HealthCheckResultsHost.Children.Clear();
            HealthCheckResultsHost.Visibility = Visibility.Collapsed;
            HealthCheckCancelButton.Visibility = Visibility.Collapsed;
        }

        // 2) 无仓库空状态里的运行环境检查入口
        if (showEmptyEntry)
        {
            bool activeInEmpty = _healthTracker.Scope.IsEnvironmentOnly;
            bool emptyRunning = activeInEmpty && running;
            bool emptyHasOutcome = activeInEmpty && hasOutcome;

            string envRunLabel = emptyRunning
                ? _loc("healthCheckRunningShort")
                : emptyHasOutcome ? _loc("healthCheckRerun") : _loc("healthCheckEnvRun");
            EmptyHealthCheckButton.Visibility = Visibility.Visible;
            EmptyHealthCheckButton.IsEnabled = !_busy && !emptyRunning;
            EmptyHealthCheckButtonText.Text = envRunLabel;
            AutomationProperties.SetName(EmptyHealthCheckButton, envRunLabel);
            ToolTipService.SetToolTip(EmptyHealthCheckButton, _loc("healthCheckEnvSubtitle"));

            EmptyHealthCheckCancelButton.Visibility = emptyRunning ? Visibility.Visible : Visibility.Collapsed;
            EmptyHealthCheckCancelButton.IsEnabled = emptyRunning;

            bool showEmptyCard = emptyRunning || emptyHasOutcome;
            EmptyHealthCard.Visibility = showEmptyCard ? Visibility.Visible : Visibility.Collapsed;
            if (showEmptyCard)
            {
                RenderHealthBody(
                    isActiveScope: activeInEmpty,
                    isEnvironmentOnly: true,
                    progressPanel: EmptyHealthProgressPanel,
                    progressText: EmptyHealthProgressText,
                    progressBar: EmptyHealthProgressBar,
                    summaryBanner: EmptyHealthSummaryBanner,
                    summaryIcon: EmptyHealthSummaryIcon,
                    summaryText: EmptyHealthSummaryText,
                    summaryMetaText: EmptyHealthSummaryMetaText,
                    guidanceText: EmptyHealthGuidanceText,
                    resultsHost: EmptyHealthResultsHost,
                    resultsMotion: EmptyHealthResultsMotion,
                    animate: animate);
            }
            else
            {
                EmptyHealthProgressBar.IsIndeterminate = false;
                EmptyHealthResultsHost.Children.Clear();
            }
        }
        else
        {
            EmptyHealthCheckButton.Visibility = Visibility.Collapsed;
            EmptyHealthCheckCancelButton.Visibility = Visibility.Collapsed;
            EmptyHealthCard.Visibility = Visibility.Collapsed;
            EmptyHealthProgressBar.IsIndeterminate = false;
            EmptyHealthResultsHost.Children.Clear();
        }
    }

    private void RenderHealthBody(
        bool isActiveScope,
        bool isEnvironmentOnly,
        StackPanel progressPanel,
        TextBlock progressText,
        ProgressBar progressBar,
        Border summaryBanner,
        FontIcon summaryIcon,
        TextBlock summaryText,
        TextBlock summaryMetaText,
        TextBlock guidanceText,
        StackPanel resultsHost,
        TranslateTransform resultsMotion,
        bool animate)
    {
        if (!isActiveScope || _healthTracker.State == HealthCheckRunState.Idle)
        {
            progressBar.IsIndeterminate = false;
            progressPanel.Visibility = Visibility.Collapsed;
            summaryBanner.Visibility = Visibility.Collapsed;
            resultsHost.Children.Clear();
            resultsHost.Visibility = Visibility.Collapsed;
            return;
        }

        if (_healthTracker.State == HealthCheckRunState.Running)
        {
            progressText.Text = _loc(isEnvironmentOnly ? "healthCheckEnvRunning" : "healthCheckRunning");
            progressPanel.Visibility = Visibility.Visible;
            progressBar.IsIndeterminate = true;
            summaryBanner.Visibility = Visibility.Collapsed;
            resultsHost.Children.Clear();
            resultsHost.Visibility = Visibility.Collapsed;
            return;
        }

        progressBar.IsIndeterminate = false;
        progressPanel.Visibility = Visibility.Collapsed;

        if (_healthTracker.State == HealthCheckRunState.Cancelled)
        {
            ApplyHealthBannerTone(summaryBanner, summaryIcon, LauncherHealthLevel.Unknown);
            summaryText.Text = _loc("healthCheckCancelled");
            summaryMetaText.Text = string.Empty;
            summaryMetaText.Visibility = Visibility.Collapsed;
            guidanceText.Text = string.Empty;
            guidanceText.Visibility = Visibility.Collapsed;
            summaryBanner.Visibility = Visibility.Visible;
            resultsHost.Children.Clear();
            resultsHost.Visibility = Visibility.Collapsed;
            return;
        }

        if (_healthTracker.State == HealthCheckRunState.Failed)
        {
            ApplyHealthBannerTone(summaryBanner, summaryIcon, LauncherHealthLevel.Error);
            summaryText.Text = _loc("healthCheckFailed");
            summaryMetaText.Text = string.Empty;
            summaryMetaText.Visibility = Visibility.Collapsed;
            guidanceText.Text = string.Empty;
            guidanceText.Visibility = Visibility.Collapsed;
            summaryBanner.Visibility = Visibility.Visible;
            resultsHost.Children.Clear();
            resultsHost.Visibility = Visibility.Collapsed;
            return;
        }

        var summary = RepositoryHealthCheckModel.BuildSummary(_healthTracker.Items, _loc, _launcherText?.Language ?? "zh-CN");
        ApplyHealthBannerTone(summaryBanner, summaryIcon, summary.OverallLevel);
        summaryText.Text = string.Format(
            CultureInfo.CurrentCulture,
            _loc("healthCheckSummaryFormat"),
            summary.PassCount,
            summary.WarningCount,
            summary.ErrorCount,
            summary.UnknownCount);

        var metaParts = new List<string>(2);
        if (isEnvironmentOnly)
        {
            metaParts.Add(_loc("healthCheckScopeEnv"));
        }
        else if (_healthTracker.Scope.Repo.Length > 0)
        {
            string repoTitle = _repositories.FirstOrDefault(r => Same(r.Repo, _healthTracker.Scope.Repo))?.Title
                ?? _healthTracker.Scope.Repo;
            metaParts.Add(string.Format(CultureInfo.CurrentCulture, _loc("healthCheckScopeRepoFormat"), repoTitle));
        }
        if (_healthTracker.CompletedAt is { } completedAt)
        {
            metaParts.Add(string.Format(
                CultureInfo.CurrentCulture,
                _loc("healthCheckTimeFormat"),
                completedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)));
        }
        summaryMetaText.Text = string.Join(" · ", metaParts);
        summaryMetaText.Visibility = metaParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        guidanceText.Text = _loc(summary.AdviceLocKey);
        guidanceText.Visibility = Visibility.Visible;
        summaryBanner.Visibility = Visibility.Visible;

        resultsHost.Children.Clear();
        foreach (var group in summary.Groups)
            resultsHost.Children.Add(BuildHealthAreaCard(group));

        bool hasGroups = resultsHost.Children.Count > 0;
        resultsHost.Visibility = hasGroups ? Visibility.Visible : Visibility.Collapsed;
        if (hasGroups)
        {
            LauncherCornerStyle.Sweep(resultsHost, _rounded);
            AnimateHealthResults(resultsHost, resultsMotion, animate);
        }
    }

    private Border BuildHealthAreaCard(HealthCheckAreaGroup group)
    {
        var cardBrush = (Brush)Resources["RepoCardBrush"];
        var lineBrush = (Brush)Resources["RepoLineBrush"];
        var textBrush = (Brush)Resources["RepoTextBrush"];
        var mutedBrush = (Brush)Resources["RepoMutedBrush"];

        var card = new Border
        {
            Background = cardBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
        };
        string areaLabel = _loc(group.AreaLocKey);
        AutomationProperties.SetAutomationId(card, $"RepositoryManageHealthArea_{group.AreaKey}");
        AutomationProperties.SetName(card, $"{areaLabel} · {_loc(RepositoryHealthCheckModel.LevelLocKey(group.WorstLevel))}");

        var body = new StackPanel { Spacing = 8 };

        // 分区标题行：图标 + 分区名 + 项数 + 本分区最严重等级徽标
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var areaIcon = new FontIcon
        {
            Glyph = HealthAreaGlyph(group.AreaKey),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = HealthLevelBrush(group.WorstLevel),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(areaIcon);

        var titleText = new TextBlock
        {
            Text = areaLabel,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetHeadingLevel(titleText, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level4);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var countText = new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _loc("healthCheckAreaCountFormat"), group.Items.Count),
            FontSize = 11,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(countText, 2);
        header.Children.Add(countText);

        var areaBadge = CreateHealthLevelPill(group.WorstLevel);
        Grid.SetColumn(areaBadge, 3);
        header.Children.Add(areaBadge);

        body.Children.Add(header);

        // 分区条目清单
        var itemsPanel = new StackPanel { Spacing = 6 };
        for (int index = 0; index < group.Items.Count; index++)
        {
            var item = group.Items[index];
            itemsPanel.Children.Add(BuildHealthItemRow(areaLabel, item, index, textBrush, mutedBrush, lineBrush));
        }
        body.Children.Add(itemsPanel);

        card.Child = body;
        return card;
    }

    private Border BuildHealthItemRow(
        string areaLabel,
        HealthCheckResolvedItem item,
        int index,
        Brush textBrush,
        Brush mutedBrush,
        Brush lineBrush)
    {
        var rowBorder = new Border
        {
            Background = (Brush)Resources["RepoSurfaceBrush"],
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7),
        };
        string levelLabel = _loc(item.LevelLocKey);
        AutomationProperties.SetAutomationId(rowBorder, $"RepositoryManageHealthItem_{item.AreaKey}_{index}");
        AutomationProperties.SetName(rowBorder, $"{areaLabel} · {levelLabel} · {item.Message}");

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pill = CreateHealthLevelPill(item.Level);
        pill.VerticalAlignment = VerticalAlignment.Top;
        pill.Margin = new Thickness(0, 1, 0, 0);
        grid.Children.Add(pill);

        var textStack = new StackPanel { Spacing = 3 };
        Grid.SetColumn(textStack, 1);

        textStack.Children.Add(new TextBlock
        {
            Text = item.Message,
            FontSize = 12,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(item.Advice))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = item.Advice,
                FontSize = 11.5,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (item.ActionKind != HealthCheckActionKind.None && item.ActionLocKey is { Length: > 0 } actionKey)
        {
            string actionLabel = ResolveHealthActionLabel(actionKey);
            var actionButton = new Button
            {
                Content = actionLabel,
                MinHeight = 28,
                MinWidth = 0,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 3, 0, 0),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(_rounded ? 5 : 0),
                BorderThickness = new Thickness(1),
                BorderBrush = lineBrush,
                Background = (Brush)Resources["RepoAccentSoftBrush"],
                Foreground = (Brush)Resources["RepoOnAccentSoftBrush"],
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            AutomationProperties.SetAutomationId(actionButton, $"RepositoryManageHealthAction_{item.AreaKey}_{index}");
            AutomationProperties.SetName(actionButton, $"{item.Message} · {actionLabel}");
            actionButton.Click += (_, _) => ExecuteHealthAction(item.ActionKind);
            textStack.Children.Add(actionButton);
        }

        grid.Children.Add(textStack);
        rowBorder.Child = grid;
        return rowBorder;
    }

    private string ResolveHealthActionLabel(string key)
    {
        string value = _loc(key);
        if (!string.Equals(value, key, StringComparison.Ordinal))
            return value;
        string lang = _launcherText?.Language ?? "zh-CN";
        return key switch
        {
            "healthActionOpenGameDirSettings" => lang switch { "zh-Hant" => "前往目錄與儲存", "en" => "Open Storage & paths", "ja" => "ストレージとパスを開く", _ => "前往目录与存储" },
            "healthActionOpenGameFolder" => lang switch { "zh-Hant" => "開啟遊戲目錄", "en" => "Open game folder", "ja" => "ゲームフォルダーを開く", _ => "打开游戏目录" },
            "healthActionOpenPortFolder" => lang switch { "zh-Hant" => "開啟端口目錄", "en" => "Open port folder", "ja" => "ポートフォルダーを開く", _ => "打开端口目录" },
            "healthActionOpenRepositoryPicker" => lang switch { "zh-Hant" => "前往重新部署 / 補齊", "en" => "Redeploy or repair", "ja" => "再展開・修復へ", _ => "前往重新部署 / 补齐" },
            "healthActionOpenStorage" => lang switch { "zh-Hant" => "前往清理儲存空間", "en" => "Clean up storage", "ja" => "ストレージを整理", _ => "前往清理存储空间" },
            _ => key,
        };
    }

    private void ExecuteHealthAction(HealthCheckActionKind kind)
    {
        switch (kind)
        {
            case HealthCheckActionKind.OpenGameDirSettings:
                GameDirectorySettingsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case HealthCheckActionKind.OpenGameDirFolder:
                string gameDir = LauncherRuntime.Settings.GameDir;
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                    LauncherPaths.RevealInExplorer(gameDir);
                else
                    GameDirectorySettingsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case HealthCheckActionKind.OpenPortDirFolder:
                var repo = _repositories.FirstOrDefault(r => Same(r.Repo, _focusRepo));
                if (repo is not null && !string.IsNullOrWhiteSpace(repo.PrimaryDirectory) && Directory.Exists(repo.PrimaryDirectory))
                    LauncherPaths.RevealInExplorer(repo.PrimaryDirectory);
                else
                    RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);
                break;
            case HealthCheckActionKind.OpenRepositoryPicker:
                RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private Border CreateHealthLevelPill(LauncherHealthLevel level)
    {
        Brush fg = HealthLevelBrush(level);
        Brush bg = HealthLevelBackground(level);
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new FontIcon
        {
            Glyph = HealthLevelGlyph(level),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = _loc(RepositoryHealthCheckModel.LevelLocKey(level)),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        });

        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = fg,
            Background = bg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
    }

    private void ApplyHealthBannerTone(Border banner, FontIcon icon, LauncherHealthLevel level)
    {
        Brush fg = HealthLevelBrush(level);
        banner.BorderBrush = fg;
        banner.Background = HealthLevelBackground(level);
        icon.Glyph = HealthLevelGlyph(level);
        icon.Foreground = fg;
    }

    private Brush HealthLevelBrush(LauncherHealthLevel level) => level switch
    {
        LauncherHealthLevel.Pass => (Brush)Resources["RepoHealthPassBrush"],
        LauncherHealthLevel.Warning => (Brush)Resources["RepoHealthWarnBrush"],
        LauncherHealthLevel.Error => (Brush)Resources["RepoHealthErrorBrush"],
        _ => (Brush)Resources["RepoHealthUnknownBrush"],
    };

    private Brush HealthLevelBackground(LauncherHealthLevel level) => level switch
    {
        LauncherHealthLevel.Pass => (Brush)Resources["RepoHealthPassBgBrush"],
        LauncherHealthLevel.Warning => (Brush)Resources["RepoHealthWarnBgBrush"],
        LauncherHealthLevel.Error => (Brush)Resources["RepoHealthErrorBgBrush"],
        _ => (Brush)Resources["RepoHealthUnknownBgBrush"],
    };

    private static string HealthAreaGlyph(string areaKey) => areaKey switch
    {
        "environment" => "\uE770",
        "game" => "\uE7FC",
        "port" => "\uE8B7",
        "contract" => "\uE8A5",
        "dependencies" => "\uE74C",
        "storage" => "\uEDA2",
        _ => "\uE946",
    };

    private static string HealthLevelGlyph(LauncherHealthLevel level) => level switch
    {
        LauncherHealthLevel.Pass => "\uE73E",
        LauncherHealthLevel.Warning => "\uE7BA",
        LauncherHealthLevel.Error => "\uEA39",
        _ => "\uE9CE",
    };

    private void AnimateHealthResults(FrameworkElement host, TranslateTransform motion, bool animate)
    {
        _healthResultsStoryboard?.Stop();
        _healthResultsStoryboard = null;
        if (!animate || _reduceMotion)
        {
            host.Opacity = 1;
            motion.Y = 0;
            return;
        }

        host.Opacity = 0;
        motion.Y = 6;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, host);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, motion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);

        _healthResultsStoryboard = storyboard;
        storyboard.Begin();
    }

    private Control[] EmptyActionFocusStops()
    {
        var list = new List<Control>(3);
        void Add(Control control)
        {
            if (control.Visibility == Visibility.Visible && control.IsEnabled)
                list.Add(control);
        }
        Add(ChooseRepositoryButton);
        Add(EmptyHealthCheckButton);
        Add(EmptyHealthCheckCancelButton);
        return list.ToArray();
    }

    private bool MoveEmptyActionFocus(int direction)
    {
        var stops = EmptyActionFocusStops();
        if (stops.Length == 0)
            return false;
        var focused = FocusedElement() as Control;
        int index = Array.FindIndex(stops, control => ReferenceEquals(control, focused));
        if (index < 0)
            return stops[0].Focus(FocusState.Keyboard);
        int next = index + direction;
        if (next < 0 || next >= stops.Length)
            return false;
        return stops[next].Focus(FocusState.Keyboard);
    }
}
