using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private SkinLayoutScope? _skinLayoutScope;
    private SkinLayoutScope? _skinStyleScope;
    private Action? _refreshSkinVisuals;
    private bool _skinRequestsHomeMenu;
    private (LauncherThemePack Pack, string Page, ElementTheme Theme, AppearanceWindowStyle WindowStyle,
        bool Motion, bool PaneOpen, bool Left, bool Glass, bool CompactCenter)? _mountedLayout;
    private SkinLayoutScope? _skinNavigationScope;
    private UIElement[]? _skinNavigationSequence;
    private SkinNavigationBar? _skinNavigationBar;
    private bool BottomNavigationActive => _skinNavigationBar?.Bottom == true;
    private bool SideNavigationActive => _skinNavigationBar?.Left == true;
    private bool DetachedNavigation => SideNavigationActive || BottomNavigationActive;
    private bool CanShowSideNavigation(SkinNavigationBar? bar) =>
        bar?.FitsLeft(Root.ActualWidth, Root.ActualHeight, (_appearance.UiScale ?? 100) / 100d) == true;

    private void ApplySkinLayout(LauncherThemePack? pack, string page)
    {
        if (pack is null || _closed || _highContrast || _appearance.WallpaperMode is "we" or "custom")
        {
            ClearSkinLayout();
            return;
        }

        var skin = pack.Skin;
        var bar = skin is null ? null : SkinLayoutXml.ResolveLayout(skin.NavigationBars, "navigation." + page);
        bool left = CanShowSideNavigation(bar);
        bool compactCenter = page == "home" && skin?.Appearance.HomeLayout == "centered" && NeedsCompactCenter;
        var identity = (pack, page, Root.RequestedTheme, EffectiveWindowStyle, ShellMotion, PreferencesPane.IsOpen,
            left, GlassEnabled, compactCenter);
        if (_mountedLayout == identity) return;
        ResetSkinPage();
        var scope = _skinLayoutScope = new SkinLayoutScope();
        _mountedLayout = identity;
        try
        {
            string area = page.Split('.')[0];
            Grid body = area switch
            {
                "home" => HomeWidgets,
                "multiplayer" => MultiplayerPane,
                "database" => DatabaseContent,
                "workshop" or "settings" => PreferencesPane.SkinPageRoot,
                _ => throw new ArgumentException("Unknown skin page.", nameof(page))
            };
            if (skin is not null)
            {
                if (area == "settings") PreferencesPane.ApplySkinOverview(pack, scope);
                if (area == "home") ApplySkinHomeLayout(skin.Appearance.HomeLayout, compactCenter, scope);
            }
            var slots = CollectSkinSlots(area);
            SkinLayoutNode[] nodes = skin is null ? [] : SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, page) ?? [];
            SkinLayoutNode[] nav = skin is null ? [] : SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, "navigation." + page) ?? [];
            double width = body.ActualWidth > 0 ? body.ActualWidth : ScaledContent.Width;
            ApplyNavigationOrder(slots, nav.Where(node => node.Matches(width)),
                bar is { Left: true } && !left ? null : bar);
            var active = nodes.Where(node => node.Matches(width)).ToArray();
            var templates = new List<(Button Button, string? Template)>();
            if (active.Length > 0) MountSkinComponents(area, body, active, width, slots, templates, scope);
            bool dark = Root.RequestedTheme == ElementTheme.Dark;
            var explicitTemplates = templates.Where(t => t.Template is not null).Select(t => t.Button).ToHashSet();
            // Repository selection repaints the native controls. Reapply just the visual layer
            // without moving the components or resetting a layout edit in progress.
            void ApplyVisuals()
            {
                _skinStyleScope?.Dispose();
                var styles = _skinStyleScope = new SkinLayoutScope();
                if (skin is not null && area == "settings") PreferencesPane.ApplySkinDetails(skin.Appearance.SettingsLayout, styles);
                if (WantsGlass) ApplyGlassSurfaces(area, pack, styles);
                if (skin is not null && area == "home") ApplyProfileSkin(styles);
                foreach (var (button, template) in templates) ApplySkinTemplate(button, template, styles);
                if (skin is not null)
                {
                    foreach (var group in skin.ParsedStyles.Where(rule =>
                        rule.Mode == "any" || rule.Mode == (dark ? "dark" : "light"))
                        .OrderBy(rule => rule.Mode == "any" ? 0 : 1).GroupBy(rule => rule.Target, StringComparer.Ordinal))
                    {
                        if (group.Key == "titlebar.surface")
                        {
                            foreach (var rule in group) ApplyTitleBarSurface(rule, styles);
                            continue;
                        }
                        if (group.Key == "navigation." + area && SkinLayoutXml.HasSelectionSurface(group, group.Key, dark, WantsGlass))
                            styles.Set(NavMark, UIElement.VisibilityProperty, Visibility.Collapsed);
                        if (!slots.TryGetValue(group.Key, out var slot) || slot.Face is not Button face ||
                            explicitTemplates.Contains(face)) continue;
                        string? template = group.LastOrDefault(rule => rule.Template is not null)?.Template;
                        if (template is not null) ApplySkinTemplate(face, template, styles);
                        else if (group.Key.StartsWith("navigation.", StringComparison.Ordinal) ||
                            group.Key.StartsWith("titlebar.", StringComparison.Ordinal) || group.Any(rule => rule.State != "normal"))
                            ApplySkinButtonSurface(face, styles, bevel: face == GreetingAvatarButton && EffectiveWidgetStyle == "bevel");
                    }
                    if (area == "home") ApplySkinHomeControls(skin.Appearance.HomeLayout, styles);
                }
                if (skin is not null && area == "home")
                {
                    _skinTitleSize = skin.ParsedStyles.Where(rule => rule.Target == "home.title" &&
                        rule.State == "normal" && rule.FontSize.HasValue &&
                        (rule.Mode == "any" || rule.Mode == (dark ? "dark" : "light")))
                        .OrderBy(rule => rule.Mode == "any" ? 0 : 1).LastOrDefault()?.FontSize;
                    styles.OnReset(() =>
                    {
                        _skinTitleSize = null;
                        if (!_closed) MeasureRepositoryName();
                    });
                }
                SkinLayoutStyles.Apply(pack, dark, slots, styles, area, GlassEnabled);
                if (GlassEnabled && area == "home")
                {
                    foreach (var face in new FrameworkElement[] { LaunchButton, RepositoryPicker.FocusTargetButton,
                        GreetingAvatarButton, ParamsButton, SavePickerButton, InstallWarningButton, TaskWarningButton })
                        SkinLiquidLens.Attach(face, SkinBackdropHost, pack, dark, styles, page);
                }
                if (skin is not null && area == "home") MeasureRepositoryName();
                ResizeShellBar(Root.ActualWidth);
            }
            _refreshSkinVisuals = ApplyVisuals;
            ApplyVisuals();

            // Attach the editor even to a color-only theme. Its deltas are applied after the author layout.
            var editable = slots.Where(pair => pair.Value.Editable).ToDictionary(pair => pair.Key,
                pair => pair.Value.Element, StringComparer.Ordinal);
            ApplySkinEditorPresentation(pack.Id, skin?.LayoutVersion ?? 1, page, body, editable);
            WatchLayoutBreakpoints(body, nav.Concat(nodes).SelectMany(node => node.Walk()), width, scope);
            RefreshSkinFocus(scope);
        }
        catch (Exception error)
        {
            ClearSkinLayout();
            Engine.LauncherLog.Write("theme", $"Layout reverted to native: {error.GetType().Name}");
        }
    }

    private void RefreshSkinVisuals()
    {
        try { _refreshSkinVisuals?.Invoke(); }
        catch (Exception error)
        {
            ClearSkinLayout();
            Engine.LauncherLog.Write("theme", $"Restored native visuals: {error.GetType().Name}");
        }
    }

    private void ResetSkinPage()
    {
        _mountedLayout = null;
        _refreshSkinVisuals = null;
        _skinStyleScope?.Dispose();
        _skinStyleScope = null;
        if (_skinLayoutScope is not { } scope) return;
        _skinLayoutScope = null;
        try { ResetSkinEditorPresentation(); }
        finally { scope.Dispose(); }
    }

    private void ClearSkinLayout()
    {
        if (_skinLayoutScope is null && _skinNavigationScope is null) return;
        ResetSkinPage();
        _skinNavigationScope?.Dispose();
        _skinNavigationScope = null;
        _skinNavigationSequence = null;
        _skinNavigationBar = null;
        if (!_closed) ResizeShellBar(Root.ActualWidth);
        RefreshSkinFocus(null);
    }

    private void RefreshSkinFocus(SkinLayoutScope? owner)
    {
        if (_closed) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed || !ReferenceEquals(owner, _skinLayoutScope) || !Root.IsLoaded) return;
            _spatialCentersValid = false;
            if (_visiblePage == ShellPage.Home)
            {
                UpdateFocusTargets();
                SyncRepositoryPickerAnchor();
                QueueSyncOverlayGeometry();
            }
            if (_links.Length != 0)
            {
                PositionPageMark(false);
                UpdateTitleHitRegions();
            }
        });
    }

    private void WatchLayoutBreakpoints(FrameworkElement body, IEnumerable<SkinLayoutNode> all, double width, SkinLayoutScope scope)
    {
        var responsive = all.Where(node => node.MinWidth > 0 || double.IsFinite(node.MaxWidth)).ToArray();
        if (responsive.Length == 0) return;
        bool queued = false;
        void Resized(object sender, SizeChangedEventArgs args)
        {
            if (queued || args.NewSize.Width <= 0 || !responsive.Any(node => node.Matches(width) != node.Matches(args.NewSize.Width)))
                return;
            queued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                queued = false;
                if (_closed || !ReferenceEquals(_skinLayoutScope, scope) || _mountedLayout is not { } previous ||
                    body.ActualWidth <= 0 || !responsive.Any(node => node.Matches(width) != node.Matches(body.ActualWidth)))
                    return;
                _mountedLayout = null;
                ApplySkinLayout(previous.Pack, previous.Page);
            });
        }
        body.SizeChanged += Resized;
        scope.OnReset(() => body.SizeChanged -= Resized);
    }

    private Dictionary<string, SkinLayoutSlot> CollectSkinSlots(string area)
    {
        var slots = new Dictionary<string, SkinLayoutSlot>(StringComparer.Ordinal)
        {
            ["titlebar.assistant"] = new(AiTitleButton, AiTitleButton, false),
            ["titlebar.console"] = new(MoreButton, MoreButton, false),
            ["navigation.home"] = new(NavHome, NavHome, false),
            ["navigation.database"] = new(NavLaunch, NavLaunch, false),
            ["navigation.workshop"] = new(NavWorkshop, NavWorkshop, false),
            ["navigation.settings"] = new(NavSettings, NavSettings, false)
        };
        if (area == "home")
        {
            slots.Add("home.launch", new(LaunchActionHost, LaunchButton, true, LaunchLabel, SetLaunchInk));
            slots.Add("home.repository", new(RepositoryStatusRow, RepositoryPicker.FocusTargetButton,
                ApplyInk: RepositoryPicker.SetSkinInk));
            slots.Add("home.title", new(RepositoryIdentity, RepositoryHeadline));
            slots.Add("home.profile", new(HomeProfile, GreetingAvatarButton, ApplyInk: SetProfileInk));
            // Keep existing skins' slot id, now attached to the compact save selector.
            slots.Add("home.continue", new(SavePickerButton, SavePickerButton));
            slots.Add("home.menu", new(HomeMenu, HomeMenu));
            if (PluginSurfaceHost.Content is LauncherWidgetsSurface widgets)
                slots.Add("home.widgets", new(widgets.SkinWidgetFrame, widgets.SkinWidgetFace));
            else if (PluginSurfaceHost.Content is null)
                slots.Add("home.widgets", new(DashboardCardsHost, DashboardCardsHost));
        }
        else if (area == "database")
        {
            slots.Add("database.navigation", new(DatabaseNav, DatabaseNav));
            slots.Add("database.title", new((Viewbox)DatabaseTitle.Parent, DatabaseTitle, false));
            slots.Add("database.heading", new((Viewbox)DatabaseHeading.Parent, DatabaseHeading));
            slots.Add("database.search", new(DatabaseSearch, DatabaseSearch));
            slots.Add("database.refresh", new(DatabaseRefresh, DatabaseRefresh, false));
            slots.Add("database.content", new(DatabaseScroll, DatabaseScroll));
        }
        else if (area is "workshop" or "settings")
            PreferencesPane.CollectSkinLayoutSlots(slots, area == "workshop");
        return slots;
    }

    private void ApplyTitleBarSurface(SkinLayoutStyle rule, SkinLayoutScope scope)
    {
        if (rule.Background is { } fill)
        {
            var tint = SkinLayoutStyles.BrushFor(fill);
            if (WantsGlass && tint.Color.A is > 0 and < 255)
            {
                var fade = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
                fade.GradientStops.Add(new GradientStop { Offset = 0, Color = tint.Color });
                fade.GradientStops.Add(new GradientStop { Offset = .43, Color = tint.Color });
                fade.GradientStops.Add(new GradientStop { Offset = 1, Color = LauncherPalette.WithAlpha(tint.Color, 0) });
                scope.Set(TitleBarScrim, Border.BackgroundProperty, fade);
                scope.Set(TitleBarScrim, UIElement.VisibilityProperty, Visibility.Visible);
                scope.Set(TitleBarContainer, Border.BackgroundProperty, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
            }
            else scope.Set(TitleBarContainer, Border.BackgroundProperty, tint);
        }
        if (rule.BorderColor is { } line)
            scope.Set(TitleBarContainer, Border.BorderBrushProperty, SkinLayoutStyles.BrushFor(line));
        if (rule.BorderThickness is double width)
            scope.Set(TitleBarContainer, Border.BorderThicknessProperty, new Thickness(0, 0, 0, width));
    }

    private Brush? _profileInk;

    private void SetProfileInk(SkinLayoutScope scope, Brush ink)
    {
        var previous = _profileInk;
        _profileInk = ink;
        scope.OnReset(() => _profileInk = previous);
        scope.Set(GreetingSignedOutText, TextBlock.ForegroundProperty, ink);
        scope.Set(NicknameText, TextBlock.ForegroundProperty, ink);
        scope.Set(GreetingPresenceText, TextBlock.ForegroundProperty, ink);
    }

    private void SetLaunchInk(SkinLayoutScope scope, Brush ink)
    {
        scope.Set(LaunchGlyph, IconElement.ForegroundProperty, ink);
        scope.Set(LaunchProgressBar, Control.ForegroundProperty, ink);
    }

    private void ApplyNavigationOrder(Dictionary<string, SkinLayoutSlot> slots, IEnumerable<SkinLayoutNode> requested,
        SkinNavigationBar? bar)
    {
        var order = requested.Where(node => node.Order.HasValue).ToDictionary(node => slots[node.Id].Element, node => node.Order);
        // Old themes only order four slots. Keep the new link next to Home without
        // shifting the slot indices in those packs.
        UIElement[] ordered = SkinLayoutBounds.Order<UIElement>([NavHome, NavLaunch, NavWorkshop, NavSettings],
            item => order.GetValueOrDefault((FrameworkElement)item));
        int afterHome = Array.IndexOf(ordered, NavHome) + 1;
        UIElement[] sequence = [.. ordered[..afterHome], NavMultiplayer, .. ordered[afterHome..]];
        if (_skinNavigationBar == bar && _skinNavigationSequence?.SequenceEqual(sequence) == true) return;
        var focusedLink = _links.FirstOrDefault(b => b.FocusState == FocusState.Keyboard);
        _skinNavigationScope?.Dispose();
        _skinNavigationBar = bar;
        _skinNavigationSequence = sequence;
        var scope = _skinNavigationScope = new SkinLayoutScope();
        // Move the real links, never the window controls, and reserve space outside the page viewport.
        if (DetachedNavigation)
        {
            var host = SideNavigationActive ? SideNavigationHost : BottomNavigationHost;
            int position = TitleBar.Children.IndexOf(ShellNav);
            if (position < 0) throw new InvalidOperationException("Missing native navigation strip");
            TitleBar.Children.RemoveAt(position);
            scope.OnReset(() =>
            {
                _skinNavigationBar = null;
                host.Children.Remove(ShellNav);
                host.Visibility = Visibility.Collapsed;
                TitleBar.Children.Insert(position, ShellNav);
                if (!_closed) ResizeShellBar(Root.ActualWidth);
            });
            if (bar?.Background is { } fill)
                scope.Set(host, Panel.BackgroundProperty, SkinLayoutStyles.BrushFor(fill));
            // Only the title bar needs inset feedback. Detached skin navigation
            // keeps its original, full-size rail surface.
            foreach (var link in _links)
                scope.Set(link, Control.TemplateProperty, (ControlTemplate)Root.Resources["RailButtonTemplate"]);
            if (SideNavigationActive)
            {
                scope.Set(ShellNav, FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
                scope.Set(ShellLinks, StackPanel.OrientationProperty, Orientation.Vertical);
                scope.Set(ShellLinks, FrameworkElement.MaxHeightProperty, double.PositiveInfinity);
                scope.Set(NavMark, FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
                scope.Set(NavMark, FrameworkElement.MarginProperty, new Thickness(0));
                foreach (var link in _links)
                {
                    scope.Set(link, FrameworkElement.HeightProperty, 44d);
                    scope.Set(link, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
                    scope.Set(link, Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Left);
                }
                scope.OnReset(() => SetShellLabels(vertical: false));
                SetShellLabels(vertical: true);
            }
            host.Children.Add(ShellNav);
            host.Visibility = Visibility.Visible;
            ResizeShellBar(Root.ActualWidth);
            if (ShellMotion) SkinMotionEffects.FadeInArtwork(host);
        }
        // Ctrl+1..5 keep their stable semantics even when the visible order changes.
        if (order.Count > 0) scope.Reorder(ShellLinks, item => Array.IndexOf(sequence, item));
        if (focusedLink is not null && CanReceiveShellFocus(focusedLink))
            focusedLink.Focus(FocusState.Keyboard);
    }

    private void MountSkinComponents(string area, Grid body, SkinLayoutNode[] nodes, double width,
        Dictionary<string, SkinLayoutSlot> slots, List<(Button Button, string? Template)> templates, SkinLayoutScope scope)
    {
        var order = nodes.Where(node => node.Kind == "Slot" && node.Order.HasValue && slots.ContainsKey(node.Id))
            .ToDictionary(node => slots[node.Id].Element, node => node.Order!.Value);
        if (order.Count > 0)
        {
            if (area == "settings") PreferencesPane.OrderSkinOverview(order, scope);
            foreach (var stack in order.Keys.Select(element => element.Parent).OfType<StackPanel>().Distinct())
                scope.Reorder(stack, child => child is FrameworkElement element && order.TryGetValue(element, out int rank) ? rank : null);
        }

        var surface = new SkinLayoutSurface { XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
        if (ShellMotion)
            surface.ChildrenTransitions = [new AddDeleteThemeTransition(), new RepositionThemeTransition { IsStaggeringEnabled = false }];
        Canvas.SetZIndex(surface, 4);
        Grid parent = area == "home" ? HomeForeground : body;
        if (area == "home") Grid.SetRow(surface, 1); // below the independent announcement row
        if (area == "database") Grid.SetColumnSpan(surface, 2);

        // Only the body can receive authored components. The title bar and native confirmation layers
        // are outside this tree; application-supplied layout data never becomes a XAML object graph.
        foreach (var node in SkinLayoutBounds.Order(nodes, node => node.Order))
        {
            var item = Materialize(node, topLevel: true);
            if (item is not null) surface.Add(node, item);
        }
        if (surface.Children.Count == 0) return;
        surface.CompleteLayout();
        parent.Children.Add(surface);
        scope.OnReset(() => parent.Children.Remove(surface));

        FrameworkElement? Materialize(SkinLayoutNode node, bool topLevel)
        {
            if (!node.Matches(width)) return null;
            FrameworkElement item;
            if (node.Kind == "Slot")
            {
                if (!slots.TryGetValue(node.Id, out var slot)) return null;
                if (slot.Face is Button button) templates.Add((button, node.Template));
                if (node.Id == "home.launch" && node.Anchor == "center")
                {
                    // Center status and warnings within the same native dock as the controls.
                    scope.Set(LaunchHint, TextBlock.TextAlignmentProperty, TextAlignment.Center);
                    scope.Set(TaskWarningButton, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                    scope.Set(InstallWarningButton, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                }
                if (node.Id == "home.menu")
                {
                    if (!ReferenceEquals(_homeArtPack, ActiveSkinPack)) SetHomeShortcutLabels(ActiveSkinPack);
                    _skinRequestsHomeMenu = true;
                    scope.OnReset(() =>
                    {
                        _skinRequestsHomeMenu = false;
                        SetHomeMenuVisible(OnLaunchPage && _homeMenuLabels.Count != 0);
                    });
                    SetHomeMenuVisible(_homeMenuLabels.Count != 0);
                }
                if (topLevel && !node.IsPositioned) return null;
                if (node.Id == "home.widgets" && PluginSurfaceHost.Content is LauncherWidgetsSurface widgets)
                    item = widgets.AttachWidgetAnchor(node, PluginSurfaceHost, scope);
                else
                {
                    if (scope.Move(slot, parent, node) is not { } host) return null;
                    slots[node.Id] = slot with { Element = host };
                    item = !topLevel && node.Id == "home.launch" ? surface.ReserveLaunch(host) : host;
                }
            }
            else if (node.Kind == "Button")
            {
                var button = new Button
                {
                    Content = node.Text, MinHeight = 32, MinWidth = 32, Padding = new Thickness(12, 4, 12, 4),
                    Background = (Brush)Root.Resources["SurfaceBrush"], Foreground = (Brush)Root.Resources["TextBrush"],
                    BorderBrush = (Brush)Root.Resources["LineBrush"], BorderThickness = new Thickness(1)
                };
                templates.Add((button, node.Template ?? "solid"));
                AutomationProperties.SetName(button, node.Text!);
                AutomationProperties.SetAutomationId(button, "SkinButton_" + node.Id);
                button.Click += (_, _) =>
                {
                    if (!ReferenceEquals(scope, _skinLayoutScope) || TitleUpdateInteractionBlocked ||
                        RequiredUpdateBlocking || !ShellOwnsShortcut()) return;
                    var target = node.Command switch
                    {
                        "home" => ShellPage.Home, "database" => ShellPage.Launch,
                        "workshop" => ShellPage.Workshop, "settings" => ShellPage.Settings,
                        _ => (ShellPage?)null
                    };
                    if (target is { } page) _ = _modules.Theme.RunAsync("skin-navigation", () => NavigateToAsync(page));
                };
                item = button;
            }
            else if (node.Kind == "Text")
            {
                item = new TextBlock
                {
                    Text = node.Text, Foreground = (Brush)Root.Resources["TextBrush"], FontSize = 14,
                    TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false
                };
            }
            else
            {
                Panel group = MakeLayoutPanel(node);
                foreach (var child in SkinLayoutBounds.Order(node.Children, child => child.Order))
                    if (Materialize(child, topLevel: false) is { } member) group.Children.Add(member);
                if (group.Children.Count == 0) return null;
                item = group;
            }

            if (node.Kind != "Slot" && node.Id.Length != 0)
                slots.Add(node.Id, new(item, item, node.Kind is "Button" or "Text"));
            Canvas.SetZIndex(item, node.Id == "home.launch" ? 128 : node.ZIndex);
            if (!topLevel)
            {
                Grid.SetRow(item, node.Row);
                Grid.SetColumn(item, node.Column);
                Grid.SetRowSpan(item, node.RowSpan);
                Grid.SetColumnSpan(item, node.ColumnSpan);
                ApplyCellGeometry(item, node);
            }
            return item;
        }
    }

    private void ApplySkinButtonSurface(Button button, SkinLayoutScope scope, bool bevel = false)
    {
        bool glass = WantsGlass && (button == LaunchButton || button == GreetingAvatarButton ||
            button == RepositoryPicker.FocusTargetButton || button == ParamsButton || button == SavePickerButton ||
            button == InstallWarningButton || button == TaskWarningButton);
        var template = (ControlTemplate)Root.Resources[glass ? "SkinGlassButtonTemplate" :
            bevel ? "SkinBevelButtonTemplate" : "SkinSurfaceButtonTemplate"];
        if (button.Template == template) return;
        scope.Set(button, Control.TemplateProperty, template);
        if (button.Template != template) return;

        void SetTransition()
        {
            if (button.Template != template || !ShellMotion) return;
            button.ApplyTemplate();
            if (VisualTreeHelper.GetChildrenCount(button) == 0) return;
            var root = VisualTreeHelper.GetChild(button, 0);
            if ((bevel || glass) && root is Grid grid && grid.Children.Count > 0) root = grid.Children[0];
            if (root is ContentPresenter presenter)
                presenter.BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(105) };
        }
        if (button.IsLoaded) SetTransition();
        else
        {
            void Loaded(object sender, RoutedEventArgs args) => SetTransition();
            button.Loaded += Loaded;
            scope.OnReset(() => button.Loaded -= Loaded);
        }
    }

    private void ApplySkinTemplate(Button button, string? template, SkinLayoutScope scope)
    {
        if (template is null or "native") return;
        ApplySkinButtonSurface(button, scope, template == "bevel");
        bool solid = template is "solid" or "bevel";
        scope.Set(button, Control.BackgroundProperty, solid ? (Brush)Root.Resources["AccentBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        var ink = (Brush)Root.Resources[solid ? "AccentLabelBrush" : "TextBrush"];
        scope.Set(button, Control.ForegroundProperty, ink);
        if (button == LaunchButton) SetLaunchInk(scope, ink);
        else if (button == GreetingAvatarButton) SetProfileInk(scope, ink);
        else if (button == RepositoryPicker.FocusTargetButton) RepositoryPicker.SetSkinInk(scope, ink);
        scope.Set(button, Control.BorderBrushProperty, (Brush)Root.Resources[solid ? "LineBrush" : "AccentBrush"]);
        scope.Set(button, Control.BorderThicknessProperty, new Thickness(template == "quiet" ? 0 : 1));
    }

    private static Panel MakeLayoutPanel(SkinLayoutNode node)
    {
        if (node.Kind == "Stack")
            return new StackPanel { Orientation = node.Horizontal ? Orientation.Horizontal : Orientation.Vertical, Spacing = node.Gap };
        var grid = new Grid { RowSpacing = node.Gap, ColumnSpacing = node.Gap };
        static GridLength Length(SkinGridTrack track) => track.Auto ? GridLength.Auto :
            new GridLength(track.Value, track.Stars ? GridUnitType.Star : GridUnitType.Pixel);
        foreach (var row in node.Rows) grid.RowDefinitions.Add(new RowDefinition { Height = Length(row) });
        foreach (var col in node.Columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Length(col) });
        return grid;
    }

    private static void ApplyCellGeometry(FrameworkElement item, SkinLayoutNode node)
    {
        if (node.Width is double width) item.Width = node.Id == "home.launch" ? Math.Max(192, width) : width;
        if (node.Height is double height) item.Height = node.Id == "home.launch" ? Math.Max(44, height) : height;
        item.HorizontalAlignment = node.Anchor switch
        {
            "topLeft" or "centerLeft" or "bottomLeft" => HorizontalAlignment.Left,
            "topCenter" or "center" or "bottomCenter" => HorizontalAlignment.Center,
            "topRight" or "centerRight" or "bottomRight" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Stretch
        };
        item.VerticalAlignment = node.Anchor switch
        {
            "topLeft" or "topCenter" or "topRight" => VerticalAlignment.Top,
            "centerLeft" or "center" or "centerRight" => VerticalAlignment.Center,
            "bottomLeft" or "bottomCenter" or "bottomRight" => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Stretch
        };
        var margin = node.Margin;
        item.Margin = new Thickness(margin.Left + Math.Max(0, node.X), margin.Top + Math.Max(0, node.Y),
            margin.Right + Math.Max(0, -node.X), margin.Bottom + Math.Max(0, -node.Y));
    }
}
