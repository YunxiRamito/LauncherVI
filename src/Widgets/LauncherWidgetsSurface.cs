using System.Globalization;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Built-in responsive WinUI 3 widgets surface hosted in <c>PluginSurfaceHost</c>.
/// Renders:
/// 1) PortWatch Playability leaderboard (leader score, two compact rows and a live viewer count)
/// 2) Plugin-contributed widgets rendered via <see cref="UiNodeRenderer"/>
///
/// Supports direct dragging (when layout is unlocked), normalized ratio persistence in
/// <c>widgets.json</c>, and responsive width/position scaling from default 839×472 up to
/// 1707×912+ maximized windows.
/// </summary>
internal sealed partial class LauncherWidgetsSurface : Grid
{
    internal const string PlayabilityCardKey = "builtin/playability";

    private const double OuterPaddingX = 24;
    private const double OuterPaddingTop = 16;
    private const double BottomReserved = 188;
    private const double CardGap = 12;

    private readonly Canvas _stage = new();
    internal IEnumerable<FrameworkElement> Cards => _stage.Children.OfType<FrameworkElement>();
    internal IEnumerable<StackPanel> BodiesFor(string pluginId) =>
        _pluginCards.Values.Where(entry => entry.Contribution.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase)
            && entry.Card.Visibility == Visibility.Visible && entry.Body.IsLoaded).Select(entry => entry.Body);
    private readonly Border _playabilityCard;
    private readonly StackPanel _playabilityBody = new() { Spacing = 5 };
    private readonly Dictionary<string, PluginCardEntry> _pluginCards = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<PortWatchSnapshot> _getSnapshot;
    private readonly Func<string, Brush> _brush;
    private readonly Func<IReadOnlyList<HostWidgetContribution>> _getPluginWidgets;
    private readonly Func<string, IPluginSettings>? _getPluginSettings;
    private readonly Func<ILauncherInfo>? _getLauncherInfo;
    private readonly Func<string, string>? _getLauncherText;

    private LauncherWidgetSettings _settings;
    private string _language;
    private string _playabilityStructureKey = string.Empty;
    private bool _compactPodium;
    private TextBlock? _playabilityLiveBlock;

    private readonly Func<bool> _motionEnabled;
    private readonly Action<string> _playSound;
    private readonly Action<FlyoutBase>? _prepareFlyout;
    private readonly Func<bool> _isDark;
    private readonly Func<bool> _isHighContrast;
    private readonly Func<bool>? _isSeamless;
    private readonly SolidColorBrush _playabilityShade = new(Microsoft.UI.Colors.Transparent);
    private readonly Func<System.Net.Http.HttpClient>? _createHttpClient;
    private readonly Func<string>? _activePack;
    private readonly Func<string, string, CancellationToken, Task<byte[]?>>? _readFont;
    private int _zCounter = 10;

    public LauncherWidgetsSurface(
        Func<PortWatchSnapshot> getSnapshot,
        string initialLanguage,
        Func<string, Brush> brush,
        Func<IReadOnlyList<HostWidgetContribution>> getPluginWidgets,
        Func<string, IPluginSettings>? getPluginSettings = null,
        Func<ILauncherInfo>? getLauncherInfo = null,
        Func<string, string>? getLauncherText = null, Func<bool>? motionEnabled = null,
        Action<string>? playSound = null,
        Action<FlyoutBase>? prepareFlyout = null,
        Func<bool>? isDark = null,
        Func<bool>? isHighContrast = null,
        Func<System.Net.Http.HttpClient>? createHttpClient = null,
        Func<string>? activePack = null,
        Func<string, string, CancellationToken, Task<byte[]?>>? readFont = null,
        Func<bool>? isSeamless = null)
    {
        _playSound = playSound ?? (_ => { });
        _motionEnabled = motionEnabled ?? (() => true);
        _prepareFlyout = prepareFlyout;
        _isDark = isDark ?? (() => true);
        _isHighContrast = isHighContrast ?? (() => new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast);
        _createHttpClient = createHttpClient;
        _activePack = activePack;
        _readFont = readFont;
        _isSeamless = isSeamless;
        Unloaded += (_, _) =>
        {
            foreach (var item in _pluginCards.Values)
                ReleaseView(item);
        };
        _getSnapshot = getSnapshot;
        _language = string.IsNullOrWhiteSpace(initialLanguage) ? "zh-CN" : initialLanguage;
        _brush = brush;
        _getPluginWidgets = getPluginWidgets;
        _getPluginSettings = getPluginSettings;
        _getLauncherInfo = getLauncherInfo;
        _getLauncherText = getLauncherText;
        _settings = LauncherWidgetSettingsStore.Load();

        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = null; // Pass clicks through empty areas to launcher controls underneath.

        _playabilityCard = CreateCard(PlayabilityCardKey, _playabilityBody);

        _playabilityFrame.Child = _playabilityCard;
        _stage.Children.Add(_playabilityFrame);
        Children.Add(_stage);

        SizeChanged += (_, _) => ApplyResponsiveLayout();
        Loaded += (_, _) =>
        {
            RefreshContent();
            ApplyResponsiveLayout();
        };
    }

    public void RefreshContent() => RefreshContent(forceRebuild: false, refreshPlugins: true);

    public void RefreshPortWatch() => RefreshContent(forceRebuild: false, refreshPlugins: false);

    public void RefreshContent(bool forceRebuild, bool refreshPlugins = true)
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() => RefreshContent(forceRebuild, refreshPlugins));
            return;
        }

        UpdateCardContextMenu(_playabilityCard, PlayabilityCardKey);
        RefreshHomeSurfaces();

        var prevPlayabilityVis = _playabilityCard.Visibility;
        bool layoutDirty = forceRebuild;

        _playabilityCard.Visibility = _settings.EnablePlayability ? Visibility.Visible : Visibility.Collapsed;
        if (_playabilityCard.Visibility != prevPlayabilityVis)
        {
            _playabilityFrame.Visibility = _playabilityCard.Visibility;
            SkinWidgetPositionChanged?.Invoke();
            layoutDirty = true;
        }

        if (_settings.EnablePlayability)
            layoutDirty |= RenderPlayabilityCard(forceRebuild);

        if (refreshPlugins || forceRebuild)
            layoutDirty |= SyncPluginWidgetCards(forceRebuild);

        if (layoutDirty)
            ApplyResponsiveLayout();
    }

    public void ReloadSettings()
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ReloadSettings);
            return;
        }

        _settings = LauncherWidgetSettingsStore.Load();
        RefreshContent(forceRebuild: true, refreshPlugins: true);
        SkinWidgetPositionChanged?.Invoke();
    }

    internal event Action? LayoutReset;
    internal event Action? CardBoundsChanged;

    // Both widget cards and the dock write to the same file. Keep this snapshot
    // in sync so a subsequent card drag does not discard the new dock position.
    internal void SyncWidgetSettings(LauncherWidgetSettings settings) => _settings = settings;

    public void ResetLayout()
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ResetLayout);
            return;
        }

        if (!LauncherWidgetSettingsStore.ResetPositions(out var saved)) return;
        _settings = saved;
        LayoutReset?.Invoke();
        ApplyResponsiveLayout();
        SkinWidgetPositionChanged?.Invoke();
    }

    public void SetLanguage(string lang)
    {
        string normalized = string.IsNullOrWhiteSpace(lang) ? "zh-CN" : lang.Trim();
        if (string.Equals(_language, normalized, StringComparison.Ordinal))
            return;
        _language = normalized;
        RefreshContent();
    }

    private Border CreateCard(string cardKey, StackPanel body)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 11, 14, 12),
            Child = body,
        };
        ApplyCardCorners(card);
        ApplyCardBrushes(card);
        UpdateCardContextMenu(card, cardKey);

        card.SizeChanged += (_, _) => CardBoundsChanged?.Invoke();
        bool podium = ReferenceEquals(body, _playabilityBody);
        var frame = podium ? _playabilityFrame : card;
        Point start = default, shift = default;
        double scale = 1;
        _ = new WidgetHoldGesture(card, card, _stage,
            source => !_settings.LockLayout && !IsInsideInteractiveControl(source, card),
            _motionEnabled, _playSound,
            begin: () =>
            {
                start = new Point(Canvas.GetLeft(frame), Canvas.GetTop(frame));
                if (podium)
                {
                    _draggingPlayability = true;
                    var adjustment = frame.RenderTransform as CompositeTransform;
                    shift = adjustment?.TransformPoint(default) ?? default;
                    scale = adjustment?.ScaleX ?? 1;
                }
                Canvas.SetZIndex(frame, ++_zCounter);
            },
            move: delta =>
            {
                var pos = ClampPosition(card, start.X + shift.X + delta.X, start.Y + shift.Y + delta.Y, scale);
                PlaceCard(frame, new Point(pos.X - shift.X, pos.Y - shift.Y));
            },
            end: save =>
            {
                if (podium) _draggingPlayability = false;
                if (save && !_settings.LockLayout)
                {
                    // A manual drag takes over from both the XML anchor and an
                    // editor offset. Persist the visible position exactly once.
                    if (podium)
                        PlaceCard(frame, ClampPosition(card, Canvas.GetLeft(frame) + shift.X, Canvas.GetTop(frame) + shift.Y));
                    SaveCardPosition(card, cardKey);
                }
                else if (podium && _widgetAnchor is null && !HasManualWidgetPosition)
                {
                    // A theme may have been detached while a pointer was held.
                    PlaceCard(frame, ClampPosition(card, OuterPaddingX, OuterPaddingTop));
                }
                else PlaceCard(frame, start);
            });

        return card;
    }

    private void UpdateCardContextMenu(Border card, string cardKey)
    {
        string lockText = PortWatchStrings.Pick(_language, _settings.LockLayout ? "unlockLayout" : "lockLayout");
        string hideText = PortWatchStrings.Pick(_language, "hideWidget");
        string resetText = PortWatchStrings.Pick(_language, "resetLayout");

        if (card.ContextFlyout is MenuFlyout existing &&
            existing.Items.Count >= 3 &&
            existing.Items[0] is MenuFlyoutItem existingLock &&
            existing.Items[1] is MenuFlyoutItem existingHide &&
            existing.Items[2] is MenuFlyoutItem existingReset)
        {
            existingLock.Text = lockText;
            existingHide.Text = hideText;
            existingReset.Text = resetText;
            return;
        }

        var menu = new MenuFlyout();
        var lockItem = new MenuFlyoutItem { Text = lockText };
        lockItem.Click += (_, _) => ToggleLockLayout();
        var hideItem = new MenuFlyoutItem { Text = hideText };
        hideItem.Click += (_, _) => HideCard(cardKey);
        var resetItem = new MenuFlyoutItem { Text = resetText };
        resetItem.Click += (_, _) => ResetLayout();
        menu.Items.Add(lockItem);
        menu.Items.Add(hideItem);
        menu.Items.Add(resetItem);
        menu.Opening += (_, _) =>
        {
            lockItem.Text = PortWatchStrings.Pick(_language, _settings.LockLayout ? "unlockLayout" : "lockLayout");
            _prepareFlyout?.Invoke(menu);
        };
        card.ContextFlyout = menu;
    }

    private void ToggleLockLayout()
    {
        if (!LauncherWidgetSettingsStore.Update(current => current.LockLayout = !_settings.LockLayout, out var saved)) return;
        _settings = saved;
        LayoutReset?.Invoke();
        RefreshContent(forceRebuild: false, refreshPlugins: false);
    }

    private void HideCard(string cardKey)
    {
        if (!LauncherWidgetSettingsStore.Update(current =>
        {
            if (string.Equals(cardKey, PlayabilityCardKey, StringComparison.OrdinalIgnoreCase))
                current.EnablePlayability = false;
            else
                current.SetPluginWidgetEnabled(cardKey, false);
        }, out var saved)) return;
        _settings = saved;
        RefreshContent(forceRebuild: true, refreshPlugins: true);
    }

    internal static bool IsInsideInteractiveControl(DependencyObject? source, DependencyObject stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is ButtonBase or TextBox or ToggleSwitch or Slider or ComboBox)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void SaveCardPosition(Border card, string cardKey)
    {
        double stageW = ActualWidth > 0 ? ActualWidth : 839;
        double stageH = ActualHeight > 0 ? ActualHeight : 472;
        double cardW = card.Width > 0 ? card.Width : 280;
        double cardH = card.ActualHeight > 0 ? card.ActualHeight : 120;
        double maxX = Math.Max(1, stageW - cardW - OuterPaddingX);
        double maxY = Math.Max(1, MaxTopForCard(stageH, cardH) - OuterPaddingTop);
        var frame = card == _playabilityCard ? _playabilityFrame : card;
        double x = Canvas.GetLeft(frame);
        double y = Canvas.GetTop(frame);
        if (double.IsNaN(x)) x = OuterPaddingX;
        if (double.IsNaN(y)) y = OuterPaddingTop;

        var position = new WidgetCardPosition
        {
            Custom = true,
            XRatio = Math.Clamp((x - OuterPaddingX) / maxX, 0, 1),
            YRatio = Math.Clamp((y - OuterPaddingTop) / maxY, 0, 1),
        };
        if (!LauncherWidgetSettingsStore.Update(current => current.Positions[cardKey] = position, out var saved))
        {
            ApplyResponsiveLayout();
            return;
        }
        _settings = saved;
        if (card == _playabilityCard)
        {
            UpdatePlayabilityShade();
            SkinWidgetPositionChanged?.Invoke();
        }
        CardBoundsChanged?.Invoke();
    }

    private bool RenderPlayabilityCard(bool forceRebuild)
    {
        var snap = _getSnapshot();
        bool hasLive = snap.LiveViewers is int live && live > 0;
        string structureKey = BuildPlayabilityStructureKey(snap, hasLive);

        if (!forceRebuild &&
            string.Equals(structureKey, _playabilityStructureKey, StringComparison.Ordinal) &&
            _playabilityBody.Children.Count > 0)
        {
            if (hasLive && _playabilityLiveBlock is not null)
            {
                string formatted = string.Format(
                    CultureInfo.CurrentCulture,
                    PortWatchStrings.Pick(_language, "watchingFormat"),
                    snap.LiveViewers!.Value.ToString("N0", CultureInfo.CurrentCulture));
                if (!string.Equals(_playabilityLiveBlock.Text, formatted, StringComparison.Ordinal))
                    _playabilityLiveBlock.Text = formatted;
            }
            return false;
        }

        _playabilityStructureKey = structureKey;
        _playabilityLiveBlock = null;
        _playabilityBody.Children.Clear();
        _podiumLabels.Clear();
        _podiumRules.Clear();

        _playabilityBody.ChildrenTransitions = _motionEnabled()
            ? new TransitionCollection { new AddDeleteThemeTransition() } : null;
        var headerRow = new Grid { ColumnSpacing = 6 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = PodiumText(PortWatchStrings.Pick(_language, "playabilityTitle"), 12.5, "text", FontWeights.SemiBold);
        ToolTipService.SetToolTip(title, title.Text);
        headerRow.Children.Add(title);
        if (hasLive)
        {
            var liveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            liveRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 5, Height = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = _isHighContrast() ? ResolveBrush("text") :
                    new SolidColorBrush(Windows.UI.Color.FromArgb(255, 78, 201, 147)),
            });
            _playabilityLiveBlock = PodiumText(string.Format(CultureInfo.CurrentCulture,
                PortWatchStrings.Pick(_language, "watchingFormat"),
                snap.LiveViewers!.Value.ToString("N0", CultureInfo.CurrentCulture)), 10.5, "muted");
            liveRow.Children.Add(_playabilityLiveBlock);
            Grid.SetColumn(liveRow, 1);
            headerRow.Children.Add(liveRow);
        }
        _playabilityBody.Children.Add(headerRow);

        if (snap.TopBuilds.Count == 0)
        {
            string msg = snap.LastError.Length > 0
                ? PortWatchStrings.Pick(_language, "offline")
                : PortWatchStrings.Pick(_language, "loading");
            _playabilityBody.Children.Add(PodiumText(msg, 12, "muted"));
            return true;
        }

        var leader = snap.TopBuilds[0];
        var hero = new Grid { ColumnSpacing = 10 };
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var score = PodiumText($"{leader.Score:0.#}", _compactPodium ? 22 : 31, "accent", FontWeights.Bold);
        score.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "%", FontSize = _compactPodium ? 13 : 17 });
        hero.Children.Add(score);
        if (_compactPodium)
        {
            var name = BuildName(leader, 12);
            Grid.SetColumn(name, 1);
            hero.Children.Add(name);
            if (leader.Fps is double compactFps)
            {
                hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var rate = PodiumText($"{compactFps:0.#} FPS", 10.5, "muted");
                Grid.SetColumn(rate, 2);
                hero.Children.Add(rate);
            }
            _playabilityBody.Children.Add(hero);
            return true;
        }
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(BuildName(leader, 14));
        if (leader.Fps is double fps)
            info.Children.Add(PodiumText($"{fps:0.#} FPS", 11, "muted"));
        Grid.SetColumn(info, 1);
        hero.Children.Add(info);
        _playabilityBody.Children.Add(hero);

        for (int i = 1; i < Math.Min(snap.TopBuilds.Count, 3); i++)
            _playabilityBody.Children.Add(CreateRunnerRow(i + 1, snap.TopBuilds[i]));
        return true;
    }

    private string BuildPlayabilityStructureKey(PortWatchSnapshot snap, bool hasLive)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(_language).Append('|')
          .Append(hasLive ? '1' : '0').Append('|')
          .Append(snap.LastError.Length > 0 ? 'E' : 'O').Append('|')
          .Append(snap.TopBuilds.Count);
        foreach (var b in snap.TopBuilds)
        {
            sb.Append('|').Append(b.Name)
              .Append(':').Append(b.Score.ToString("0.#", CultureInfo.InvariantCulture))
              .Append(':').Append(b.Fps?.ToString("0.#", CultureInfo.InvariantCulture) ?? "-");
        }
        return sb.ToString();
    }

    private TextBlock BuildName(PlayabilityBuildEntry build, double size)
    {
        var name = PodiumText(build.Name, size, "text", FontWeights.SemiBold);
        ToolTipService.SetToolTip(name, build.Name);
        return name;
    }

    private Grid CreateRunnerRow(int rank, PlayabilityBuildEntry build)
    {
        var row = new Grid
        {
            ColumnSpacing = 6, Padding = new Thickness(0, 4, 0, 0),
            BorderBrush = PodiumBrush("line"), BorderThickness = new Thickness(0, 1, 0, 0),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(57) });
        _podiumRules.Add(row);
        row.Children.Add(PodiumText(rank.ToString("00", CultureInfo.InvariantCulture), 10.5, "muted", FontWeights.SemiBold));
        var name = BuildName(build, 11.5);
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        var score = PodiumText($"{build.Score:0.#}%", 12, "text", FontWeights.SemiBold);
        Grid.SetColumn(score, 2);
        row.Children.Add(score);
        var rate = PodiumText(build.Fps is double fps ? $"{fps:0.#} FPS" : "—", 10.5, "muted");
        rate.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(rate, 3);
        row.Children.Add(rate);
        return row;
    }

    private bool SyncPluginWidgetCards(bool forceRebuild = false)
    {
        bool changed = false;
        IReadOnlyList<HostWidgetContribution> contributions;
        try
        {
            contributions = _getPluginWidgets();
        }
        catch
        {
            contributions = [];
        }

        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var contribution in contributions)
        {
            string key = $"{contribution.PluginId}/{contribution.WidgetId}";
            if (!_settings.IsPluginWidgetEnabled(key))
                continue;

            activeKeys.Add(key);
            if (!_pluginCards.TryGetValue(key, out var entry))
            {
                var body = new StackPanel { Spacing = 6 };
                var card = CreateCard(key, body);
                entry = new PluginCardEntry(key, card, body, contribution);
                _pluginCards[key] = entry;
                _stage.Children.Add(card);
                changed = true;
            }
            else
            {
                if (entry.Contribution.CreateView != contribution.CreateView)
                {
                    ReleaseView(entry);
                    entry.Failed = false;
                }
                var old = entry.Contribution;
                entry.Contribution = contribution;
                UpdateCardContextMenu(entry.Card, entry.Key);
                // Keep a pressed button and its automation peer alive during unrelated
                // startup notifications. A replacement worker publishes fresh nodes.
                if (!forceRebuild && entry.Presentation is { Node: { } existing } current &&
                    contribution.Render == null && contribution.CreateView == null &&
                    ReferenceEquals(existing, contribution.Body) && current.Skin == _pluginSkin &&
                    old.Title == contribution.Title && old.Glyph == contribution.Glyph &&
                    old.HideHeader == contribution.HideHeader && old.PluginDirectory == contribution.PluginDirectory &&
                    contribution.ExecuteCommandWithArgument is { } command &&
                    entry.Environment == (_language, _isDark(), _isHighContrast(), _motionEnabled(), LauncherCornerStyle.RoundedFor(this)))
                {
                    current.Command = command;
                    continue;
                }
            }

            RenderPluginWidgetCard(entry);
            changed = true;
        }

        // Remove cards for widgets that were disabled or unloaded.
        var staleKeys = _pluginCards.Keys.Where(k => !activeKeys.Contains(k)).ToList();
        foreach (string stale in staleKeys)
        {
            if (_pluginCards.Remove(stale, out var entry))
            {
                ReleaseView(entry);
                _stage.Children.Remove(entry.Card);
                changed = true;
            }
        }

        return changed;
    }

    private static void ReleaseView(PluginCardEntry entry)
    {
        ReleasePresentation(entry);
        if (entry.View is not { } old)
            return;
        entry.View = null;
        entry.ViewRoot = null;
        entry.MenuClip?.Dispose();
        entry.MenuClip = null;
        entry.Body.Children.Clear();
        entry.Card.BorderThickness = new Thickness(1);
        ApplyCardCorners(entry.Card);
        try { old.Dispose(); }
        catch (Exception ex) { LauncherLog.Write("widgets", $"View cleanup ({entry.Key}): {ex.GetType().Name}"); }
    }

    private static void ApplyCardCorners(Border card) =>
        LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, new CornerRadius(HomeCorners.Card));

    private bool TryShowView(PluginCardEntry entry, IWidgetContext widget, UiNode node)
    {
        var c = entry.Contribution;
        if (!IsLoaded || entry.Failed || !c.HideHeader || c.CreateView is null || _isHighContrast())
            return false;
        try
        {
            var view = entry.View ??= c.CreateView();
            bool Matches() => ReferenceEquals(view, entry.View) && IsLoaded;
            var context = new WidgetViewContext(_createHttpClient)
            {
                Widget = widget,
                ThemePackId = _activePack?.Invoke() ?? "",
                ReadThemeFontAsync = _readFont,
                MotionEnabled = _motionEnabled(),
                BringToFront = () => { if (Matches()) Canvas.SetZIndex(entry.Card, ++_zCounter); },
                Command = (cmd, arg) => { if (Matches()) c.ExecuteCommandWithArgument?.Invoke(cmd, arg); },
                ShowFallback = () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!Matches()) return;
                    entry.Failed = true;
                    RenderPluginWidgetCard(entry);
                    ApplyResponsiveLayout();
                })
            };
            if (view is IIsolatedWidgetView remote)
            {
                remote.Bind(entry.Card, _stage, () => Matches() && !_settings.LockLayout, (delta, commit) =>
                {
                    var card = entry.Card;
                    var start = entry.DragStart ?? new Point(Canvas.GetLeft(card), Canvas.GetTop(card));
                    entry.DragStart = commit == null ? start : null;
                    if (commit == false || !Matches() || _settings.LockLayout)
                    {
                        PlaceCard(card, start);
                        return;
                    }
                    PlaceCard(card, ClampPosition(card, start.X + delta.X, start.Y + delta.Y));
                    if (commit == true) SaveCardPosition(card, entry.Key);
                });
            }
            if (!view.Update(node, context))
                return false;
            var root = view.Root;
            if (!ReferenceEquals(entry.ViewRoot, root))
            {
                ReleasePresentation(entry);

                entry.MenuClip?.Dispose();
                entry.Body.Children.Clear();
                FrameworkElement content = root;
                if (view is not IIsolatedWidgetView && c.PluginId == "com.betterradio.quick")
                {
                    content = BetterRadioMenuClip.CreateFrame(root, _brush(ThemeBrushKeys.Surface),
                        _brush("CommandEdgeBrush"), ApplyCardCorners, out var edge);
                    entry.MenuClip = BetterRadioMenuClip.Attach(view, root, edge);
                }
                entry.Body.Children.Add(content);
                entry.ViewRoot = root;
            }
            // A rounded Border clips the child hit-test region even if the web surface paints below it.
            LauncherCornerStyle.Apply(entry.Card, Border.CornerRadiusProperty, default);
            entry.Card.Padding = entry.Card.BorderThickness = default;
            entry.Card.Background = entry.Card.BorderBrush = null;
            return true;
        }
        catch (Exception ex)
        {
            entry.Failed = true;
            LauncherLog.Write("widgets", $"View fallback ({entry.Key}): {ex.GetType().Name}");
            return false;
        }
    }

    private void RenderPluginWidgetCard(PluginCardEntry entry)
    {
        var c = entry.Contribution;
        IWidgetContext? widget = null;
        UiNode? node = null;
        if (c.Render is not null)
        {
            try
            {
                var ctx = new BuiltInWidgetContext(
                    _language,
                    _getLauncherText ?? (k => k),
                    _getPluginSettings?.Invoke(c.PluginId) ?? EmptyPluginSettings.Instance,
                    _getLauncherInfo?.Invoke() ?? EmptyLauncherInfo.Instance,
                    new WidgetPlacement
                    {
                        InstanceId = entry.Key,
                        PluginId = c.PluginId,
                        WidgetId = c.WidgetId,
                        Width = c.PreferredWidth,
                        Height = c.PreferredHeight,
                    });
                node = c.Render(ctx);
                widget = ctx;
            }
            catch (Exception ex)
            {
                LauncherLog.Write("widgets", $"插件小组件渲染失败 ({entry.Key})：{ex.Message}");
                node = c.Body;
            }
        }
        else
        {
            node = c.Body;
        }

        if (widget != null && node != null && TryShowView(entry, widget, node))
            return;
        ReleaseView(entry);
        RenderDeclarativeCard(entry, node);
    }

    private void RenderDeclarativeCard(PluginCardEntry entry, UiNode? node)
    {
        var c = entry.Contribution;
        var skin = _pluginSkin;
        entry.Environment = (_language, _isDark(), _isHighContrast(), _motionEnabled(), LauncherCornerStyle.RoundedFor(this));
        var presentation = entry.Presentation = new WidgetPresentation(node, skin);
        if (skin?.Paint is { } paint) paint.Apply(entry.Card);
        else ApplyCardBrushes(entry.Card);
        if (!c.HideHeader)
        {
            entry.Body.Children.Add(MakeHeader(
                string.IsNullOrWhiteSpace(c.Glyph) ? "\uE8A5" : c.Glyph,
                string.IsNullOrWhiteSpace(c.Title) ? c.WidgetId : c.Title));
        }

        bool cover = c.HideHeader && node is { Kind: UiNodeKindName.Stack, Variant: UiHeroVariants.Cover };
        var padding = (skin?.Paint?.Theme.Policy ?? default).Padding(cover);
        entry.Card.Padding = new Thickness(padding.Left, padding.Top, padding.Right, padding.Bottom);

        if (node is not null)
        {
            presentation.Command = c.ExecuteCommandWithArgument is { } parameterized
                ? parameterized
                : (c.ExecuteCommand is { } legacy ? (cmd, _) => legacy(cmd) : null);
            var options = new UiNodeRenderOptions
            {
                PluginDirectory = c.PluginDirectory,
                AttachFade = _motionEnabled() ? LauncherButtonMotion.AttachFade : null,
                Command = presentation.Command is null ? null : presentation.Invoke,
                Rounded = LauncherCornerStyle.RoundedFor(this),
                HighContrast = _isHighContrast(),
                IsDark = _isDark(),
                PlaySound = _playSound,
                PrepareFlyout = popup => presentation.Prepare(popup, _prepareFlyout),
                SweepCorners = root =>
                {
                    skin?.Apply(root);
                    LauncherCornerStyle.Sweep(root);
                },
                CreateHttpClient = _createHttpClient,
                Language = _language,
            };
            var renderer = new UiNodeRenderer(key => skin?.Tone(key) ?? ResolveUiToneBrush(key), options);
            try
            {
                if (renderer.Render(node) is { } rendered)
                    entry.Body.Children.Add(rendered);
            }
            catch (Exception ex)
            {
                LauncherLog.Write("widgets", $"声明式节点渲染失败 ({entry.Key})：{ex.Message}");
            }
        }

        LauncherCornerStyle.Sweep(entry.Card);
    }

    private void ApplyResponsiveLayout()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        if (double.IsNaN(_stage.Width) || Math.Abs(_stage.Width - w) > 0.01)
            _stage.Width = w;
        if (double.IsNaN(_stage.Height) || Math.Abs(_stage.Height - h) > 0.01)
            _stage.Height = h;

        double usableW = Math.Max(240, w - OuterPaddingX * 2);
        // Leave room for the dock and its editor in short windows. Restore all
        // three rows as soon as the stage can fit them, without changing the saved position.
        bool compactPodium = h < 305 || (w < 700 && h < 400);
        if (_compactPodium != compactPodium)
        {
            _compactPodium = compactPodium;
            FitPodiumPadding();
            _playabilityBody.Spacing = compactPodium ? 1 : 5;
            if (_settings.EnablePlayability) RenderPlayabilityCard(forceRebuild: true);
        }
        double playabilityW = Math.Min(usableW, Math.Clamp(usableW * 0.34, 266, 306));
        bool playabilityVisible = _playabilityCard.Visibility == Visibility.Visible;

        var visibleCards = new List<(string Key, Border Card, double Width, double FallbackHeight)>();
        if (playabilityVisible)
        {
            if (double.IsNaN(_playabilityCard.Width) || Math.Abs(_playabilityCard.Width - playabilityW) > 0.01)
                _playabilityCard.Width = playabilityW;
            UpdatePlayabilityShade();
            visibleCards.Add((PlayabilityCardKey, _playabilityCard, playabilityW, 148));
        }
        foreach (var entry in _pluginCards.Values)
        {
            double prefW = entry.Contribution.PreferredWidth > 0 ? entry.Contribution.PreferredWidth : 260;
            double pluginW = Math.Clamp(prefW, 220, Math.Min(380, usableW));
            double prefH = entry.Contribution.PreferredHeight > 0 ? entry.Contribution.PreferredHeight : 110;
            if (double.IsNaN(entry.Card.Width) || Math.Abs(entry.Card.Width - pluginW) > 0.01)
                entry.Card.Width = pluginW;
            visibleCards.Add((entry.Key, entry.Card, pluginW, prefH));
        }

        double cursorX = OuterPaddingX;
        double cursorY = OuterPaddingTop;
        double rowHeight = 0;

        foreach (var (key, card, cardW, fallbackH) in visibleCards)
        {
            double estH = card.ActualHeight > 0 ? card.ActualHeight : MeasureCardHeight(card, cardW, fallbackH);

            if (cursorX > OuterPaddingX && cursorX + cardW > OuterPaddingX + usableW + 0.5)
            {
                cursorX = OuterPaddingX;
                cursorY += rowHeight + CardGap;
                rowHeight = 0;
            }

            double defaultX = cursorX;
            double defaultY = Math.Min(cursorY, MaxTopForCard(h, estH));

            _settings.Positions.TryGetValue(key, out var savedPos);
            PositionCard(card, savedPos, defaultX, defaultY, cardW, estH);

            cursorX += cardW + CardGap;
            rowHeight = Math.Max(rowHeight, estH);
        }
        CardBoundsChanged?.Invoke();
    }

    // Never cover launch, account or navigation controls after DPI / window size changes.
    // Retain layout space to prevent measure/reflow loops and preserve manual placement.
    internal void FitDefaultWidgets(FrameworkElement identity, FrameworkElement actions, FrameworkElement profile)
    {
        if (!identity.IsLoaded || !actions.IsLoaded || XamlRoot != identity.XamlRoot) return;
        Fit(_playabilityFrame, PlayabilityCardKey);
        foreach (var entry in _pluginCards.Values) Fit(entry.Card, entry.Key);
        void Fit(Border card, string key)
        {
            if (card.Visibility != Visibility.Visible || !card.IsLoaded) return;
            bool custom = _settings.Positions.TryGetValue(key, out var position) && position.Custom;
            bool overlap = !custom && (Overlaps(identity) || Overlaps(actions) || Overlaps(profile));
            card.Opacity = overlap ? 0 : 1;
            card.IsHitTestVisible = !overlap;
            bool Overlaps(FrameworkElement other)
            {
                if (!other.IsLoaded || other.XamlRoot != XamlRoot || other.Visibility != Visibility.Visible ||
                    other.ActualWidth <= 0 || other.ActualHeight <= 0) return false;
                var bounds = card.TransformToVisual(other).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
                return bounds.Right > 0 && bounds.Left < other.ActualWidth && bounds.Top < other.ActualHeight && bounds.Bottom > -3;
            }
        }
    }

    private static double MeasureCardHeight(Border card, double width, double fallback)
    {
        try
        {
            card.Measure(new Size(width, double.PositiveInfinity));
            if (card.DesiredSize.Height > 20)
                return card.DesiredSize.Height;
        }
        catch { }
        return fallback;
    }

    private static double MaxTopForCard(double stageH, double cardH)
    {
        // Reserve space for BottomDock (greeting, avatar, repository picker, launch button)
        // so cards cannot be dragged or shrunk over the primary controls.
        double bottomMargin = Math.Min(BottomReserved, Math.Max(12, stageH - cardH - OuterPaddingTop));
        return Math.Max(OuterPaddingTop, stageH - cardH - bottomMargin);
    }

    private void PositionCard(Border card, WidgetCardPosition? ratio, double defaultX, double defaultY, double cardW, double cardH)
    {
        double targetX = defaultX;
        double targetY = defaultY;
        if (ratio is { Custom: true })
        {
            double stageW = ActualWidth > 0 ? ActualWidth : 839;
            double stageH = ActualHeight > 0 ? ActualHeight : 472;
            double maxX = Math.Max(1, stageW - cardW - OuterPaddingX);
            double maxY = Math.Max(1, MaxTopForCard(stageH, cardH) - OuterPaddingTop);
            targetX = OuterPaddingX + Math.Clamp(ratio.XRatio, 0, 1) * maxX;
            targetY = OuterPaddingTop + Math.Clamp(ratio.YRatio, 0, 1) * maxY;
        }

        bool podium = card == _playabilityCard;
        if (podium && _draggingPlayability) return;
        if (podium && ratio is not { Custom: true } && _widgetTarget is { } target)
        {
            targetX = target.X;
            targetY = target.Y;
        }
        var frame = podium ? _playabilityFrame : card;
        if (PlaceCard(frame, ClampPosition(card, targetX, targetY)) && podium)
            SkinWidgetPositionChanged?.Invoke();
    }

    private Point ClampPosition(Border card, double x, double y, double scale = 1)
    {
        double stageW = ActualWidth > 0 ? ActualWidth : 839;
        double stageH = ActualHeight > 0 ? ActualHeight : 472;
        double cardW = (card.Width > 0 ? card.Width : 280) * scale;
        double cardH = (card.ActualHeight > 0 ? card.ActualHeight : 140) * scale;

        double minX = 12;
        double maxX = Math.Max(minX, stageW - cardW - 12);
        double minY = 10;
        double maxY = Math.Max(minY, MaxTopForCard(stageH, cardH));
        return new Point(Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY));
    }

    private FrameworkElement MakeHeader(string glyph, string title)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = _pluginSkin?.Paint?.Accent ?? ResolveBrush("accent"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var label = MakeText(title, 13, "text", FontWeights.SemiBold);
        if (_pluginSkin?.Paint is { } paint) label.Foreground = paint.Text;
        _pluginSkin?.Apply(label);
        row.Children.Add(label);
        return row;
    }

    private TextBlock MakeText(string text, double fontSize, string tone, Windows.UI.Text.FontWeight? weight = null) => new()
    {
        Text = text,
        FontSize = fontSize,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = ResolveBrush(tone),
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal void RefreshHomeSurfaces()
    {
        ApplyCardBrushes(_playabilityCard);
        RefreshPluginSkin();
    }

    private void UpdatePlayabilityShade()
    {
        if (_isSeamless?.Invoke() != true) return;
        // Narrow stages put the live count over the brightest part of the sky.
        // A moved widget can cross the sun itself. Tint only the existing card.
        bool moved = _settings.Positions.TryGetValue(PlayabilityCardKey, out var position) && position.Custom;
        // The last score crosses the rose-coloured horizon earlier with dark ink.
        bool dark = _isDark();
        double clearWidth = dark ? 880 : 1112;
        double shade = moved ? .83 : Math.Clamp((clearWidth - ActualWidth) / 820, 0, .67);
        var color = LauncherPalette.WithAlpha(SunsetTheme.Upper(dark), (byte)Math.Round(255 * shade));
        if (_playabilityShade.Color != color) _playabilityShade.Color = color;
    }

    private void ApplyCardBrushes(Border card)
    {
        if (card == _playabilityCard && ApplyPodiumSkin()) return;
        bool blend = card == _playabilityCard && _isSeamless?.Invoke() == true;
        if (blend) UpdatePlayabilityShade();
        var surface = blend ? _playabilityShade : _brush("HomeSurfaceBrush");
        var line = _brush("CommandEdgeBrush");
        if (!ReferenceEquals(card.Background, surface))
            card.Background = surface;
        if (!ReferenceEquals(card.BorderBrush, line))
            card.BorderBrush = line;
    }

    private Brush ResolveBrush(string tone) => tone switch
    {
        "muted" => _brush(ThemeBrushKeys.Muted),
        "accent" => _brush(ThemeBrushKeys.Greeting),
        "soft" => _brush(ThemeBrushKeys.Soft),
        "line" => _brush(ThemeBrushKeys.Line),
        _ => _brush(ThemeBrushKeys.Text),
    };

    /// <summary>
    /// Receives a <see cref="ThemeBrushKeys"/> name — the contract already turned the node's tone
    /// into one — and resolves it to a brush. Only genuinely host-specific keys are remapped here.
    /// </summary>
    private Brush ResolveUiToneBrush(string paletteKey) => paletteKey switch
    {
        // 危险色复用了外壳的角标红色：主题包里没有单独定义这个拾取色。
        ThemeBrushKeys.Danger => _brush("RepositoryNewBadgeBrush"),
        ThemeBrushKeys.Line => _brush("CommandEdgeBrush"),
        _ => _brush(paletteKey),
    };

    private sealed class PluginCardEntry
    {
        public Point? DragStart;
        public string Key { get; }
        public Border Card { get; }
        public StackPanel Body { get; }
        public HostWidgetContribution Contribution { get; set; }
        public (string, bool, bool, bool, bool) Environment { get; set; }
        public WidgetPresentation? Presentation { get; set; }
        public IWidgetView? View { get; set; }
        public FrameworkElement? ViewRoot { get; set; }
        public BetterRadioMenuClip? MenuClip { get; set; }
        public bool Failed { get; set; }

        public PluginCardEntry(string key, Border card, StackPanel body, HostWidgetContribution contribution)
        {
            Key = key;
            Card = card;
            Body = body;
            Contribution = contribution;
        }
    }

    private sealed class BuiltInWidgetContext : IWidgetContext
    {
        private readonly Func<string, string> _text;

        public BuiltInWidgetContext(
            string language,
            Func<string, string> text,
            IPluginSettings settings,
            ILauncherInfo launcher,
            WidgetPlacement placement)
        {
            Language = language;
            _text = text;
            Settings = settings;
            Launcher = launcher;
            Placement = placement;
        }

        public string Language { get; }
        public string Text(string key) => _text(key);
        public IPluginSettings Settings { get; }
        public ILauncherInfo Launcher { get; }
        public WidgetPlacement Placement { get; }
    }

    private sealed class EmptyPluginSettings : IPluginSettings
    {
        public static EmptyPluginSettings Instance { get; } = new();
        public string Get(string key, string defaultValue = "") => defaultValue;
        public double GetNumber(string key, double defaultValue = 0) => defaultValue;
        public bool GetFlag(string key, bool defaultValue = false) => defaultValue;
        public void Set(string key, string value) { }
        public void SetNumber(string key, double value) { }
        public void SetFlag(string key, bool value) { }
        public void Save() { }
    }

    private sealed class EmptyLauncherInfo : ILauncherInfo
    {
        public static EmptyLauncherInfo Instance { get; } = new();
        public string Version => string.Empty;
        public string Language => "zh-CN";
        public int RepositoryCount => 0;
        public int DeployedCount => 0;
        public string SelectedRepository => string.Empty;
        public double? ProjectProgress => null;
        public string ProgressMilestone => string.Empty;
        public string LatestEventTitle => string.Empty;
        public string LatestEventDate => string.Empty;
        public int ProjectCount => 0;
        public int ActiveThisWeek => 0;
        public bool ArchiveIsStale => true;
        public IReadOnlyList<SaveSlotInfo> SaveSlots => [];
        public IReadOnlyList<JobInfo> ActiveJobs => [];
        public string Greeting => string.Empty;
        public MachineLoad ReadMachineLoad() => new(-1, -1, -1);
    }
}
