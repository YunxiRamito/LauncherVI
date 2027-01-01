using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly Dictionary<DashboardCardKind, LauncherDashboardCard> _dashboardCards = new();
    private readonly Dictionary<LauncherDashboardCard, int> _dashboardCardExits = new();
    private LauncherDashboardCardOptions _dashboardCardOptions = LauncherDashboardCardOptions.Defaults;
    private DashboardRefresh? _dashboardRefresh;
    private Brush? _dashboardSurfaceBrush;
    private Brush? _dashboardLineBrush;
    private Brush? _dashboardTextBrush;
    private Brush? _dashboardMutedBrush;
    private Brush? _dashboardAccentBrush;
    private Brush? _dashboardAccentSoftBrush;
    private int _dashboardTimelinePageIndex;
    private int _dashboardArchiveProjectIndex;
    private LauncherDashboardCardsSnapshot? _dashboardSnapshot;
    private int _dashboardCardExitGeneration;
    private bool _dashboardCardsInitialized;

    private enum DashboardCardKind
    {
        Progress,
        Timeline,
        Archive
    }

    // Keep the closed selector on the shared live brushes. Repainting a hidden
    // version list (and its hover, badge and status brushes) can wait for Show.
    private void ApplyRepositoryPickerTrigger(LauncherPalette palette, bool highContrast)
    {
        Brush Shell(string key) => (Brush)Root.Resources[key];
        RepositoryPicker.ApplyPalette(Shell("SurfaceBrush"), Shell("LineBrush"), Shell("TextBrush"),
            Shell("MutedBrush"), Shell(highContrast ? "TextBrush" : "GreetingAccentBrush"),
            highContrast ? new SolidColorBrush(palette.Surface) : Shell("BadgeBrush"));
    }

    /// <summary>Keep the repository picker sheet on the same palette as the shell.</summary>
    private void ApplyRepositoryPickerPalette(LauncherPalette palette, bool highContrast)
    {
        var accent = highContrast ? palette.Text : palette.AccentStrong;
        var accentSoft = highContrast ? palette.Surface : palette.AccentSoft;
        _pickerPalettePending = false;
        ApplyRepositoryPickerTrigger(palette, highContrast);
        var surface = new SolidColorBrush(palette.Surface);
        var line = new SolidColorBrush(palette.Line);
        var text = new SolidColorBrush(palette.Text);
        var muted = new SolidColorBrush(palette.Muted);
        var accentBrush = new SolidColorBrush(accent);
        var accentSoftBrush = new SolidColorBrush(accentSoft);
        RepositoryPickerPanel.ApplyPalette(surface, line, text, muted, accentBrush, accentSoftBrush,
            new SolidColorBrush(palette.Background), palette.IsDark, highContrast,
            // 行内状态标签与 New 红标：颜色由 LauncherPalette 算好、经 SetBrush 注册到 Root 资源，
            // 这样插件主题替换单个画刷时也会跟着变（agent.md 第 1 节）。
            (Brush)Root.Resources["RepositoryDeployableBrush"],
            (Brush)Root.Resources["RepositoryInstalledBrush"],
            (Brush)Root.Resources["RepositoryNewBadgeBrush"]);
        if (SavePickerPanel.IsOpen) FillSavePicker();
    }

    internal void ApplyDashboardCardsPalette(Brush surface, Brush line, Brush text, Brush muted,        Brush accent, Brush accentSoft)
    {
        _dashboardSurfaceBrush = surface;
        _dashboardLineBrush = line;
        _dashboardTextBrush = text;
        _dashboardMutedBrush = muted;
        _dashboardAccentBrush = accent;
        _dashboardAccentSoftBrush = accentSoft;

        foreach (var card in _dashboardCards.Values)
            ApplyDashboardCardPalette(card);
    }

    private void ApplyDashboardCardsPalette(LauncherPalette palette, bool highContrast)
    {
        var accent = highContrast ? palette.Text : palette.AccentStrong;
        var accentSoft = highContrast ? palette.Surface : palette.AccentSoft;
        bool glassCards = !highContrast && _backdropController is not null
            && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        var surfaceColor = glassCards
            ? LauncherPalette.WithAlpha(palette.Surface, palette.IsDark ? (byte)204 : (byte)222)
            : palette.Surface;
        ApplyDashboardCardsPalette(new SolidColorBrush(surfaceColor), (Brush)Root.Resources["CommandEdgeBrush"],
            new SolidColorBrush(palette.Text), new SolidColorBrush(palette.Muted), new SolidColorBrush(accent),
            new SolidColorBrush(accentSoft));
    }

    private void DashboardCards_Loaded(object sender, RoutedEventArgs args)
    {
        // Wait until InitializeHomeCanvas has decided whether a surface plugin owns the stage
        // so fixed cards never flash underneath before PluginSurfaceHost mounts.
        if (_homeCanvasInitialized)
            InitializeDashboardCards();
    }

    private Task RefreshDashboardCardsAsync()
    {
        if (_homeCanvasInitialized)
            InitializeDashboardCards();
        return Task.CompletedTask;
    }

    private void SyncDashboardCardsWithSurface()
    {
        if (!_homeCanvasInitialized)
            return;
        if (!_dashboardCardsInitialized)
        {
            InitializeDashboardCards();
            return;
        }
        UpdateDashboardCards(_dashboardCardOptions);
    }

    private void InitializeDashboardCards()
    {
        if (_dashboardCardsInitialized || _closed || _modules.Widgets.Token.IsCancellationRequested)
            return;

        _dashboardCardsInitialized = true;
        ScaledContent.Loaded -= DashboardCards_Loaded;
        PreferencesPane.AppearanceChanged.Subscribe(_modules.Widgets, "dashboard.palette", _ => ApplyDashboardCardsPaletteFromRoot());
        _modules.Widgets.TryRun("cards.settings", () => UpdateDashboardCards(_cards.Read()));
    }

    private void DashboardCardsViewport_SizeChanged(object sender, SizeChangedEventArgs args) =>
        LayoutDashboardCards();

    private void ApplyDashboardCardsPaletteFromRoot() => ApplyDashboardCardsPalette(_shellPalette, _highContrast);

    private void ApplyDashboardCardPalette(LauncherDashboardCard card)
    {
        if (_dashboardSurfaceBrush is null || _dashboardLineBrush is null || _dashboardTextBrush is null ||
            _dashboardMutedBrush is null || _dashboardAccentBrush is null || _dashboardAccentSoftBrush is null)
            return;

        card.ApplyPalette(_dashboardSurfaceBrush, _dashboardLineBrush, _dashboardTextBrush, _dashboardMutedBrush,
            _dashboardAccentBrush, _dashboardAccentSoftBrush);
    }

    private void UpdateDashboardCards(LauncherDashboardCardOptions options)
    {
        _dashboardCardOptions = options;
        // 有插件提供主页界面时固定卡片让位——两份渲染会叠在一起。
        if (_pluginSurfaceElement is not null)
        {
            _dashboardRefresh?.Cancel();
            DashboardCardsHost.IsHitTestVisible = false;
            DashboardCardsHost.Visibility = Visibility.Collapsed;
            return;
        }
        if (options.AnyEnabled)
        {
            DashboardCardsHost.Visibility = Visibility.Visible;
            DashboardCardsHost.IsHitTestVisible = true;
        }

        SyncDashboardCard(DashboardCardKind.Progress, options.ShowProjectProgress, 0);
        SyncDashboardCard(DashboardCardKind.Timeline, options.ShowNewsTimeline, 65);
        SyncDashboardCard(DashboardCardKind.Archive, options.ShowEngineeringArchive, 130);
        LayoutDashboardCards();

        if (!options.AnyEnabled)
        {
            _dashboardRefresh?.Cancel();
            // The cards are still animating out. Drop hit-testing right away so the
            // leftover card bodies cannot swallow clicks while they fade.
            DashboardCardsHost.IsHitTestVisible = false;
            if (DashboardCardsPanel.Children.Count == 0)
                DashboardCardsHost.Visibility = Visibility.Collapsed;
            return;
        }

        _dashboardRefresh ??= new DashboardRefresh(_modules.Widgets);
        _ = _dashboardRefresh.RunAsync(
            token => _cards.FetchAsync(_text.Language, _settingsSession.Current.Cloud.ManifestTtlMinutes, token),
            snapshot =>
            {
                if (!_closed && DashboardCardsHost.IsLoaded && _dashboardCardOptions == options)
                    ApplyDashboardSnapshot(snapshot ?? OfflineDashboardSnapshot(IsDashboardDataStale()));
            });
    }

    private void SyncDashboardCard(DashboardCardKind kind, bool enabled, int delayMilliseconds)
    {
        if (enabled)
        {
            if (!_dashboardCards.TryGetValue(kind, out var card))
            {
                card = CreateDashboardCard(kind);
                _dashboardCards.Add(kind, card);
                DashboardCardsPanel.Children.Add(card);
                ApplyDashboardCardPalette(card);
                card.AnimateIn(_reduceMotion, delayMilliseconds);
            }
            else if (_dashboardCardExits.Remove(card))
            {
                card.AnimateIn(_reduceMotion, 0);
            }
            return;
        }

        if (!_dashboardCards.TryGetValue(kind, out var existing) || _dashboardCardExits.ContainsKey(existing))
            return;

        int exitGeneration = ++_dashboardCardExitGeneration;
        _dashboardCardExits[existing] = exitGeneration;
        existing.AnimateOut(_reduceMotion, () => CompleteDashboardCardExit(kind, existing, exitGeneration));
    }

    private LauncherDashboardCard CreateDashboardCard(DashboardCardKind kind)
    {
        var card = new LauncherDashboardCard
        {
            Width = DashboardCardsPanel.ActualWidth > 0 ? DashboardCardsPanel.ActualWidth : 296,
            Height = 96,
            IsTabStop = false,
            IsHitTestVisible = true
        };
        card.PreviousRequested += (sender, _) =>
        {
            if (kind == DashboardCardKind.Archive)
                MoveDashboardArchive(-1);
            else
                MoveDashboardTimeline(-1);
        };
        card.NextRequested += (sender, _) =>
        {
            if (kind == DashboardCardKind.Archive)
                MoveDashboardArchive(1);
            else
                MoveDashboardTimeline(1);
        };
        card.ArchiveWheelRequested += DashboardArchiveWheelRequested;
        card.OpenRequested += (sender, _) => OpenDashboardCardTarget(sender as LauncherDashboardCard);
        SetDashboardCardContent(card, kind, null, animateChange: false);
        return card;
    }

    private void CompleteDashboardCardExit(DashboardCardKind kind, LauncherDashboardCard card, int generation)
    {
        if (!_dashboardCardExits.TryGetValue(card, out int currentGeneration) || currentGeneration != generation ||
            IsDashboardCardEnabled(kind))
            return;

        _dashboardCardExits.Remove(card);
        DashboardCardsPanel.Children.Remove(card);
        _dashboardCards.Remove(kind);
        if (_dashboardCardOptions.AnyEnabled)
            LayoutDashboardCards();
        else if (DashboardCardsPanel.Children.Count == 0)
        {
            DashboardCardsHost.IsHitTestVisible = false;
            DashboardCardsHost.Visibility = Visibility.Collapsed;
        }
    }

    private bool IsDashboardCardEnabled(DashboardCardKind kind) => kind switch
    {
        DashboardCardKind.Progress => _dashboardCardOptions.ShowProjectProgress,
        DashboardCardKind.Timeline => _dashboardCardOptions.ShowNewsTimeline,
        DashboardCardKind.Archive => _dashboardCardOptions.ShowEngineeringArchive,
        _ => false
    };

    private void LayoutDashboardCards()
    {
        double width = DashboardCardsPanel.ActualWidth;
        if (width <= 0)
            return;

        foreach (var card in _dashboardCards.Values)
            card.Width = width;
    }

    private void ApplyDashboardSnapshot(LauncherDashboardCardsSnapshot? snapshot)
    {
        _dashboardSnapshot = snapshot;
        int timelineCount = snapshot?.Timeline.Count ?? 0;
        _dashboardTimelinePageIndex = timelineCount == 0 ? 0 : Math.Clamp(_dashboardTimelinePageIndex, 0, timelineCount - 1);
        int projectCount = snapshot?.Projects.Count ?? 0;
        _dashboardArchiveProjectIndex = projectCount == 0 ? 0 : ((_dashboardArchiveProjectIndex % projectCount) + projectCount) % projectCount;
        foreach (var (kind, card) in _dashboardCards)
        {
            if (!IsDashboardCardEnabled(kind))
                continue;

            bool changed = SetDashboardCardContent(card, kind, snapshot, animateChange: true);
            if (changed && !_dashboardCardExits.ContainsKey(card))
                card.AnimateChange(_reduceMotion);
        }
    }

    private bool SetDashboardCardContent(LauncherDashboardCard card, DashboardCardKind kind,
        LauncherDashboardCardsSnapshot? snapshot, bool animateChange)
    {
        string stale = snapshot?.IsStale == true ? _text.Get("dashboardStale") : string.Empty;
        string title;
        string primary;
        string detail;
        string glyph;
        bool compactPrimary;
        decimal? progress = null;
        string? pageIndicator = null;
        string? previousName = null;
        string? nextName = null;
        int archiveItemCount = 0;

        switch (kind)
        {
            case DashboardCardKind.Progress:
                title = _text.Get("dashboardCardProgress");
                primary = snapshot?.ProgressScore is decimal score
                    ? $"{score.ToString("0.#", DashboardCulture)}%"
                    : _text.Get("dashboardProgressUnavailable");
                detail = snapshot?.FurthestMilestone ??
                    (snapshot?.RankedCount is int ranked ? FormatDashboard("dashboardRankedCount", ranked) : string.Empty);
                progress = snapshot?.ProgressScore;
                glyph = "\uE9D9";
                compactPrimary = false;
                break;
            case DashboardCardKind.Timeline:
                title = _text.Get("dashboardCardTimeline");
                var timeline = snapshot?.Timeline ?? Array.Empty<LauncherDashboardEvent>();
                var timelineIndex = timeline.Count == 0 ? 0 : Math.Clamp(_dashboardTimelinePageIndex, 0, timeline.Count - 1);
                var timelineEvent = timeline.Count == 0 ? null : timeline[timelineIndex];
                primary = timelineEvent?.Title ?? _text.Get("dashboardTimelineUnavailable");
                detail = FormatDashboardDate(timelineEvent?.Date);
                if (timeline.Count > 1)
                {
                    pageIndicator = $"{timelineIndex + 1} / {timeline.Count}";
                    previousName = timelineIndex > 0 ? LocalizedDashboardNavigationName(previous: true, item: "event") : null;
                    nextName = timelineIndex < timeline.Count - 1
                        ? LocalizedDashboardNavigationName(previous: false, item: "event") : null;
                }
                glyph = "\uE787";
                compactPrimary = true;
                break;
            default:
                title = _text.Get("dashboardCardArchive");
                var projects = snapshot?.Projects ?? Array.Empty<LauncherDashboardProject>();
                if (projects.Count > 0)
                {
                    archiveItemCount = projects.Count;
                    var projectIndex = _dashboardArchiveProjectIndex % projects.Count;
                    var project = projects[projectIndex];
                    primary = project.Repository;
                    detail = !string.IsNullOrWhiteSpace(project.Progress)
                        ? project.Progress
                        : project.Title + (string.IsNullOrWhiteSpace(project.Status) ? string.Empty : $" · {project.Status}");
                    if (projects.Count > 1)
                    {
                        pageIndicator = $"{projectIndex + 1} / {projects.Count}";
                        previousName = LocalizedDashboardNavigationName(previous: true, item: "project");
                        nextName = LocalizedDashboardNavigationName(previous: false, item: "project");
                    }
                }
                else
                {
                    primary = snapshot?.ProjectCount is int projectCount
                        ? projectCount.ToString("N0", DashboardCulture)
                        : _text.Get("dashboardArchiveUnavailable");
                    detail = snapshot?.ActiveThisWeek is int active
                        ? FormatDashboard("dashboardActiveWeek", active)
                        : snapshot is null || snapshot.ProjectCount is null
                            ? string.Empty
                            : _text.Get("dashboardArchiveUnavailable");
                }
                glyph = "\uE8B7";
                compactPrimary = archiveItemCount > 0;
                break;
        }

        string? openUrl = kind switch
        {
            DashboardCardKind.Timeline => _dashboardSnapshot?.Timeline is { Count: > 0 } events
                ? events[Math.Clamp(_dashboardTimelinePageIndex, 0, events.Count - 1)].Url
                : null,
            _ => null,
        };
        bool changed = card.SetContent(title, primary, detail, glyph, stale, compactPrimary, progress,
            pageIndicator, previousName, nextName, archiveItemCount, openUrl);
        return animateChange && changed;
    }

    /// <summary>A card that carries a URL opens it in the default browser.</summary>
    private void OpenDashboardCardTarget(LauncherDashboardCard? card)
    {
        if (card?.OpenUrl is not { Length: > 0 } url)
            return;
        LauncherPaths.OpenExternal(url);
    }

    private void MoveDashboardTimeline(int offset)
    {
        int count = _dashboardSnapshot?.Timeline.Count ?? 0;
        if (count < 2)
            return;
        int nextIndex = Math.Clamp(_dashboardTimelinePageIndex + offset, 0, count - 1);
        if (nextIndex == _dashboardTimelinePageIndex)
            return;
        _dashboardTimelinePageIndex = nextIndex;
        UpdateDashboardCardAfterUserNavigation(DashboardCardKind.Timeline);
    }

    private void MoveDashboardArchive(int offset)
    {
        int count = _dashboardSnapshot?.Projects.Count ?? 0;
        if (count < 2)
            return;
        _dashboardArchiveProjectIndex = (_dashboardArchiveProjectIndex + offset + count) % count;
        UpdateDashboardCardAfterUserNavigation(DashboardCardKind.Archive);
    }

    private void DashboardArchiveWheelRequested(int direction) =>
        MoveDashboardArchive(direction > 0 ? -1 : 1);

    private void UpdateDashboardCardAfterUserNavigation(DashboardCardKind kind)
    {
        if (!_dashboardCards.TryGetValue(kind, out var card) || !IsDashboardCardEnabled(kind))
            return;
        if (SetDashboardCardContent(card, kind, _dashboardSnapshot, animateChange: true))
            card.AnimateChange(_reduceMotion);
    }

    private string LocalizedDashboardNavigationName(bool previous, string item)
    {
        bool isProject = string.Equals(item, "project", StringComparison.Ordinal);
        return _text.Language switch
        {
            "en" => $"{(previous ? "Previous" : "Next")} {item}",
            "ja" => isProject
                ? (previous ? "前のプロジェクト" : "次のプロジェクト")
                : (previous ? "前のイベント" : "次のイベント"),
            "zh-Hant" => isProject
                ? (previous ? "上一個專案" : "下一個專案")
                : (previous ? "上一則事件" : "下一則事件"),
            _ => isProject
                ? (previous ? "上一个项目" : "下一个项目")
                : (previous ? "上一条事件" : "下一条事件"),
        };
    }

    private string FormatDashboard(string key, int value) =>
        string.Format(DashboardCulture, _text.Get(key), value.ToString("N0", DashboardCulture));

    private string FormatDashboardDate(string? rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return string.Empty;

        string trimmed = rawDate.Trim();
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            var local = parsed.ToLocalTime();
            return trimmed.Contains('T', StringComparison.OrdinalIgnoreCase)
                ? local.ToString("yyyy-MM-dd HH:mm", DashboardCulture)
                : local.ToString("yyyy-MM-dd", DashboardCulture);
        }
        return trimmed;
    }

    private CultureInfo DashboardCulture => CultureInfo.GetCultureInfo(_text.Language switch
    {
        "zh-Hant" => "zh-TW",
        "en" => "en-US",
        "ja" => "ja-JP",
        _ => "zh-CN"
    });
}
