using System.Globalization;
using LauncherVI.Updates;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置页的「更新」面板：Launcher VI 版本/渠道/状态主卡、更新源并发测速栏、
/// 检查与安装动作、更新日志预览，以及「该版本已忽略」的可见提示。
/// 状态只有这一个出口（<see cref="SetState"/>），安装进度也回填到这里，
/// 不再出现「设置页里一个状态、弹窗里另一个状态」的分叉。
/// </summary>
public sealed partial class UpdatePane : UserControl
{
    // 折叠阈值：超过这个长度或行数的更新日志先截断，点「展开全文」再看。
    private const int NotesCollapseChars = 360;
    private const int NotesCollapseLines = 8;
    private const double NotesCollapsedHeight = 104;
    private const double NotesExpandedHeight = 226;

    private static IReadOnlyList<string> DefaultMirrorLabels => Engine.UpdateSettings.SourceLabels;

    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibility = new();
    private Storyboard? _entranceStoryboard;
    private Func<string, string> _loc = static key => key;
    private string _locale = "zh-CN";
    private UpdateUiSnapshot? _snapshot;
    private string? _notesVersion;
    private bool _notesExpanded;
    private bool _rounded = true;
    private int _mirrorColumns = 4;
    private bool _syncingAutoProbe;
    private bool _syncingUpdateMode;
    private static bool ManualPreview => LauncherBuildInfo.DisplayVersion.Contains('-');
    private bool _openingReleases;
    private const string PreviewReleasesUrl = "https://github.com/YunxiRamito/LauncherVI/releases";

    internal event EventHandler? CheckRequested;
    internal event EventHandler? InstallRequested;
    internal event EventHandler<(bool AutoProbe, string PreferredSource)>? SourcePreferenceChanged;
    internal event EventHandler<string>? UpdateModeChanged;
    internal ComboBox ModeSelector => UpdateModeComboBox;

    public UpdatePane()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private string TextOr(string key, string fallback)
    {
        string value = _loc(key);
        return string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private string LocaleTextOr(string key, string zh, string hant, string en, string ja) =>
        TextOr(key, _locale switch { "zh-Hant" => hant, "en" => en, "ja" => ja, _ => zh });

    private double _layoutWidthLimit = double.PositiveInfinity;

    internal void SetLayoutWidthLimit(double width)
    {
        _layoutWidthLimit = width > 0 ? width : double.PositiveInfinity;
        UpdateResponsiveLayout();
    }

    private void UpdateResponsiveLayout()
    {
        if (HeroHeaderGrid is null)
            return;

        // 标题与操作区各自保留可读宽度。可安装时多一个按钮，提前整行换行。
        double width = Math.Min(ActualWidth, _layoutWidthLimit);
        bool stacked = width > 0 && width < (ManualPreview || InstallButton.Visibility == Visibility.Visible ? 640 : 460);
        HeroHeaderGrid.RowSpacing = stacked ? 10 : 0;
        HeroCol1.Width = stacked ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(HeroActionPanel, stacked ? 1 : 0);
        Grid.SetColumn(HeroActionPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(HeroActionPanel, stacked ? 2 : 1);
        HeroActionPanel.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        bool narrowMode = width is > 0 and < 520;
        ModeLayout.RowSpacing = narrowMode ? 6 : 0;
        Grid.SetRow(UpdateModeComboBox, narrowMode ? 1 : 0);
        Grid.SetColumn(UpdateModeComboBox, narrowMode ? 0 : 1);
        Grid.SetColumnSpan(UpdateModeComboBox, narrowMode ? 2 : 1);

        // 每格为 ghproxy.net 与测速结果合留约 156px，另计卡片内边距与列距。
        int columns = width switch { > 0 and < 360 => 1, >= 360 and < 680 => 2, _ => 4 };
        if (columns != _mirrorColumns)
        {
            _mirrorColumns = columns;
            ApplyMirrorBar(_snapshot ?? new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
        }
    }

    /// <summary>四语文案。切语言时整页重设，再按最新状态重绘（日志、测速栏与忽略提示都在 ApplyState 里）。</summary>
    internal void ApplyLocalization(LauncherText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _loc = text.Get;
        _locale = text.Language;
        VersionTitle.Text = ManualPreview ? "Launcher VI Preview" : "Launcher VI";
        SourceLabel.Text = _loc("updateSource");
        RefreshOptionsLabel();
        string autoProbeLabel = TextOr("updateAutoProbeLabel", "自动测速");
        AutoProbeLabel.Text = autoProbeLabel;
        string autoProbeTip = TextOr("updateAutoProbeTooltip", "开启后每次检查更新都会并发测速并选用最快源；关闭后直接使用下方选定的固定源（失败时仍会自动回退）");
        ToolTipService.SetToolTip(AutoProbePanel, autoProbeTip);
        ToolTipService.SetToolTip(AutoProbeToggle, autoProbeTip);
        AutomationProperties.SetName(AutoProbeToggle, autoProbeLabel);
        NotesTitle.Text = _loc("updateNotesHeading");
        string checkLabel = ManualPreview ? "GitHub Releases" :
            LocaleTextOr("updateCheckLauncher", "检查启动器更新", "檢查啟動器更新", "Check launcher", "ランチャー更新確認");
        string installLabel = _loc("updateDialogInstall");
        CheckButtonText.Text = ManualPreview ? checkLabel : _loc("updateCheck");
        if (ManualPreview) CheckButtonIcon.Glyph = "\uE8A7";
        ToolTipService.SetToolTip(CheckButton, checkLabel);
        InstallButtonText.Text = installLabel;
        AutomationProperties.SetName(CheckButton, checkLabel);
        AutomationProperties.SetName(InstallButton, installLabel);
        InstallAnywayButton.Content = _loc("updateIgnoredInstall");
        IgnoredHint.Text = _loc("updateIgnoredHint");
        SafetyNote.Text = _loc("updateSafetyNote");
        UpdateModeLabel.Text = TextOr("updateModeLabel", "更新方式");
        UpdateModeSilentItem.Content = TextOr("updateModeSilent", "后台下载，退出时安装");
        UpdateModePromptItem.Content = TextOr("updateModePrompt", "仅提示更新，手动安装");
        UpdateModeManualItem.Content = TextOr("updateModeManual", "仅手动检查");
        AutomationProperties.SetName(UpdateModeComboBox, UpdateModeLabel.Text);
        AutomationProperties.SetName(NotesScroller, _loc("updateNotesHeading"));
        RefreshEnvironment();
        ApplyState();
    }

    /// <summary>调色板：卡片 / 线条 / 文字 / 弱化文字 / 强调色都来自外壳的当前主题。</summary>
    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        Color cardColor = ((SolidColorBrush)surface).Color;
        Color lineColor = ((SolidColorBrush)line).Color;
        Color textColor = ((SolidColorBrush)text).Color;
        Color mutedColor = ((SolidColorBrush)muted).Color;
        Color accentColor = ((SolidColorBrush)accent).Color;
        Color accentSoftColor = ((SolidColorBrush)accentSoft).Color;
        bool isDark = RelativeLuminance(cardColor) < 0.35;

        SetPaneBrush("PaneCardBrush", cardColor);
        SetPaneBrush("PaneSurfaceBrush", LauncherPalette.Mix(cardColor, isDark ? Colors.Black : Colors.White, isDark ? 0.22 : 0.45));
        SetPaneBrush("PaneLineBrush", lineColor);
        SetPaneBrush("PaneTextBrush", textColor);
        SetPaneBrush("PaneMutedBrush", mutedColor);
        SetPaneBrush("PaneAccentBrush", accentColor);
        SetPaneBrush("PaneAccentSoftBrush", accentSoftColor);
        SetPaneBrush("PaneAccentFillBrush", accentColor);
        SetPaneBrush("PaneAccentHoverBrush", LauncherPalette.Mix(accentColor, isDark ? Colors.White : Colors.Black, 0.10));
        SetPaneBrush("PaneAccentPressedBrush", LauncherPalette.Mix(accentColor, isDark ? Colors.Black : Colors.White, 0.16));
        SetPaneBrush("PaneOnAccentBrush", BestOnColor(accentColor));
        SetPaneBrush("PaneOnAccentSoftBrush", accentColor);
        ApplyCommandPalette(surface);
        ApplyState();
    }

    /// <summary>补充外壳已经按 WCAG ≥4.5:1 算好的主按钮 / 淡强调前景色与表层色。</summary>
    internal void ApplyExtendedPalette(Brush surface, Brush accentFill, Brush onAccent, Brush onAccentSoft)
    {
        Color surfaceColor = ((SolidColorBrush)surface).Color;
        Color fillColor = ((SolidColorBrush)accentFill).Color;
        Color onAccentColor = ((SolidColorBrush)onAccent).Color;
        Color onSoftColor = ((SolidColorBrush)onAccentSoft).Color;

        SetPaneBrush("PaneSurfaceBrush", surfaceColor);
        SetPaneBrush("PaneAccentFillBrush", fillColor);
        SetPaneBrush("PaneAccentHoverBrush", LauncherPalette.Mix(fillColor, surfaceColor, 0.12));
        SetPaneBrush("PaneAccentPressedBrush", LauncherPalette.Mix(fillColor, surfaceColor, 0.22));
        SetPaneBrush("PaneOnAccentBrush", onAccentColor);
        SetPaneBrush("PaneOnAccentSoftBrush", onSoftColor);
        ApplyCommandPalette(surface);
        ApplyState();
    }

    private void ApplyCommandPalette(Brush surface)
    {
        bool highContrast = _accessibility.HighContrast;
        bool dark = LauncherControlFill.IsDark(surface);
        Color paper = ((SolidColorBrush)surface).Color;
        SetPaneBrush("PaneCommandBrush", highContrast ? paper : LauncherControlFill.Rest(dark));
        SetPaneBrush("PaneCommandStrokeBrush", highContrast
            ? ((SolidColorBrush)Resources["PaneLineBrush"]).Color : LauncherControlFill.Stroke(dark));
        SetPaneBrush("PaneSoftHoverBrush", highContrast ? paper : LauncherControlFill.Hover(dark));
        SetPaneBrush("PaneSoftPressedBrush", highContrast ? paper : LauncherControlFill.Pressed(dark));
    }

    private void SetPaneBrush(string key, Color color)
    {
        if (Resources[key] is SolidColorBrush brush)
            brush.Color = color;
    }

    /// <summary>窗口风格切到直角模式时，面板里的卡片、徽章与按钮同步切直角。</summary>
    internal void ApplyCornerRadius(CornerRadius radius)
    {
        _rounded = radius.TopLeft > 0;
        var notice = new CornerRadius(_rounded ? 8 : 0);
        var inner = new CornerRadius(_rounded ? 7 : 0);
        var pill = new CornerRadius(_rounded ? 5 : 0);

        HeroCard.CornerRadius = NotesCard.CornerRadius = new CornerRadius(0);
        IgnoredNotice.CornerRadius = notice;
        NotesInnerBox.CornerRadius = inner;
        NotesVersionPill.CornerRadius = pill;

        CheckButton.CornerRadius = radius;
        OptionsButton.CornerRadius = radius;
        InstallButton.CornerRadius = radius;
        InstallAnywayButton.CornerRadius = radius;
        NotesToggleButton.CornerRadius = radius;
        UpdateModeComboBox.CornerRadius = radius;

        foreach (Control mirrorPill in MirrorPillsGrid.Children.OfType<Control>())
            mirrorPill.CornerRadius = inner;
    }

    /// <summary>外壳每次拿到新快照就调这里；进度、测速栏、日志、忽略状态都从同一个快照派生。</summary>
    internal void SetState(UpdateUiSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        ApplyState();
    }

    internal void Refresh()
    {
        RefreshEnvironment();
        ApplyState();
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [CheckButton, InstallButton, OptionsButton, InstallAnywayButton,
            .. LauncherOptions.Visibility == Visibility.Visible
                ? new Control[] { UpdateModeComboBox, AutoProbeToggle }.Concat(MirrorPillsGrid.Children.OfType<Control>())
                : Enumerable.Empty<Control>(), NotesToggleButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    /// <summary>同一行里的水平相邻站位（检查更新 ↔ 立即安装）。</summary>
    internal Control? FindHorizontalStop(Control focused, int direction)
    {
        Control[] row = new[] { CheckButton, InstallButton, OptionsButton }
            .Where(button => button.Visibility == Visibility.Visible && button.IsEnabled).ToArray();
        int from = Array.IndexOf(row, focused);
        if (from < 0) return null;
        int index = from + direction;
        if (index < 0 || index >= row.Length)
            return null;
        Control next = row[index];
        return next.IsEnabled && next.Visibility == Visibility.Visible ? next : null;
    }

    /// <summary>版本号与构建渠道（版本号后缀）。</summary>
    private void RefreshEnvironment()
    {
        string version = LauncherBuildInfo.DisplayVersion;
        CurrentVersionValue.Text = version;
        ChannelValue.Text = ChannelText(version);
    }

    private string ChannelText(string version)
    {
        int dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0 || dash == version.Length - 1)
            return _loc("updateChannelStable");
        string suffix = version[(dash + 1)..];
        int dot = suffix.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
            suffix = suffix[..dot];
        return string.Format(CultureInfo.CurrentCulture, _loc("updateChannelPrereleaseFormat"), suffix);
    }

    private void ApplyState()
    {
        if (StatusValue is null)
            return;

        UpdateUiSnapshot snapshot = _snapshot ?? new UpdateUiSnapshot(UpdateUiActivity.NotConfigured);
        string? version = string.IsNullOrWhiteSpace(snapshot.Version) ? null : snapshot.Version.Trim();
        double? progress = snapshot.ProgressPercent;
        bool working = snapshot.IsWorking;

        StatusValue.Text = _loc(snapshot.StatusKey);
        ToolTipService.SetToolTip(StatusLine, snapshot.SourceConfigured ? null : _loc("updateNotConfiguredHint"));
        ApplyStatusVisuals(snapshot.Activity, working);

        ProgressBar.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is { } percent)
            ProgressBar.Value = percent;

        (StatusDetail.Text, StatusDetail.Visibility) = Detail(snapshot, version, progress);
        OptionsButton.Visibility = ManualPreview ? Visibility.Collapsed : Visibility.Visible;
        if (ManualPreview)
        {
            LauncherOptions.Visibility = Visibility.Collapsed;
            ShowCheckHint(_loc("updateNotConfiguredHint"));
        }

        // 动作层级：可安装时「立即安装」为主按钮，「检查更新」降为次按钮；平时「检查更新」为主按钮。
        bool showInstall = !ManualPreview && snapshot.CanInstall && version is not null;
        CheckButton.IsEnabled = !working && !_openingReleases;
        CheckButton.Style = (Style)Resources[showInstall ? "PaneSecondaryButtonStyle" : "PanePrimaryButtonStyle"];
        InstallButton.Visibility = showInstall ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = showInstall && !working;
        UpdateResponsiveLayout();
        string installText = snapshot.Activity == UpdateUiActivity.ReadyToInstall
            ? TextOr("updateDialogRestartInstall", "重启并更新")
            : _loc("updateDialogInstall");
        InstallButtonText.Text = installText;
        AutomationProperties.SetName(InstallButton, installText);

        SyncUpdateMode(snapshot.UpdateMode);
        UpdateModeSummary(snapshot.UpdateMode);

        bool ignored = showInstall && !string.IsNullOrWhiteSpace(snapshot.SkippedTag)
            && string.Equals(snapshot.SkippedTag, version, StringComparison.OrdinalIgnoreCase);
        IgnoredNotice.Visibility = ignored ? Visibility.Visible : Visibility.Collapsed;
        if (ignored)
            IgnoredTitle.Text = string.Format(CultureInfo.CurrentCulture, _loc("updateIgnoredFormat"), "v" + version);
        InstallAnywayButton.IsEnabled = ignored && !working;

        ApplyMirrorBar(snapshot);
        ApplyNotes(snapshot, version);
    }

    private void ApplyStatusVisuals(UpdateUiActivity activity, bool working)
    {
        StatusRing.IsActive = working;
        StatusRing.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        StatusDot.Visibility = working ? Visibility.Collapsed : Visibility.Visible;

        Brush accent = (Brush)Resources["PaneAccentBrush"];
        StatusDot.Fill = activity switch
        {
            UpdateUiActivity.UpToDate => SystemBrush("SystemFillColorSuccessBrush") ?? accent,
            UpdateUiActivity.Failed => SystemBrush("SystemFillColorCriticalBrush") ?? accent,
            UpdateUiActivity.Available or UpdateUiActivity.ReadyToInstall => accent,
            _ => (Brush)Resources["PaneMutedBrush"],
        };
        // 状态色只应用在指示点上，文字在所有主题上都使用经过对比度校正的前景色。
        StatusValue.Foreground = (Brush)Resources[activity is UpdateUiActivity.Failed or UpdateUiActivity.Available
            or UpdateUiActivity.ReadyToInstall ? "PaneTextBrush" : "PaneMutedBrush"];
    }

    /// <summary>
    /// 仅转换展示文本，保存和匹配时沿用更新源的固定标签。
    /// </summary>
    private string DisplaySourceLabel(string canonicalLabel) =>
        string.Equals(canonicalLabel, "IP", StringComparison.OrdinalIgnoreCase)
            ? TextOr("updateSourceIpDirect", "IP直连")
            : canonicalLabel;

    private void ApplyMirrorBar(UpdateUiSnapshot snapshot)
    {
        if (MirrorPillsGrid is null || ManualPreview)
            return;

        bool autoProbe = snapshot.AutoProbeSource;
        bool checking = snapshot.Activity == UpdateUiActivity.Checking;

        if (AutoProbeToggle is not null)
        {
            _syncingAutoProbe = true;
            try
            {
                AutoProbeToggle.IsOn = autoProbe;
                AutoProbeToggle.IsEnabled = !checking;
            }
            finally
            {
                _syncingAutoProbe = false;
            }
        }

        if (!autoProbe)
        {
            string selected = ResolveSelectedSourceLabel(snapshot);
            SourceValue.Text = checking
                ? _loc("updateChecking")
                : string.Format(CultureInfo.CurrentCulture,
                    TextOr("updateSourceFixedFormat", "已固定：{0}"), DisplaySourceLabel(selected));
            BuildFixedMirrorPills(selected, checking);
            return;
        }

        IReadOnlyList<UpdateFeedProbeResult>? probes = snapshot.ProbeResults;
        bool hasProbes = probes is { Count: > 0 };

        if (!hasProbes)
        {
            SourceValue.Text = checking
                ? TextOr("updateSourceProbing", "正在并发测速…")
                : TextOr("updateSourceAutoProbe", "智能测速选源");
            BuildStandbyMirrorPills(checking);
            return;
        }

        string? activeLabel = !string.IsNullOrWhiteSpace(snapshot.ActiveSourceLabel)
            ? snapshot.ActiveSourceLabel.Trim()
            : probes!.FirstOrDefault(p => p.Reachable)?.SourceLabel;

        if (checking)
        {
            SourceValue.Text = TextOr("updateSourceProbing", "正在并发测速…");
        }
        else if (!string.IsNullOrWhiteSpace(activeLabel))
        {
            SourceValue.Text = string.Format(CultureInfo.CurrentCulture,
                TextOr("updateSourceActiveFormat", "当前最快：{0}"), DisplaySourceLabel(activeLabel));
        }
        else
        {
            SourceValue.Text = TextOr("updateProbeUnavailable", "不可用");
        }

        BuildMeasuredMirrorPills(probes!, activeLabel, checking);
    }

    private static string ResolveSelectedSourceLabel(UpdateUiSnapshot? snapshot)
    {
        if (snapshot is not null && IsKnownMirrorLabel(snapshot.PreferredSource))
            return CanonicalMirrorLabel(snapshot.PreferredSource!);
        if (snapshot is not null && IsKnownMirrorLabel(snapshot.ActiveSourceLabel))
            return CanonicalMirrorLabel(snapshot.ActiveSourceLabel!);
        return DefaultMirrorLabels[0];
    }

    private static bool IsKnownMirrorLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label)
        && DefaultMirrorLabels.Any(known => known.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string CanonicalMirrorLabel(string label) =>
        DefaultMirrorLabels.FirstOrDefault(known => known.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? DefaultMirrorLabels[0];

    private void BuildFixedMirrorPills(string selectedLabel, bool checking)
    {
        int count = DefaultMirrorLabels.Count;
        PrepareMirrorGrid(count);

        Brush surface = (Brush)Resources["PaneCommandBrush"];
        Brush line = (Brush)Resources["PaneCommandStrokeBrush"];
        Brush text = (Brush)Resources["PaneTextBrush"];
        Brush muted = (Brush)Resources["PaneMutedBrush"];
        Brush accent = (Brush)Resources["PaneAccentBrush"];
        Brush accentSoft = (Brush)Resources["PaneAccentSoftBrush"];
        Brush onAccentSoft = (Brush)Resources["PaneOnAccentSoftBrush"];
        var corner = new CornerRadius(_rounded ? 7 : 0);
        string selectedTag = TextOr("updateSourceSelected", "已选");
        string pickTip = TextOr("updateSourcePickTooltip", "点击切换为首选更新源（关闭自动测速后生效，不可用时自动回退其他源）");

        for (int i = 0; i < count; i++)
        {
            string label = DefaultMirrorLabels[i];
            bool isSelected = label.Equals(selectedLabel, StringComparison.OrdinalIgnoreCase);
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = isSelected ? accent : muted,
                Opacity = isSelected ? 1.0 : 0.45,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

            var pill = CreateMirrorPill(dot, label, DisplaySourceLabel(label), isSelected ? selectedTag : string.Empty,
                isSelected ? accentSoft : surface,
                isSelected ? accent : line,
                isSelected ? onAccentSoft : text,
                isSelected ? onAccentSoft : muted,
                labelWeight: FontWeights.SemiBold,
                latencyWeight: isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                corner: corner,
                opacity: checking ? 0.72 : (isSelected ? 1.0 : 0.88),
                tooltip: $"{DisplaySourceLabel(label)} · {pickTip}",
                enabled: !checking);
            PlaceMirrorPill(pill, i);
        }
    }

    private void BuildStandbyMirrorPills(bool measuring)
    {
        string statusText = measuring
            ? TextOr("updateProbeMeasuring", "测速中")
            : TextOr("updateProbeStandby", "待测速");
        string pickTip = TextOr("updateSourcePickTooltip", "点击切换为首选更新源（关闭自动测速后生效，不可用时自动回退其他源）");
        int count = DefaultMirrorLabels.Count;
        PrepareMirrorGrid(count);

        Brush surface = (Brush)Resources["PaneCommandBrush"];
        Brush line = (Brush)Resources["PaneCommandStrokeBrush"];
        Brush text = (Brush)Resources["PaneTextBrush"];
        Brush muted = (Brush)Resources["PaneMutedBrush"];
        var corner = new CornerRadius(_rounded ? 7 : 0);

        for (int i = 0; i < count; i++)
        {
            string label = DefaultMirrorLabels[i];
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = muted,
                Opacity = measuring ? 0.72 : 0.45,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

            var pill = CreateMirrorPill(dot, label, DisplaySourceLabel(label), statusText, surface, line, text, muted,
                labelWeight: FontWeights.SemiBold, latencyWeight: FontWeights.Normal,
                corner: corner, opacity: 0.90, tooltip: $"{DisplaySourceLabel(label)} · {pickTip}", enabled: !measuring);
            PlaceMirrorPill(pill, i);
        }
    }

    private void BuildMeasuredMirrorPills(IReadOnlyList<UpdateFeedProbeResult> probes, string? activeLabel, bool dimming)
    {
        int count = probes.Count;
        PrepareMirrorGrid(count);

        Brush surface = (Brush)Resources["PaneCommandBrush"];
        Brush line = (Brush)Resources["PaneCommandStrokeBrush"];
        Brush text = (Brush)Resources["PaneTextBrush"];
        Brush muted = (Brush)Resources["PaneMutedBrush"];
        Brush accent = (Brush)Resources["PaneAccentBrush"];
        Brush accentSoft = (Brush)Resources["PaneAccentSoftBrush"];
        Brush onAccentSoft = (Brush)Resources["PaneOnAccentSoftBrush"];
        Brush success = SystemBrush("SystemFillColorSuccessBrush") ?? accent;
        var corner = new CornerRadius(_rounded ? 7 : 0);
        string pickTip = TextOr("updateSourcePickTooltip", "点击切换为首选更新源（关闭自动测速后生效，不可用时自动回退其他源）");

        for (int i = 0; i < count; i++)
        {
            UpdateFeedProbeResult probe = probes[i];
            bool isActive = probe.Reachable && !string.IsNullOrWhiteSpace(activeLabel)
                && string.Equals(probe.SourceLabel, activeLabel, StringComparison.OrdinalIgnoreCase);

            Ellipse dot;
            string detail;
            Brush bg;
            Brush border;
            Brush nameFg;
            Brush detailFg;
            Windows.UI.Text.FontWeight detailWeight;
            double opacity;

            if (probe.Reachable)
            {
                detail = string.Format(CultureInfo.InvariantCulture, "{0}ms", Math.Max(1, probe.LatencyMs));
                dot = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = isActive ? accent : success,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                bg = isActive ? accentSoft : surface;
                border = isActive ? accent : line;
                nameFg = isActive ? onAccentSoft : text;
                detailFg = isActive ? onAccentSoft : muted;
                detailWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
                opacity = dimming ? 0.72 : 1.0;
            }
            else
            {
                bool timeout = string.Equals(probe.Error, "timeout", StringComparison.OrdinalIgnoreCase);
                detail = timeout
                    ? TextOr("updateProbeTimeout", "超时")
                    : TextOr("updateProbeUnavailable", "不可用");
                dot = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = new SolidColorBrush(Colors.Transparent),
                    Stroke = muted,
                    StrokeThickness = 1.2,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                bg = surface;
                border = line;
                nameFg = muted;
                detailFg = muted;
                detailWeight = FontWeights.Normal;
                opacity = dimming ? 0.52 : 0.68;
            }

            AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            string displayLabel = DisplaySourceLabel(probe.SourceLabel);
            string tip = $"{displayLabel} · {probe.FeedUri.Host} ({detail})\n{pickTip}";
            var pill = CreateMirrorPill(dot, probe.SourceLabel, displayLabel, detail, bg, border, nameFg, detailFg,
                labelWeight: FontWeights.SemiBold, latencyWeight: detailWeight,
                corner: corner, opacity: opacity, tooltip: tip, enabled: !dimming);
            PlaceMirrorPill(pill, i);
        }
    }

    private void PrepareMirrorGrid(int itemCount)
    {
        MirrorPillsGrid.Children.Clear();
        MirrorPillsGrid.ColumnDefinitions.Clear();
        MirrorPillsGrid.RowDefinitions.Clear();

        int cols = Math.Min(_mirrorColumns, itemCount is 5 or 6 ? 3 : Math.Max(1, itemCount));
        int rows = Math.Max(1, (itemCount + cols - 1) / cols);
        for (int c = 0; c < cols; c++)
            MirrorPillsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++)
            MirrorPillsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    }

    private void PlaceMirrorPill(FrameworkElement pill, int index)
    {
        int cols = Math.Max(1, MirrorPillsGrid.ColumnDefinitions.Count);
        Grid.SetRow(pill, index / cols);
        Grid.SetColumn(pill, index % cols);
        MirrorPillsGrid.Children.Add(pill);
    }

    private Button CreateMirrorPill(Ellipse dot, string canonicalLabel, string displayLabel, string detail,
        Brush background, Brush borderBrush, Brush labelForeground, Brush detailForeground,
        Windows.UI.Text.FontWeight labelWeight, Windows.UI.Text.FontWeight latencyWeight,
        CornerRadius corner, double opacity, string? tooltip, bool enabled)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        var nameBlock = new TextBlock
        {
            Text = displayLabel,
            FontSize = 12,
            FontWeight = labelWeight,
            Foreground = labelForeground,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(nameBlock, 1);
        grid.Children.Add(nameBlock);

        if (!string.IsNullOrEmpty(detail))
        {
            var detailBlock = new TextBlock
            {
                Text = detail,
                FontSize = 11,
                FontWeight = latencyWeight,
                Foreground = detailForeground,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(detailBlock, 2);
            grid.Children.Add(detailBlock);
        }

        var pill = new Button
        {
            Style = (Style)Resources["PaneMirrorPillButtonStyle"],
            Background = background,
            BorderBrush = borderBrush,
            CornerRadius = corner,
            Opacity = opacity,
            IsEnabled = enabled,
            Tag = canonicalLabel,
            Content = grid,
        };
        pill.Click += MirrorPill_Click;
        AutomationProperties.SetAutomationId(pill, $"UpdateMirrorPill_{canonicalLabel}");
        AutomationProperties.SetName(pill, string.IsNullOrEmpty(detail) ? displayLabel : $"{displayLabel} {detail}");
        if (!string.IsNullOrEmpty(tooltip))
            ToolTipService.SetToolTip(pill, tooltip);
        return pill;
    }

    private void SyncUpdateMode(string? mode)
    {
        if (UpdateModeComboBox is null)
            return;
        string normalized = Engine.UpdateSettings.NormalizeMode(mode);
        _syncingUpdateMode = true;
        try
        {
            UpdateModeComboBox.SelectedItem = normalized switch
            {
                Engine.UpdateSettings.ModePrompt => UpdateModePromptItem,
                Engine.UpdateSettings.ModeManual => UpdateModeManualItem,
                _ => UpdateModeSilentItem,
            };
        }
        finally
        {
            _syncingUpdateMode = false;
        }
    }

    private void UpdateModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_syncingUpdateMode)
            return;
        if (UpdateModeComboBox.SelectedItem is ComboBoxItem { Tag: string mode })
            UpdateModeChanged?.Invoke(this, Engine.UpdateSettings.NormalizeMode(mode));
    }

    private void AutoProbeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_syncingAutoProbe)
            return;

        bool autoProbe = AutoProbeToggle.IsOn;
        string preferred = autoProbe
            ? (_snapshot?.PreferredSource ?? string.Empty)
            : ResolveSelectedSourceLabel(_snapshot);
        SourcePreferenceChanged?.Invoke(this, (autoProbe, preferred));
    }

    private void MirrorPill_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string label } && IsKnownMirrorLabel(label))
            SourcePreferenceChanged?.Invoke(this, (false, CanonicalMirrorLabel(label)));
    }

    private (string Text, Visibility Visibility) Detail(UpdateUiSnapshot snapshot, string? version, double? progress) =>
        snapshot.Activity switch
        {
            UpdateUiActivity.Available when version is not null =>
                (string.Format(CultureInfo.CurrentCulture, _loc("updateDialogVersionsFormat"),
                    LauncherBuildInfo.DisplayVersion, version), Visibility.Visible),
            UpdateUiActivity.ReadyToInstall when version is not null =>
                (string.Format(CultureInfo.CurrentCulture, TextOr("updateReadyDetailFormat", "v{0} → v{1} · 退出时自动更新"),
                    LauncherBuildInfo.DisplayVersion, version), Visibility.Visible),
            UpdateUiActivity.Downloading when progress is { } percent =>
                (string.Format(CultureInfo.CurrentCulture, "{0}%", (int)Math.Clamp(percent, 0, 100)), Visibility.Visible),
            UpdateUiActivity.Failed => (_loc("updateRetryHint"), Visibility.Visible),
            _ => (string.Empty, Visibility.Collapsed),
        };

    /// <summary>
    /// 更新日志预览：只在真的拿到版本时出现；没有日志也要说明，而不是留一块空白。
    /// 正文用 <see cref="LauncherMarkdown.ToPlainText"/> 去掉 markdown 标记，超长时先折叠。
    /// </summary>
    private void ApplyNotes(UpdateUiSnapshot snapshot, string? version)
    {
        bool show = version is not null
                    && snapshot.Activity is UpdateUiActivity.Available or UpdateUiActivity.Downloading
                        or UpdateUiActivity.ReadyToInstall or UpdateUiActivity.StartingHelper or UpdateUiActivity.Failed;
        if (!show)
        {
            NotesCard.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.Equals(_notesVersion, version, StringComparison.Ordinal))
        {
            _notesVersion = version;
            _notesExpanded = false;
        }

        string plain = LauncherMarkdown.ToPlainText(snapshot.Notes);
        bool hasNotes = plain.Length > 0;
        NotesText.Text = hasNotes
            ? plain
            : _loc(snapshot.NotesFailed ? "updateDialogNotesFailed" : "updateDialogNotesUnavailable");
        NotesVersion.Text = "v" + version;

        int lines = hasNotes ? plain.Count(character => character == '\n') + 1 : 0;
        bool collapsible = hasNotes && (plain.Length > NotesCollapseChars || lines > NotesCollapseLines);
        NotesToggleButton.Visibility = collapsible ? Visibility.Visible : Visibility.Collapsed;
        if (collapsible)
            NotesToggleButton.Content = _loc(_notesExpanded ? "updateNotesCollapse" : "updateNotesExpand");
        NotesScroller.MaxHeight = _notesExpanded || !collapsible ? NotesExpandedHeight : NotesCollapsedHeight;
        NotesCard.Visibility = Visibility.Visible;
    }

    private static Brush? SystemBrush(string key) =>
        Application.Current?.Resources.TryGetValue(key, out object? value) == true && value is Brush brush
            ? brush
            : null;

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double s = value / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static Color BestOnColor(Color background)
    {
        double bgLum = RelativeLuminance(background);
        double whiteContrast = 1.05 / (bgLum + 0.05);
        Color ink = Color.FromArgb(255, 0x21, 0x0F, 0x1B);
        double inkContrast = (bgLum + 0.05) / (RelativeLuminance(ink) + 0.05);
        return whiteContrast >= inkContrast ? Colors.White : ink;
    }

    private void UpdateModeSummary(string? mode)
    {
        if (UpdateModeSummaryText is null)
            return;
        string normalized = Engine.UpdateSettings.NormalizeMode(mode);
        UpdateModeSummaryText.Text = normalized switch
        {
            Engine.UpdateSettings.ModePrompt => LocaleTextOr("updateModeSummaryPrompt",
                "有新版本时通知你，由你决定何时安装。",
                "有新版本時通知你，由你決定何時安裝。",
                "Get notified when a new version is available and install it when ready.",
                "新しいバージョンを通知します。インストールのタイミングは選べます。"),
            Engine.UpdateSettings.ModeManual => LocaleTextOr("updateModeSummaryManual",
                "仅在你检查更新时查询新版本。",
                "僅在你檢查更新時查詢新版本。",
                "Only check for updates when you ask.",
                "手動で確認したときだけ更新を探します。"),
            _ => LocaleTextOr("updateModeSummarySilent",
                "后台下载并校验，退出后安装，下次启动生效。",
                "背景下載並驗證，結束後安裝，下次啟動生效。",
                "Download and verify in the background, then install on exit.",
                "バックグラウンドでダウンロードと検証を行い、終了時に更新します。"),
        };
    }

    internal void ExpandOptions()
    {
        if (ManualPreview || LauncherOptions.Visibility == Visibility.Visible)
            return;
        LauncherOptions.Visibility = Visibility.Visible;
        RefreshOptionsLabel();
        UpdateResponsiveLayout();
    }

    private void Options_Click(object sender, RoutedEventArgs args)
    {
        if (ManualPreview) return;
        LauncherOptions.Visibility = LauncherOptions.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        RefreshOptionsLabel();
        UpdateResponsiveLayout();
    }

    private void RefreshOptionsLabel()
    {
        bool expanded = LauncherOptions.Visibility == Visibility.Visible;
        OptionsButton.Background = (Brush)Resources[expanded ? "PaneAccentSoftBrush" : "PaneCommandBrush"];
        OptionsButton.Foreground = (Brush)Resources[expanded ? "PaneOnAccentSoftBrush" : "PaneTextBrush"];
        OptionsButton.BorderBrush = (Brush)Resources[expanded ? "PaneAccentBrush" : "PaneCommandStrokeBrush"];
        string hint = _loc(expanded ? "updatesHideSources" : "updatesShowSources");
        AutomationProperties.SetName(OptionsButton, hint);
        ToolTipService.SetToolTip(OptionsButton, hint);
    }

    internal string ShowPreferenceFailure(Func<string, string> text)
    {
        string message = text("updatePreferenceSaveFailed");
        ShowCheckHint(message);
        return message;
    }

    internal void ShowCheckHint(string hint)
    {
        StatusDetail.Text = hint;
        StatusDetail.Visibility = Visibility.Visible;
    }

    private async void Check_Click(object sender, RoutedEventArgs args)
    {
        if (!ManualPreview)
        {
            CheckRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (_openingReleases) return;
        _openingReleases = true;
        CheckButton.IsEnabled = false;
        bool opened = false;
        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri(PreviewReleasesUrl)); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException or InvalidOperationException) { }
        finally
        {
            _openingReleases = false;
            CheckButton.IsEnabled = _snapshot?.IsWorking != true;
        }
        ShowCheckHint(opened ? _loc("updateNotConfiguredHint") : _loc("accountOpenFailed") + " " + PreviewReleasesUrl);
    }

    private void Install_Click(object sender, RoutedEventArgs args) => InstallRequested?.Invoke(this, EventArgs.Empty);

    private void InstallAnyway_Click(object sender, RoutedEventArgs args) => InstallRequested?.Invoke(this, EventArgs.Empty);

    private void NotesToggle_Click(object sender, RoutedEventArgs args)
    {
        _notesExpanded = !_notesExpanded;
        ApplyState();
        if (_notesExpanded)
            NotesScroller.ChangeView(null, 0, null, true);
    }

    private bool _optionsMotionAttached;

    internal void AnimateEntrance(bool reduceMotion)
    {
        if (!reduceMotion && !_optionsMotionAttached)
        {
            LauncherButtonMotion.AttachFade(LauncherOptions);
            LauncherButtonMotion.AttachFade(InstallButton);
            LauncherButtonMotion.AttachFade(StatusDetail);
            LauncherButtonMotion.AttachFade(ProgressBar);
            _optionsMotionAttached = true;
        }
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
