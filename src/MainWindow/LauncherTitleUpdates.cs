using Windows.ApplicationModel.DataTransfer;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

internal enum TitleUpdateKind { Launcher, Repositories, Mods, Plugins }

/// <summary>
/// Unified title-bar update center:
/// - Single compact pill showing active task progress/speed, or pending update count when idle.
/// - Expandable Flyout listing active/completed tasks (with per-item cancel and cached ProgressBars
///   so bars never flicker or snap backwards) and all available updates (launcher, repos, plugins, mods).
/// </summary>
internal sealed class LauncherTitleUpdates
{
    private sealed record AvailableEntry(TitleUpdateKind Kind, string Id, string Glyph, Button Button, TextBlock Label, TextBlock Tip);
    private sealed class ActivityRow
    {
        public required Border Card { get; init; }
        public required TextBlock Title { get; init; }
        public required TextBlock Subtitle { get; init; }
        public required TextBlock Status { get; init; }
        public required Button StatusButton { get; init; }
        public required ProgressBar Bar { get; init; }
        public required TextBlock Detail { get; init; }
        public required Button CancelButton { get; init; }
        public string FullErrorText { get; set; } = string.Empty;
        public bool IsError { get; set; }
        public long CopiedUntilTick { get; set; }
    }

    private readonly AvailableEntry[] _availableEntries;
    private readonly Button _activityButton;
    private readonly Border _activityGlowBorder;
    private readonly TextBlock _activityLabel;
    private readonly Border _activityProgressTrack;
    private readonly ScaleTransform _activityProgressScale = new() { ScaleX = 0 };
    private readonly Flyout _activityFlyout = new();
    private readonly StackPanel _activeSection = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly StackPanel _activeList = new() { Spacing = 8 };
    private readonly TextBlock _activeHeader = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly Button _clearButton = new() { FontSize = 11, Padding = new Thickness(8, 3, 8, 3), MinHeight = 24 };
    private readonly Border _sectionDivider = new() { Height = 1, Visibility = Visibility.Collapsed };
    private readonly StackPanel _availableSection = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _availableHeader = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly StackPanel _availableList = new() { Spacing = 4 };
    private readonly Dictionary<string, ActivityRow> _rows = new(StringComparer.Ordinal);
    private readonly SolidColorBrush _progressBrush = new();
    private readonly SolidColorBrush _cardBorderBrush = new();
    private readonly SolidColorBrush _cardBgBrush = new();
    private readonly SolidColorBrush _mutedBrush = new();
    private readonly SolidColorBrush _errorBrush = new();
    private readonly SolidColorBrush _glowBrush = new();
    private readonly SolidColorBrush _glowEdgeBrush = new();
    private LauncherDialogTheme _theme;
    private bool _highContrast;
    private readonly ScaleTransform _activityScale = new() { ScaleX = 1, ScaleY = 1 };
    private readonly bool _reduceMotion;
    private Storyboard? _pulseStoryboard;

    private double _width;
    private int _pendingCount;
    private int _activeTaskCount;
    private int _totalTaskCount;
    private double _averagePercent;
    private double _totalSpeedBps;
    private int _failedTaskCount;
    private bool _hasActiveDownload;
    private bool _hasActiveUpdate;
    private string _summary = string.Empty;
    private string _compactSummary = string.Empty;
    private readonly double _activityPadding;
    private const double ActivityIconWidth = 13;
    private const double ActivitySpacing = 5;

    internal Button[] Buttons { get; }
    internal bool IsActivityFlyoutOpen => _activityFlyout.IsOpen;
    internal event Action<TitleUpdateKind>? Requested;
    internal event Action? ClearCompletedRequested;
    internal event Action<string>? CancelTaskRequested;

    internal LauncherTitleUpdates(StackPanel host, Style style, Brush progressBrush, bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        if (!reduceMotion)
            host.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition() };

        _sectionDivider.Background = _cardBorderBrush;

        _availableEntries =
        [
            CreateAvailable(TitleUpdateKind.Launcher, "LauncherUpdateChip", "\uE895"),
            CreateAvailable(TitleUpdateKind.Repositories, "UpdateChip", "\uE8B7"),
            CreateAvailable(TitleUpdateKind.Plugins, "PluginUpdateChip", "\uEA86"),
            CreateAvailable(TitleUpdateKind.Mods, "ModUpdateChip", "\uE7FC"),
        ];

        var activityFill = new Border
        {
            Height = 2,
            Background = progressBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransformOrigin = new(0, 0.5),
            RenderTransform = _activityProgressScale,
        };
        _activityProgressTrack = new Border
        {
            Height = 2,
            Margin = new Thickness(0, 1, 0, -2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Child = activityFill,
        };
        AutomationProperties.SetAccessibilityView(_activityProgressTrack, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        _activityLabel = new TextBlock
        {
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var downloadIcon = Icon("\uE896", ActivityIconWidth);
        downloadIcon.Width = ActivityIconWidth;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = ActivitySpacing,
            Children = { downloadIcon, _activityLabel },
        };
        _activityGlowBorder = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1.5),
            BorderBrush = _glowEdgeBrush,
            Background = _glowBrush,
            Margin = new Thickness(-4, -3, -4, -3),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(_activityGlowBorder, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        _activityButton = new Button
        {
            Style = style,
            Visibility = Visibility.Collapsed,
            RenderTransformOrigin = new(0.5, 0.5),
            RenderTransform = _activityScale,
            Content = new Grid { Children = { _activityGlowBorder, row, _activityProgressTrack } },
        };
        AutomationProperties.SetAutomationId(_activityButton, "UpdateActivityChip");
        host.Children.Add(_activityButton);
        // FocusFrost later moves this padding into an inner presenter.
        _activityPadding = _activityButton.Padding.Left + _activityButton.Padding.Right;
        if (!reduceMotion) LauncherButtonMotion.AttachFade(_activityButton);

        var activeHeaderGrid = new Grid { ColumnSpacing = 8 };
        activeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        activeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _activeHeader.VerticalAlignment = VerticalAlignment.Center;
        _clearButton.Click += (_, _) => ClearCompletedRequested?.Invoke();
        Grid.SetColumn(_clearButton, 1);
        activeHeaderGrid.Children.Add(_activeHeader);
        activeHeaderGrid.Children.Add(_clearButton);
        _activeSection.Children.Add(activeHeaderGrid);
        _activeSection.Children.Add(_activeList);

        _availableSection.Children.Add(_availableHeader);
        _availableSection.Children.Add(_availableList);

        var flyoutBody = new StackPanel
        {
            Width = 350,
            Spacing = 10,
            Children = { _activeSection, _sectionDivider, _availableSection },
        };
        _activityFlyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        _activityFlyout.Content = new ScrollViewer
        {
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = flyoutBody,
        };
        _activityButton.Flyout = _activityFlyout;

        Buttons = [_activityButton];

        AvailableEntry CreateAvailable(TitleUpdateKind kind, string id, string glyph)
        {
            var label = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var tip = new TextBlock
            {
                FontSize = 11,
                Foreground = _mutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { label, tip } };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = Icon(glyph, 14);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var chevron = Icon("\uE76C", 10);
            chevron.Foreground = _mutedBrush;
            chevron.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(textStack, 1);
            Grid.SetColumn(chevron, 2);
            grid.Children.Add(icon);
            grid.Children.Add(textStack);
            grid.Children.Add(chevron);

            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = _cardBorderBrush,
                Background = _cardBgBrush,
                Content = grid,
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += (_, _) =>
            {
                if (_activityFlyout.IsOpen) _activityFlyout.Hide();
                Requested?.Invoke(kind);
            };
            _availableList.Children.Add(button);
            return new AvailableEntry(kind, id, glyph, button, label, tip);
        }
    }

    internal void ApplyAppearance(LauncherPalette palette, bool highContrast, bool rounded)
    {
        var theme = LauncherDialogTheme.FromPalette(palette, rounded);
        if (_theme == theme && _highContrast == highContrast) return;
        _theme = theme;
        _highContrast = highContrast;

        // The title chip uses the badge ink. The flyout needs contrast against its own surface.
        _cardBgBrush.Color = highContrast ? theme.Surface : LauncherControlFill.Rest(theme.IsDark);
        _cardBorderBrush.Color = highContrast ? theme.Line : LauncherControlFill.Stroke(theme.IsDark);
        _mutedBrush.Color = theme.Muted;
        _progressBrush.Color = theme.Accent;
        _glowEdgeBrush.Color = theme.Accent;
        _glowBrush.Color = LauncherPalette.WithAlpha(theme.Accent, 56);
        var critical = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var value)
            && value is SolidColorBrush brush ? brush.Color : palette.NewBadge;
        _errorBrush.Color = highContrast ? theme.Text : LauncherPalette.ReadableAccent(critical, theme.Surface, theme.Text);

        // This flyout has a separate resource scope and reuses the same rows across theme changes.
        if (highContrast)
        {
            _pulseStoryboard?.Stop();
            _activityFlyout.ClearValue(Flyout.FlyoutPresenterStyleProperty);
            if (_activityFlyout.Content is FrameworkElement content)
            {
                content.Resources.Clear();
                content.RequestedTheme = ElementTheme.Default;
            }
        }
        else
        {
            LauncherDialog.ApplyFlyoutPalette(_activityFlyout, theme);
        }
        LauncherCornerStyle.Sweep(_activeSection, rounded);
        LauncherCornerStyle.Sweep(_availableSection, rounded);
        LauncherCornerStyle.Apply(_activityGlowBorder, Border.CornerRadiusProperty, new CornerRadius(5), rounded);
        LauncherCornerStyle.Apply(_activityButton, Control.CornerRadiusProperty, new CornerRadius(4), rounded);
    }

    internal void Refresh(LauncherText text, string? version, int repos, int mods,
        double? launcherProgress = null, bool launcherReady = false, int plugins = 0)
    {
        bool downloading = version != null && launcherProgress.HasValue && !launcherReady;
        int count = 0;

        foreach (var entry in _availableEntries)
        {
            string? label = entry.Kind switch
            {
                TitleUpdateKind.Launcher when version != null && downloading =>
                    string.Format(text.Get("launcherUpdateChipDownloading"), (int)Math.Clamp(launcherProgress!.Value, 0, 100)),
                TitleUpdateKind.Launcher when version != null && launcherReady =>
                    text.Get("launcherUpdateChipReady"),
                TitleUpdateKind.Launcher when version != null => text.Get("launcherUpdateChip"),
                TitleUpdateKind.Repositories when repos > 0 => string.Format(text.Get("portUpdateChip"), repos),
                TitleUpdateKind.Plugins when plugins > 0 => string.Format(text.Get("pluginUpdateChip"), plugins),
                TitleUpdateKind.Mods when mods > 0 => string.Format(text.Get("modUpdateChip"), mods),
                _ => null,
            };
            entry.Button.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
            if (label is null) continue;
            count++;
            string tip = entry.Kind switch
            {
                TitleUpdateKind.Launcher when downloading =>
                    string.Format(text.Get("launcherUpdateChipDownloadingTip"), version, (int)Math.Clamp(launcherProgress!.Value, 0, 100)),
                TitleUpdateKind.Launcher when launcherReady =>
                    string.Format(text.Get("launcherUpdateChipReadyTip"), version),
                TitleUpdateKind.Launcher => version ?? string.Empty,
                TitleUpdateKind.Repositories => text.Get("portUpdateChipTooltip"),
                TitleUpdateKind.Plugins => text.Get("workshopPluginUpdateTitle"),
                _ => text.Get("workshopModUpdateTitle"),
            };
            entry.Label.Text = label;
            entry.Tip.Text = tip;
            entry.Tip.Visibility = string.IsNullOrWhiteSpace(tip) ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(entry.Button, label);
        }

        _pendingCount = (version != null ? 1 : 0) + repos + plugins + mods;
        _availableHeader.Text = text.Get("updatesAvailableSection");
        _availableSection.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateUnifiedBar(text);
    }

    internal void RefreshActivity(LauncherText text, IReadOnlyList<UpdateTaskSnapshot> tasks,
        int activeCount, double averagePercent, double totalSpeedBps)
    {
        _activeTaskCount = activeCount;
        _totalTaskCount = tasks.Count;
        _averagePercent = averagePercent;
        _totalSpeedBps = totalSpeedBps;
        _failedTaskCount = tasks.Count(t => !t.IsActive && t.IsError);
        _hasActiveDownload = tasks.Any(t => t.IsActive && !t.IsUpdate);
        _hasActiveUpdate = tasks.Any(t => t.IsActive && t.IsUpdate);

        string headerKey = (_hasActiveDownload, _hasActiveUpdate) switch
        {
            (true, false) => "updatesActivityTitleDownload",
            (true, true) => "updatesActivityTitleMixed",
            _ => "updatesActivityTitle",
        };
        _activeHeader.Text = text.Get(headerKey);
        _clearButton.Content = text.Get("updatesClearCompleted");
        bool hasCompleted = tasks.Any(t => !t.IsActive);
        _clearButton.Visibility = hasCompleted ? Visibility.Visible : Visibility.Collapsed;
        _activeSection.Visibility = tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Reuse existing row controls by task id so ProgressBar animations never reset/flicker.
        var aliveIds = new HashSet<string>(tasks.Select(t => t.Id), StringComparer.Ordinal);
        foreach (var staleId in _rows.Keys.Where(id => !aliveIds.Contains(id)).ToList())
        {
            _activeList.Children.Remove(_rows[staleId].Card);
            _rows.Remove(staleId);
        }

        for (int i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (!_rows.TryGetValue(task.Id, out var row))
            {
                row = CreateActivityRow(task, text);
                _rows[task.Id] = row;
                _activeList.Children.Insert(Math.Min(i, _activeList.Children.Count), row.Card);
            }
            UpdateActivityRow(row, task, text);
        }

        UpdateUnifiedBar(text);
    }

    private ActivityRow CreateActivityRow(UpdateTaskSnapshot task, LauncherText text)
    {
        var card = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _cardBorderBrush,
            Background = _cardBgBrush,
        };

        var stack = new StackPanel { Spacing = 4 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = Icon(task.Kind == "repo" ? "\uE8B7" : "\uE7FC", 13);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Foreground = _mutedBrush;
        header.Children.Add(icon);

        var title = new TextBlock
        {
            Text = task.Title,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var subtitle = new TextBlock
        {
            Text = task.Subtitle,
            FontSize = 10.5,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = string.IsNullOrWhiteSpace(task.Subtitle) ? Visibility.Collapsed : Visibility.Visible,
        };
        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { title, subtitle } };
        Grid.SetColumn(titleStack, 1);
        header.Children.Add(titleStack);

        var status = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            MaxWidth = 115,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var statusButton = new Button
        {
            Padding = new Thickness(4, 2, 4, 2),
            MinHeight = 0,
            MinWidth = 0,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Content = status,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(statusButton, 2);
        header.Children.Add(statusButton);

        string taskId = task.Id;
        var cancelButton = new Button
        {
            Content = text.Get("updatesCancelTask"),
            FontSize = 10.5,
            MinHeight = 22,
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(cancelButton, $"{text.Get("updatesCancelTask")} · {task.Title}");
        cancelButton.Click += (_, _) => CancelTaskRequested?.Invoke(taskId);
        Grid.SetColumn(cancelButton, 3);
        header.Children.Add(cancelButton);

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            MinHeight = 3,
            Height = 3,
            Foreground = _progressBrush,
        };
        var detail = new TextBlock
        {
            FontSize = 10,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        stack.Children.Add(header);
        stack.Children.Add(bar);
        stack.Children.Add(detail);
        card.Child = stack;
        LauncherCornerStyle.Sweep(card, _theme.Rounded);
        var row = new ActivityRow
        {
            Card = card,
            Title = title,
            Subtitle = subtitle,
            Status = status,
            StatusButton = statusButton,
            Bar = bar,
            Detail = detail,
            CancelButton = cancelButton,
        };
        statusButton.Click += (_, _) =>
        {
            if (!row.IsError || string.IsNullOrWhiteSpace(row.FullErrorText))
                return;
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(row.FullErrorText);
                Clipboard.SetContent(pkg);
                row.CopiedUntilTick = Environment.TickCount64 + 1500;
                row.Status.Text = "已复制";
            }
            catch (Exception)
            {
                // Ignore clipboard lock errors from other apps.
            }
        };
        return row;
    }

    private static string? ExtractSizeRatio(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(
            status,
            @"\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)\s*/\s*\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Value : null;
    }

    private void UpdateActivityRow(ActivityRow row, UpdateTaskSnapshot task, LauncherText text)
    {
        if (row.Title.Text != task.Title) row.Title.Text = task.Title;

        string rightText;
        if (task.IsActive)
        {
            if (task.IsCancelling)
                rightText = text.Get("savesFolderCanceling");
            else
            {
                bool hasProgress = task.TotalBytes > 0 || task.Percent > 0;
                string pct = hasProgress ? $"{(int)Math.Clamp(Math.Round(task.Percent), 0, 100)}%" : string.Empty;
                string spd = task.SpeedBytesPerSecond > 0 ? FormatSpeed(task.SpeedBytesPerSecond) : string.Empty;
                if (hasProgress || spd.Length > 0)
                    rightText = string.Join(" · ", new[] { pct, spd }.Where(s => !string.IsNullOrWhiteSpace(s)));
                else
                    rightText = text.Get("updatesQueued");
            }

            // Show "downloaded / total" directly in the subtitle slot instead of repeating the repo/filename.
            string sub = task.TotalBytes > 0
                ? $"{LauncherPaths.FormatBytes(task.BytesReceived)} / {LauncherPaths.FormatBytes(task.TotalBytes)}"
                : ExtractSizeRatio(task.Status) ?? task.Subtitle;
            if (row.Subtitle.Text != sub) row.Subtitle.Text = sub;
            row.Subtitle.Visibility = string.IsNullOrWhiteSpace(sub) ? Visibility.Collapsed : Visibility.Visible;

            row.IsError = false;
            row.FullErrorText = string.Empty;
            row.StatusButton.IsHitTestVisible = false;
            ToolTipService.SetToolTip(row.StatusButton, null);
            row.Status.Foreground = _progressBrush;
            row.Status.Opacity = _highContrast ? 1 : 0.9;
            row.CancelButton.Visibility = Visibility.Visible;
            row.CancelButton.IsEnabled = !task.IsCancelling;
            row.Bar.Visibility = Visibility.Visible;
            bool indeterminate = task.Percent <= 0 && task.TotalBytes <= 0;
            if (row.Bar.IsIndeterminate != indeterminate)
                row.Bar.IsIndeterminate = indeterminate;
            if (!indeterminate)
            {
                double nextVal = Math.Clamp(task.Percent, 0, 100);
                if (Math.Abs(row.Bar.Value - nextVal) > 0.1)
                    row.Bar.Value = nextVal;
            }
            row.Detail.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (row.Subtitle.Text != task.Subtitle) row.Subtitle.Text = task.Subtitle;
            row.Subtitle.Visibility = string.IsNullOrWhiteSpace(task.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
            rightText = string.IsNullOrWhiteSpace(task.Status)
                ? text.Get(task.IsError ? "updatesActionFailed" : "updatesDone")
                : task.Status;
            row.IsError = task.IsError;
            if (task.IsError)
            {
                row.FullErrorText = $"{task.Title}\n{task.Subtitle}\n{rightText}";
                row.StatusButton.IsHitTestVisible = true;
                ToolTipService.SetToolTip(row.StatusButton, $"点击复制报错：\n{rightText}");
                if (Environment.TickCount64 < row.CopiedUntilTick)
                    rightText = "已复制";
            }
            else
            {
                row.FullErrorText = string.Empty;
                row.StatusButton.IsHitTestVisible = false;
                ToolTipService.SetToolTip(row.StatusButton, null);
            }
            row.Status.Foreground = task.IsError ? _errorBrush : _progressBrush;
            row.Status.FontWeight = task.IsError ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            row.Status.Opacity = 1;
            row.CancelButton.Visibility = Visibility.Collapsed;
            row.Bar.Visibility = Visibility.Collapsed;
            row.Detail.Visibility = Visibility.Collapsed;
        }

        if (row.Status.Text != rightText) row.Status.Text = rightText;
    }

    private void UpdateUnifiedBar(LauncherText text)
    {
        bool showActive = _totalTaskCount > 0;
        bool showAvailable = _availableSection.Visibility == Visibility.Visible;
        _sectionDivider.Visibility = showActive && showAvailable ? Visibility.Visible : Visibility.Collapsed;

        if (!showActive && !showAvailable)
        {
            _summary = string.Empty;
            _activityButton.Visibility = Visibility.Collapsed;
            _activityProgressTrack.Visibility = Visibility.Collapsed;
            _activityProgressScale.ScaleX = 0;
            if (_activityFlyout.IsOpen) _activityFlyout.Hide();
            return;
        }

        _activityButton.Visibility = Visibility.Visible;
        string summary;
        if (_activeTaskCount > 0)
        {
            string speed = _totalSpeedBps > 0 ? " · " + FormatSpeed(_totalSpeedBps) : string.Empty;
            string summaryKey = (_hasActiveDownload, _hasActiveUpdate) switch
            {
                (true, false) => "updatesActivitySummaryDownload",
                (true, true) => "updatesActivitySummaryMixed",
                _ => "updatesActivitySummary",
            };
            summary = string.Format(text.Get(summaryKey), _activeTaskCount, (int)Math.Clamp(Math.Round(_averagePercent), 0, 100)) + speed;
            _activityProgressTrack.Visibility = Visibility.Visible;
            _activityProgressScale.ScaleX = Math.Clamp(_averagePercent / 100d, 0, 1);
        }
        else if (_pendingCount > 0)
        {
            summary = string.Format(text.Get("updatesAvailableSummary"), _pendingCount);
            _activityProgressTrack.Visibility = Visibility.Collapsed;
            _activityProgressScale.ScaleX = 0;
        }
        else
        {
            summary = _failedTaskCount > 0
                ? string.Format(text.Get("updatesActivityCompletedWithErrors"), _totalTaskCount - _failedTaskCount, _failedTaskCount)
                : string.Format(text.Get("updatesActivityCompleted"), _totalTaskCount);
            _activityProgressTrack.Visibility = Visibility.Collapsed;
            _activityProgressScale.ScaleX = 0;
        }

        if (_summary == summary) return;
        _summary = summary;
        _compactSummary = _activeTaskCount > 0
            ? $"{(int)Math.Clamp(Math.Round(_averagePercent), 0, 100)}%"
            : _pendingCount > 0 ? _pendingCount.ToString() : string.Empty;
        string title = text.Get("updatesActivityTitleMixed");
        AutomationProperties.SetName(_activityButton, $"{title} · {summary}");
        ToolTipService.SetToolTip(_activityButton, $"{title}\n{summary}");
        Layout(_width);
    }

    internal void PulseAttention()
    {
        if (_reduceMotion || _highContrast || _activityButton.Visibility != Visibility.Visible)
            return;
        _pulseStoryboard?.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var sb = new Storyboard();

        foreach (string prop in new[] { "ScaleX", "ScaleY" })
        {
            var anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 1.0 });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(200), Value = 1.18, EasingFunction = ease });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(420), Value = 1.0, EasingFunction = ease });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(680), Value = 1.14, EasingFunction = ease });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(920), Value = 1.0, EasingFunction = ease });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(1200), Value = 1.10, EasingFunction = ease });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(1500), Value = 1.0, EasingFunction = ease });
            Storyboard.SetTarget(anim, _activityScale);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }

        var glow = new DoubleAnimationUsingKeyFrames();
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 0.0 });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(200), Value = 0.95, EasingFunction = ease });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(450), Value = 0.15, EasingFunction = ease });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(720), Value = 0.95, EasingFunction = ease });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(980), Value = 0.15, EasingFunction = ease });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(1240), Value = 0.85, EasingFunction = ease });
        glow.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(1750), Value = 0.0, EasingFunction = ease });
        Storyboard.SetTarget(glow, _activityGlowBorder);
        Storyboard.SetTargetProperty(glow, "Opacity");
        sb.Children.Add(glow);

        _pulseStoryboard = sb;
        sb.Begin();
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / (1024 * 1024):0.0} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:0} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }

    private static FontIcon Icon(string glyph, double size) => new()
    {
        Glyph = glyph,
        FontSize = size,
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
    };

    internal void Layout(double width)
    {
        _width = width;
        if (_activityButton.Visibility != Visibility.Visible) return;

        // Shell reserves the icon even when the navigation consumes the rest of this column.
        _activityButton.MaxWidth = Math.Max(_activityButton.MinWidth, width);
        double labelBudget = width - _activityPadding - ActivityIconWidth - ActivitySpacing;
        _activityLabel.Visibility = Visibility.Visible;
        if (!Fits(_summary) && !Fits(_compactSummary))
            _activityLabel.Visibility = Visibility.Collapsed;

        bool Fits(string value)
        {
            if (value.Length == 0 || labelBudget <= 0) return false;
            _activityLabel.Text = value;
            _activityLabel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(_activityLabel.DesiredSize.Width) <= labelBudget;
        }
    }
}
