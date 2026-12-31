using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

internal enum TitleUpdateKind { Launcher, Repositories, Mods, Plugins, Settings }

/// <summary>
/// The title bar and Settings share this task flyout. Only immutable snapshots cross into the
/// presentation layer. No operation is owned by the flyout or stopped on light dismiss.
/// </summary>
internal sealed class LauncherTitleUpdates
{
    private sealed record UpdateLink(TitleUpdateKind Kind, Button Button, TextBlock Label, TextBlock Tip);
    private sealed record Section(StackPanel Root, TextBlock Header, StackPanel List);
    private sealed record TaskRow(Section Owner, Border Card, TextBlock Title, TextBlock Status, TextBlock Detail,
        ProgressBar Bar, Button Cancel, Button Pause, Button Retry);

    private readonly Button _button;
    private readonly FontIcon _more = Icon("\uE712", 16);
    private readonly FontIcon _download = Icon("\uE896", 17);
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _dot;
    private readonly Button _console = ActionButton("ConsoleButton");
    private readonly ProgressRing _progress;
    private readonly TextBlock _percent;
    private readonly bool _reduceMotion;
    private readonly Flyout _flyout = new();
    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Disabled,
    };
    private readonly StackPanel _panel = new() { Spacing = 12, Padding = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _title = Heading(18);
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _clear = ActionButton("TaskCenterClear");
    private readonly Button _settings = ActionButton("TaskCenterUpdates");
    private readonly Button _limit = ActionButton("TaskCenterLimit");
    private readonly MenuFlyout _speeds = new();
    private readonly Section _running, _queued, _recent, _updates;
    private readonly UpdateLink[] _links;
    private readonly Dictionary<string, TaskRow> _rows = new(StringComparer.Ordinal);
    private readonly SolidColorBrush _accent = new(), _muted = new(), _stroke = new(), _fill = new(), _error = new();
    private LauncherDialogTheme _theme;
    private bool _highContrast;
    private int _pendingCount;
    private int _speedLimit;
    private IReadOnlyList<UpdateTaskSnapshot> _tasks = [];
    private IReadOnlyDictionary<string, bool> _pausable = new Dictionary<string, bool>();
    private LauncherText? _text;
    private readonly HashSet<string> _seenErrors = new(StringComparer.Ordinal);

    internal bool HasUnseenFailure { get; private set; }
    internal event Action? FailureVisibilityChanged;
    internal bool IsActivityFlyoutOpen => _flyout.IsOpen;
    internal event Action<TitleUpdateKind>? Requested;
    internal event Action? ClearCompletedRequested;
    internal event Action<string>? CancelTaskRequested;
    internal event Action<string, bool>? PauseTaskRequested;
    internal event Action<int>? SpeedLimitRequested;
    internal event Action<UpdateTaskSnapshot>? RetryRequested;
    internal event Action? ConsoleRequested;

    internal LauncherTitleUpdates(Button button, Brush iconBrush, bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        _button = button;
        _more.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        _more.RenderTransform = new RotateTransform { Angle = 90 };
        _dot = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6, Height = 6, Fill = iconBrush, Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
        };
        _download.Visibility = Visibility.Collapsed;
        _progress = new ProgressRing
        {
            IsIndeterminate = false, IsActive = false, Width = 28, Height = 28,
            Foreground = iconBrush, Visibility = Visibility.Collapsed,
        };
        _percent = new TextBlock
        {
            FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, IsTextScaleFactorEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new Grid { Width = 28, Height = 28, IsHitTestVisible = false,
            Children = { _more, _download, _dot, _progress, _percent } };
        AutomationProperties.SetAccessibilityView(content, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _button.Content = content;
        if (!reduceMotion) LauncherButtonMotion.AttachFade(content, milliseconds: 160);

        AutomationProperties.SetAutomationId(_scroll, "TaskCenterPanel");
        _scroll.Content = _panel;
        _scroll.IsTabStop = false;
        _flyout.Content = _scroll;
        _flyout.Opening += (_, _) =>
        {
            ApplyTheme();
            RenderRows();
            _scroll.ChangeView(null, 0, null, true);
        };
        _flyout.Closed += (_, _) =>
        {
            // Avoid holding live progress animations while the flyout is closed.
            foreach (var row in _rows.Values) row.Bar.IsIndeterminate = false;
            RefreshButton();
        };

        _panel.Children.Add(Header(_title, _console));
        _console.Click += (_, _) =>
        {
            _flyout.Hide();
            ConsoleRequested?.Invoke();
        };
        _empty.Foreground = _muted;
        _panel.Children.Add(_empty);
        _running = AddSection();
        _queued = AddSection();
        _updates = AddSection();
        _recent = AddSection(_clear);
        _settings.Click += (_, _) => Request(TitleUpdateKind.Settings);
        _clear.Click += (_, _) => ClearCompletedRequested?.Invoke();
        _links =
        [
            AddUpdate(TitleUpdateKind.Launcher, "LauncherUpdateChip", "\uE895"),
            AddUpdate(TitleUpdateKind.Repositories, "UpdateChip", "\uE8B7"),
            AddUpdate(TitleUpdateKind.Plugins, "PluginUpdateChip", "\uEA86"),
            AddUpdate(TitleUpdateKind.Mods, "ModUpdateChip", "\uE7FC"),
        ];
        _limit.HorizontalAlignment = HorizontalAlignment.Left;
        _limit.Flyout = _speeds;
        _speeds.Opening += (_, _) =>
        {
            if (_text is null) return;
            _speeds.Items.Clear();
            foreach (int mb in new[] { 0, 1, 2, 5, 10, 20, 50 })
            {
                var choice = new ToggleMenuFlyoutItem { Text = SpeedLabel(_text, mb), IsChecked = _speedLimit == mb };
                choice.Click += (_, _) => SpeedLimitRequested?.Invoke(mb);
                _speeds.Items.Add(choice);
            }
            if (!_highContrast) LauncherDialog.ApplyFlyoutPalette(_speeds, _theme);
        };
        _panel.Children.Add(Header(_limit, _settings));
    }

    private void Request(TitleUpdateKind kind)
    {
        _flyout.Hide();
        Requested?.Invoke(kind);
    }

    private Section AddSection(Button? trailing = null)
    {
        var title = Heading(14);
        var list = new StackPanel { Spacing = 5 };
        var root = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        root.Children.Add(trailing is null ? title : Header(title, trailing));
        root.Children.Add(list);
        // An outgoing card must not be retained by a removal transition during a section change.
        if (!_reduceMotion) LauncherButtonMotion.AttachFade(root);
        _panel.Children.Add(root);
        return new Section(root, title, list);
    }

    private static Grid Header(FrameworkElement title, FrameworkElement trailing)
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(trailing, 1);
        header.Children.Add(title);
        header.Children.Add(trailing);
        return header;
    }

    private UpdateLink AddUpdate(TitleUpdateKind kind, string id, string glyph)
    {
        var label = Heading(14);
        var tip = new TextBlock { FontSize = 12, Foreground = _muted, TextWrapping = TextWrapping.Wrap };
        var words = new StackPanel { Spacing = 2, Children = { label, tip } };
        var line = Header(words, Icon("\uE76C", 11));
        line.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(words, 1);
        Grid.SetColumn((FrameworkElement)line.Children[1], 2);
        line.Children.Add(Icon(glyph, 16));
        var button = ActionButton(id);
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(12, 9, 12, 9);
        button.Content = line;
        button.Click += (_, _) => Request(kind);
        button.Visibility = Visibility.Collapsed;
        _updates.List.Children.Add(button);
        return new UpdateLink(kind, button, label, tip);
    }

    internal void Show(FrameworkElement anchor)
    {
        if (_flyout.IsOpen) { _flyout.Hide(); return; }
        if (anchor.XamlRoot is not { } root || !anchor.IsLoaded) return;
        _scroll.Width = Math.Clamp(root.Size.Width - 80, 240, 360);
        _scroll.MaxHeight = Math.Clamp(root.Size.Height - 112, 130, 460);
        _flyout.Placement = anchor == _button ? FlyoutPlacementMode.BottomEdgeAlignedRight : FlyoutPlacementMode.Bottom;
        _flyout.ShowAt(anchor);
    }

    internal void ApplyAppearance(LauncherPalette palette, bool highContrast, bool rounded)
    {
        _theme = LauncherDialogTheme.FromPalette(palette, rounded);
        _highContrast = highContrast;
        _fill.Color = highContrast ? _theme.Surface : LauncherControlFill.Rest(_theme.IsDark);
        _stroke.Color = highContrast ? _theme.Line : LauncherControlFill.Stroke(_theme.IsDark);
        _muted.Color = _theme.Muted;
        _accent.Color = _theme.Accent;
        var critical = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var value)
            && value is SolidColorBrush brush ? brush.Color : palette.NewBadge;
        _error.Color = highContrast ? _theme.Text : LauncherPalette.ReadableAccent(critical, _theme.Surface, _theme.Text);
        if (_flyout.IsOpen) ApplyTheme();
    }

    private void ApplyTheme()
    {
        if (_highContrast)
        {
            _flyout.ClearValue(Flyout.FlyoutPresenterStyleProperty);
            _scroll.Resources.Clear();
            _scroll.RequestedTheme = ElementTheme.Default;
        }
        else LauncherDialog.ApplyFlyoutPalette(_flyout, _theme);
        LauncherCornerStyle.Sweep(_panel, _theme.Rounded);
    }

    internal void Refresh(LauncherText text, string? version, int repos, int mods,
        bool launcherReady = false, int plugins = 0)
    {
        _text = text;
        _pendingCount = (version != null ? 1 : 0) + repos + plugins + mods;
        _title.Text = text.Get("taskCenterTitle");
        _console.Content = text.Get("consoleHeading");
        _empty.Text = text.Get("taskCenterEmpty");
        _settings.Content = text.Get("taskCenterUpdates");
        _clear.Content = text.Get("taskCenterClear");
        _updates.Header.Text = text.Get("updatesAvailableSection");
        _updates.Root.Visibility = Visible(_pendingCount > 0);
        foreach (var link in _links)
        {
            string? label = link.Kind switch
            {
                TitleUpdateKind.Launcher when version != null && launcherReady => text.Get("launcherUpdateChipReady"),
                TitleUpdateKind.Launcher when version != null => text.Get("launcherUpdateChip"),
                TitleUpdateKind.Repositories when repos > 0 => string.Format(text.Get("portUpdateChip"), repos),
                TitleUpdateKind.Plugins when plugins > 0 => string.Format(text.Get("pluginUpdateChip"), plugins),
                TitleUpdateKind.Mods when mods > 0 => string.Format(text.Get("modUpdateChip"), mods),
                _ => null,
            };
            link.Button.Visibility = Visible(label is not null);
            if (label is null) continue;
            link.Label.Text = label;
            link.Tip.Text = link.Kind switch
            {
                TitleUpdateKind.Launcher when launcherReady => string.Format(text.Get("launcherUpdateChipReadyTip"), version),
                TitleUpdateKind.Launcher => version ?? "",
                TitleUpdateKind.Repositories => text.Get("portUpdateChipTooltip"),
                TitleUpdateKind.Plugins => text.Get("workshopPluginUpdateTitle"),
                _ => text.Get("workshopModUpdateTitle"),
            };
            AutomationProperties.SetName(link.Button, label);
        }
        RefreshButton();
        if (_flyout.IsOpen) RenderRows();
    }

    internal void RefreshActivity(LauncherText text, IReadOnlyList<UpdateTaskSnapshot> tasks,
        IReadOnlyDictionary<string, bool> pausable, int speedLimit)
    {
        _text = text;
        _tasks = tasks;
        _pausable = pausable;
        _speedLimit = speedLimit;
        RefreshButton();
        if (_flyout.IsOpen) RenderRows();
    }

    private void RefreshButton()
    {
        if (_text is not { } text) return;
        int active = _tasks.Count(t => t.IsActive);
        int failed = _tasks.Count(t => t.IsError && !_seenErrors.Contains(t.Id));
        var transfers = _tasks.Where(t => t.IsActive && !t.IsQueued && !t.IsCancelling).ToArray();
        if (HasUnseenFailure != (failed > 0))
        {
            HasUnseenFailure = failed > 0;
            FailureVisibilityChanged?.Invoke();
        }
        _empty.Visibility = Visible(_tasks.Count == 0 && _pendingCount == 0);

        bool running = transfers.Length > 0;
        bool hasUpdate = _pendingCount > 0;
        _more.Visibility = Visible(!running && !hasUpdate);
        _download.Visibility = _dot.Visibility = Visible(!running && hasUpdate);
        _progress.Visibility = Visible(running);
        _progress.IsActive = running;
        _progress.IsIndeterminate = running && transfers.All(t => t.TotalBytes <= 0 && t.Percent <= 0 && !_pausable.GetValueOrDefault(t.Id));
        _percent.Visibility = Visible(running && !_progress.IsIndeterminate);
        if (running)
        {
            _progress.Value = Math.Clamp(transfers.Average(t => t.Percent), 0, 100);
            _percent.Text = $"{_progress.Value:0}%";
        }
        string summary = active > 0 ? string.Format(text.Get("taskCenterRunning"), active)
            : _pendingCount > 0 ? string.Format(text.Get("updatesAvailableSummary"), _pendingCount)
            : failed > 0 ? string.Format(text.Get("taskCenterFailed"), failed) : "";
        string label = $"{text.Get("more")} · {text.Get("taskCenterTitle")} (Ctrl+J) · {text.Get("consoleHeading")}";
        if (summary.Length > 0) label += Environment.NewLine + summary;
        if (_percent.Visibility == Visibility.Visible) label += " · " + _percent.Text;
        if (AutomationProperties.GetName(_button) == label) return;
        AutomationProperties.SetName(_button, label);
        ToolTipService.SetToolTip(_button, label);
    }

    private void RenderRows()
    {
        if (_text is not { } text) return;
        _limit.Content = string.Format(text.Get("taskCenterLimit"), SpeedLabel(text, _speedLimit));
        ToolTipService.SetToolTip(_limit, text.Get("taskCenterLimitHint"));
        var ids = _tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        _seenErrors.IntersectWith(ids);
        foreach (var failed in _tasks.Where(t => t.IsError)) _seenErrors.Add(failed.Id);
        foreach (string id in _rows.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            var stale = _rows[id];
            stale.Owner.List.Children.Remove(stale.Card);
            _rows.Remove(id);
        }

        int running = 0, queued = 0, finished = 0;
        foreach (var task in _tasks)
        {
            var (section, index) = !task.IsActive ? (_recent, finished++)
                : task.IsQueued ? (_queued, queued++) : (_running, running++);
            var target = section.List.Children;
            // A closed Flyout detaches its visual tree. Parent can be null even while
            // the list still owns the card. Never insert an already-owned UIElement.
            if (!_rows.TryGetValue(task.Id, out var row) || row.Owner != section || target.IndexOf(row.Card) != index)
            {
                if (row is not null) row.Owner.List.Children.Remove(row.Card);
                row = CreateRow(task, section);
                target.Insert(index, row.Card);
                _rows[task.Id] = row;
            }
            UpdateRow(row, task, text);
        }
        _running.Root.Visibility = Visible(running > 0);
        _queued.Root.Visibility = Visible(queued > 0);
        _recent.Root.Visibility = Visible(finished > 0);
        _running.Header.Text = string.Format(text.Get("taskCenterRunning"), running);
        _queued.Header.Text = string.Format(text.Get("taskCenterQueued"), queued);
        _recent.Header.Text = text.Get("taskCenterRecent");
    }

    private TaskRow CreateRow(UpdateTaskSnapshot task, Section owner)
    {
        var title = Heading(14);
        var subtitle = new TextBlock { FontSize = 12, Foreground = _muted, TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var cancel = ActionButton("TaskCancel_" + task.Id);
        cancel.Click += (_, _) => CancelTaskRequested?.Invoke(task.Id);
        var pause = ActionButton("TaskPause_" + task.Id);
        pause.Click += (_, _) =>
        {
            if (_pausable.TryGetValue(task.Id, out bool paused)) PauseTaskRequested?.Invoke(task.Id, !paused);
        };
        var retry = ActionButton("TaskRetry_" + task.Id);
        retry.Click += (_, _) =>
        {
            if (_tasks.FirstOrDefault(t => t.Id == task.Id && t.IsError) is not { } current) return;
            _flyout.Hide();
            RetryRequested?.Invoke(current);
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
            Children = { pause, cancel, retry },
        };
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 4, MinHeight = 4, Foreground = _accent };
        var labels = new StackPanel { Spacing = 2, Children = { title, subtitle } };
        var body = new StackPanel { Spacing = 6, Children = { Header(labels, actions), bar, status } };
        var card = new Border
        {
            Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Background = _fill, BorderBrush = _stroke, Child = body,
        };
        AutomationProperties.SetAutomationId(card, "TaskRow_" + task.Id);
        AutomationProperties.SetName(card, task.Title);
        AutomationProperties.SetAccessibilityView(card, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        LauncherCornerStyle.Sweep(card, _theme.Rounded);
        return new TaskRow(owner, card, title, status, subtitle, bar, cancel, pause, retry);
    }

    private void UpdateRow(TaskRow row, UpdateTaskSnapshot task, LauncherText text)
    {
        bool pausable = _pausable.TryGetValue(task.Id, out bool paused);
        row.Title.Text = task.Title;
        row.Cancel.Content = text.Get("updatesCancelTask");
        row.Cancel.Visibility = Visible(task.CanCancel);
        row.Cancel.IsEnabled = !task.IsCancelling;
        row.Pause.Content = text.Get(paused ? "taskCenterResume" : "taskCenterPause");
        row.Pause.Visibility = Visible(pausable && task.IsActive && !task.IsCancelling);
        row.Retry.Content = text.Get(task.IsUpdate && task.Kind == "repo" ? "taskCenterRetry" : "taskCenterReview");
        row.Retry.Visibility = Visible(task.IsError && task.IsUpdate && task.Kind is "repo" or "launcher" or "mod" or "plugin");
        foreach (var action in new[] { row.Cancel, row.Pause, row.Retry })
            if (action.Visibility == Visibility.Visible)
                AutomationProperties.SetName(action, $"{action.Content} {task.Title}");

        bool showProgress = task.IsActive && !task.IsQueued && !task.IsCancelling;
        row.Bar.Visibility = Visible(showProgress);
        row.Bar.IsIndeterminate = showProgress && !paused && task.TotalBytes <= 0 && task.Percent <= 0;
        row.Bar.Value = task.Percent;
        row.Bar.ShowPaused = paused;
        string detail = task.Subtitle;
        if (task.FinishedAt is { } finished)
            detail = $"{finished.ToLocalTime():HH:mm}   {detail}".TrimEnd();
        row.Detail.Text = detail;
        row.Detail.Visibility = Visible(detail.Length > 0);
        row.Status.Foreground = task.IsError ? _error : task.IsCancelled ? _muted : _accent;
        row.Status.Text = task switch
        {
            { IsCancelled: true } => text.Get("consoleStateCancelled"),
            { IsCancelling: true } => text.Get("savesFolderCanceling"),
            { IsQueued: true } => text.Get("updatesQueued"),
            { IsActive: false } => string.IsNullOrWhiteSpace(task.Status)
                ? text.Get(task.IsError ? "updatesActionFailed" : "updatesDone") : task.Status,
            _ when paused => text.Get("taskCenterPaused"),
            _ => ProgressLabel(task, text),
        };
    }

    private static string ProgressLabel(UpdateTaskSnapshot task, LauncherText text)
    {
        var parts = new List<string>(4);
        if (task.Percent > 0 || task.TotalBytes > 0) parts.Add($"{task.Percent:0}%");
        if (task.TotalBytes > 0 && task.BytesReceived < task.TotalBytes)
        {
            parts.Add($"{LauncherPaths.FormatBytes(task.BytesReceived)} / {LauncherPaths.FormatBytes(task.TotalBytes)}");
            if (task.SpeedBytesPerSecond > 0)
            {
                parts.Add(LauncherPaths.FormatBytes((long)task.SpeedBytesPerSecond) + "/s");
                double seconds = Math.Ceiling((task.TotalBytes - task.BytesReceived) / task.SpeedBytesPerSecond);
                if (seconds is > 0 and < 86400)
                    parts.Add(string.Format(text.Get("taskCenterEta"), TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss")));
            }
        }
        else if (task.Status.Length > 0)
            parts.Add(task.Status);
        return parts.Count == 0 ? text.Get("taskCenterWorking") : string.Join("   ", parts);
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private static string SpeedLabel(LauncherText text, int mb) =>
        mb == 0 ? text.Get("taskCenterUnlimited") : $"{mb} MiB/s";

    private static TextBlock Heading(double size) => new()
    {
        FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
    };

    private static Button ActionButton(string id)
    {
        var button = new Button
        {
            FontSize = 13, Padding = new Thickness(9, 4, 9, 4), MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private static FontIcon Icon(string glyph, double size) => new()
    {
        Glyph = glyph, FontSize = size, IsHitTestVisible = false,
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
    };
}
