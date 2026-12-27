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
        bool Motion, bool PaneOpen)? _mountedLayout;
    private SkinLayoutScope? _skinNavigationScope;
    private UIElement[]? _skinNavigationSequence;

    private void ApplySkinLayout(LauncherThemePack? pack, string page)
    {
        if (pack is null || _closed || _highContrast || _appearance.WallpaperMode is "we" or "custom")
        {
            ClearSkinLayout();
            return;
        }

        var identity = (pack, page, Root.RequestedTheme, EffectiveWindowStyle, ShellMotion, PreferencesPane.IsOpen);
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
                "database" => DatabaseContent,
                "workshop" or "settings" => PreferencesPane.SkinPageRoot,
                _ => throw new ArgumentException("Unknown skin page.", nameof(page))
            };
            var slots = CollectSkinSlots(area);
            var skin = pack.Skin;
            SkinLayoutNode[] nodes = skin is null ? [] : SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, page) ?? [];
            SkinLayoutNode[] nav = skin is null ? [] : SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, "navigation." + page) ?? [];
            double width = body.ActualWidth > 0 ? body.ActualWidth : ScaledContent.Width;
            ApplyNavigationOrder(slots, nav.Where(node => node.Matches(width)));
            var active = nodes.Where(node => node.Matches(width)).ToArray();
            var templates = new List<(Button Button, string? Template)>();
            if (active.Length > 0) MountSkinComponents(area, body, active, width, slots, templates, scope);
            bool dark = Root.RequestedTheme == ElementTheme.Dark;
            var keepNative = templates.Where(t => t.Template == "native").Select(t => t.Button).ToHashSet();
            // Repository selection repaints the native controls. Reapply just the visual layer
            // without moving the components or resetting a layout edit in progress.
            void ApplyVisuals()
            {
                _skinStyleScope?.Dispose();
                var styles = _skinStyleScope = new SkinLayoutScope();
                foreach (var (button, template) in templates) ApplySkinTemplate(button, template, styles);
                if (skin is not null)
                {
                    foreach (var rule in skin.ParsedStyles.Where(rule => rule.State != "normal" &&
                        (rule.Mode == "any" || rule.Mode == (dark ? "dark" : "light"))))
                    {
                        if (rule.Target.StartsWith("navigation.", StringComparison.Ordinal) ||
                            !slots.TryGetValue(rule.Target, out var slot) || slot.Face is not Button face ||
                            keepNative.Contains(face)) continue;
                        ApplySkinButtonSurface(face, styles);
                    }
                }
                SkinLayoutStyles.Apply(pack, dark, slots, styles);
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
        RefreshSkinFocus(null);
    }

    private void RefreshSkinFocus(SkinLayoutScope? owner)
    {
        if (_closed) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed || !ReferenceEquals(owner, _skinLayoutScope) || !Root.IsLoaded) return;
            _spatialCentersValid = false;
            if (_visiblePage == ShellPage.Home) UpdateFocusTargets();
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
            ["navigation.home"] = new(NavHome, NavHome, false),
            ["navigation.database"] = new(NavLaunch, NavLaunch, false),
            ["navigation.workshop"] = new(NavWorkshop, NavWorkshop, false),
            ["navigation.settings"] = new(NavSettings, NavSettings, false)
        };
        if (area == "home")
        {
            slots.Add("home.launch", new(LaunchActionHost, LaunchButton, true, LaunchLabel));
            slots.Add("home.repository", new(RepositoryStatusRow, RepositoryPicker.FocusTargetButton));
            slots.Add("home.title", new(RepositoryIdentity, RepositoryHeadline));
            slots.Add("home.profile", new(HomeProfile, GreetingAvatarButton));
            slots.Add("home.continue", new(ContinueSaveCard, ContinueSaveButton, true, ContinueSaveTitle));
            slots.Add("home.menu", new(HomeMenu, HomeMenu));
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
        else PreferencesPane.CollectSkinLayoutSlots(slots, area == "workshop");
        return slots;
    }

    private void ApplyNavigationOrder(Dictionary<string, SkinLayoutSlot> slots, IEnumerable<SkinLayoutNode> requested)
    {
        var order = requested.Where(node => node.Order.HasValue).ToDictionary(node => slots[node.Id].Element, node => node.Order);
        UIElement[] sequence = SkinLayoutBounds.Order<UIElement>([NavHome, NavLaunch, NavWorkshop, NavSettings],
            item => order.GetValueOrDefault((FrameworkElement)item));
        if (_skinNavigationSequence?.SequenceEqual(sequence) == true) return;
        _skinNavigationScope?.Dispose();
        _skinNavigationScope = null;
        _skinNavigationSequence = sequence;
        if (order.Count == 0 || ShellLinks.Children.SequenceEqual(sequence)) return;
        // Only reorder actual link buttons. Never alter the semantic array used by Ctrl+1..4.
        _skinNavigationScope = new SkinLayoutScope();
        _skinNavigationScope.Reorder(ShellLinks, item => Array.IndexOf(sequence, item));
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
                if (node.Id == "home.menu")
                {
                    _skinRequestsHomeMenu = true;
                    scope.OnReset(() =>
                    {
                        _skinRequestsHomeMenu = false;
                        SetHomeMenuVisible(OnLaunchPage && _homeMenuLabels.Count != 0);
                    });
                    SetHomeMenuVisible(_homeMenuLabels.Count != 0);
                }
                if (topLevel && !node.IsPositioned) return null;
                if (scope.Move(slot.Element, parent, node) is not { } host) return null;
                slots[node.Id] = slot with { Element = host };
                item = !topLevel && node.Id == "home.launch" ? surface.ReserveLaunch(host) : host;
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
                    if (target is { } page) _ = StartupStepAsync("skin-navigation", NavigateToAsync(page));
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

    private void ApplySkinButtonSurface(Button button, SkinLayoutScope scope)
    {
        var template = (ControlTemplate)Root.Resources["SkinSurfaceButtonTemplate"];
        if (button.Template == template) return;
        scope.Set(button, Control.TemplateProperty, template);
        if (button.Template != template) return;

        void SetTransition()
        {
            if (button.Template != template || !ShellMotion) return;
            button.ApplyTemplate();
            if (VisualTreeHelper.GetChildrenCount(button) > 0 && VisualTreeHelper.GetChild(button, 0) is ContentPresenter presenter)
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
        ApplySkinButtonSurface(button, scope);
        bool solid = template == "solid";
        scope.Set(button, Control.BackgroundProperty, solid ? (Brush)Root.Resources["AccentBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        scope.Set(button, Control.ForegroundProperty, (Brush)Root.Resources[solid ? "AccentLabelBrush" : "TextBrush"]);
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
