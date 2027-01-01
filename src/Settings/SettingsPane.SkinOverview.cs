using Colors = Microsoft.UI.Colors;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private string _overviewPreset = "native";
    private (string? Theme, string Preset, double Offset)? _previousSkinOverview;
    private int _overviewScrollGeneration;

    // One backdrop for the entire settings group, independent of the number of tiles.
    internal void ApplyOverviewGlass(Brush material, SkinLayoutScope scope)
    {
        if (!_isOpen || !IsSettingsOverview || _highContrast) return;
        var colors = SkinSettingsColors(false);
        if (_overviewPreset == "native") AddOverviewScrollBar(colors.Surface, colors.Accent, scope);
        scope.Set(OverviewTiles, Grid.BackgroundProperty, material);
        scope.Set(OverviewTiles, Grid.BorderBrushProperty, SkinGlass.Edge());
        scope.Set(OverviewTiles, Grid.BorderThicknessProperty, new Thickness(1));
        scope.Set(OverviewOptions, Control.BackgroundProperty, material);
        scope.Set(OverviewOptions, Control.BorderBrushProperty, SkinGlass.Edge());
        scope.Set(OverviewOptions, Control.BorderThicknessProperty, new Thickness(1));
        if (_overviewPreset == "native")
        {
            var wash = Brush(LauncherPalette.WithAlpha(_previewPalette.Background, _previewPalette.IsDark ? (byte)68 : (byte)84));
            var edge = Brush(LauncherPalette.WithAlpha(_previewPalette.Text, 34));
            foreach (var item in _overviewEntries)
            {
                scope.Set(item.Button, Control.BackgroundProperty, wash);
                scope.Set(item.Button, Control.BorderBrushProperty, edge);
                scope.Set(item.Button, Control.BorderThicknessProperty, new Thickness(1));
                scope.Set(item.Description, TextBlock.ForegroundProperty, colors.Text);
            }
        }
        scope.Set(OverviewTiles, Grid.CornerRadiusProperty, new CornerRadius(LauncherCornerStyle.State(OverviewTiles)?.Radius ?? 16));
    }

    // Keep the real buttons, accessible names and index order. The author and the
    // layout editor can still move the same controls after this base layout is applied.
    private LauncherThemePack? _categoryArtPack;

    internal void ApplySkinOverview(LauncherThemePack pack, SkinLayoutScope scope)
    {
        if (!_isOpen || _highContrast || pack.Skin is not { } skin) return;
        string preset = skin.Appearance.SettingsLayout;
        _categoryArtPack = pack;
        scope.OnReset(() => _categoryArtPack = null);
        bool grouped = preset is "tabs" or "sidebar";
        if (grouped)
        {
            if (IsSettingsDetail)
            {
                ApplyDetailCategories(preset, scope);
                return;
            }
            preset = "tiles";
        }
        if (!IsSettingsOverview) return;
        if (skin.AlbumOverview) preset = "album";
        foreach (var item in _overviewEntries)
        {
            if (item.Button.Content is not Grid content ||
                SkinSlotArt.Create(pack, item.Slot, item.Icon.Glyph, 40) is not { } art) continue;
            item.Artwork = art;
            content.Children.Add(art);
            scope.Set(item.Icon, UIElement.VisibilityProperty, Visibility.Collapsed);
            scope.OnReset(() => { item.Artwork = null; content.Children.Remove(art); });
        }
        if (preset is not ("tiles" or "list" or "album"))
        {
            if (skin.SlotIcons.Count != 0) LayoutOverviewTiles(force: true);
            return;
        }

        bool list = preset == "list";
        string? theme = _appearance.ActiveThemePackId;
        double nativeOffset = CategoryScroll.VerticalOffset;
        double offset = _previousSkinOverview is { } previous && previous.Theme == theme && previous.Preset == preset
            ? previous.Offset : 0;
        _overviewPreset = preset;
        int generation = ++_overviewScrollGeneration;
        bool pendingScroll = false;
        void RestoreScroll()
        {
            if (pendingScroll || CategoryScroll.Visibility != Visibility.Visible) return;
            pendingScroll = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                pendingScroll = false;
                if (generation != _overviewScrollGeneration || !_isOpen || _isClosing || !_showingOverview ||
                    !CategoryScroll.IsLoaded || CategoryScroll.Visibility != Visibility.Visible) return;
                CategoryScroll.ChangeView(null, Math.Min(offset, CategoryScroll.ScrollableHeight), null, true);
                // A keyboard return can target a category beyond the previous scroll position,
                // especially after changing from two columns to one while a detail page was open.
                var focused = _overviewEntries.FirstOrDefault(item => item.Button.FocusState == FocusState.Keyboard);
                focused?.Button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            });
        }
        void RememberScroll(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            if (!pendingScroll && _showingOverview && IsSettingsOverview && !_isClosing &&
                CategoryScroll.Visibility == Visibility.Visible)
                offset = CategoryScroll.VerticalOffset;
        }
        long visibility = CategoryScroll.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (!_showingOverview || CategoryScroll.Visibility != Visibility.Visible) return;
            LayoutOverviewTiles();
            RestoreScroll();
        });
        CategoryScroll.ViewChanged += RememberScroll;
        scope.OnReset(() =>
        {
            ++_overviewScrollGeneration;
            CategoryScroll.ViewChanged -= RememberScroll;
            CategoryScroll.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibility);
            _previousSkinOverview = (theme, preset, offset);
            _overviewPreset = "native";
            if (!_showingOverview || !IsSettingsOverview) return;
            // Recalculate for the current viewport rather than replaying pre-resize sizes.
            LayoutOverviewFrame(BackButton.Visibility == Visibility.Visible);
            LayoutOverviewTiles(force: true);
            if (_isOpen && !_isClosing && CategoryScroll.IsLoaded)
                CategoryScroll.ChangeView(null, nativeOffset, null, true);
        });

        scope.Set(SettingResults, FrameworkElement.MaxWidthProperty,
            list ? SettingsOverviewLayout.ListWidthLimit : preset == "album" ? SettingsOverviewLayout.AlbumWidthLimit : SettingsOverviewLayout.TileWidthLimit);
        LayoutOverviewFrame(BackButton.Visibility == Visibility.Visible);
        LayoutOverviewTiles(force: true);
        StyleSkinOverview(list, grouped, scope);
        RestoreScroll();
    }

    // Shared with detail pages so an author can use the same palette for the
    // category index and its controls without defining a second set of colors.
    private (SolidColorBrush Surface, SolidColorBrush Hover, SolidColorBrush Pressed,
        SolidColorBrush Text, SolidColorBrush Secondary, SolidColorBrush Accent, SolidColorBrush Edge)
        SkinSettingsColors(bool list)
    {
        var palette = _previewPalette;
        Color paper = palette.IsDark ? Colors.Black : Colors.White;
        Color ink = palette.IsDark ? Colors.White : Colors.Black;
        // A skin can provide unusually bright dark-mode accents, or the reverse.
        // Leave enough contrast for the label in every state before choosing its tint.
        Color Surface(Color candidate)
        {
            for (int i = 0; i <= 10; i++)
            {
                var color = LauncherPalette.Mix(candidate, paper, i / 10d);
                if (LauncherPalette.Contrast(color, ink) >= 5) return color;
            }
            return paper;
        }
        Color fill = Surface(list ? LauncherPalette.Mix(palette.Surface, paper, .88)
            : LauncherPalette.Mix(palette.Surface, LauncherPalette.Mix(paper, ink, .21), .58));
        Color hover = Surface(LauncherPalette.Mix(fill, palette.AccentStrong, list ? .11 : .16));
        Color pressed = Surface(LauncherPalette.Mix(fill, palette.AccentStrong, list ? .18 : .24));
        SolidColorBrush Readable(Color original, double minimum)
        {
            for (int i = 0; i <= 10; i++)
            {
                var color = LauncherPalette.Mix(original, ink, i / 10d);
                if (LauncherPalette.Contrast(color, fill) >= minimum &&
                    LauncherPalette.Contrast(color, hover) >= minimum &&
                    LauncherPalette.Contrast(color, pressed) >= minimum) return Brush(color);
            }
            return Brush(ink);
        }

        var surface = Brush(fill);
        var over = Brush(hover);
        var down = Brush(pressed);
        var text = Readable(palette.Text, 5);
        var secondary = Readable(palette.Muted, 4.5);
        var accent = Readable(palette.AccentStrong, 3);
        var edge = Brush(LauncherPalette.Mix(fill, ink, list ? .2 : .34));
        return (surface, over, down, text, secondary, accent, edge);
    }

    private void StyleSkinOverview(bool list, bool grouped, SkinLayoutScope scope)
    {
        var (surface, over, down, text, secondary, accent, edge) = SkinSettingsColors(list);
        var border = list || grouped ? new Thickness(0, 0, 0, 1) : new Thickness(2, 2, 2, 4);
        bool animate = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        bool album = _overviewPreset == "album";
        var stamp = album && LauncherPalette.TryParseColor(_categoryArtPack?.DanmakuAccent, out var tint)
            ? Brush(tint) : accent;
        if (album) AddAlbumSearchTrim(accent, stamp, scope);
        AddOverviewScrollBar(surface, accent, scope);
        StyleButton(OverviewOptions, new Thickness(1));
        scope.Set(OverviewOptions, FrameworkElement.HeightProperty, double.NaN);
        scope.Set(OverviewOptionsIcon, IconElement.ForegroundProperty, text);
        foreach (var item in _overviewEntries)
        {
            var button = item.Button;
            StyleButton(button, border);
            scope.Set(item.Labels, StackPanel.SpacingProperty, 2d);
            scope.Set(item.Title, TextBlock.FontSizeProperty, list ? 14d : 15d);
            scope.Set(item.Title, TextBlock.ForegroundProperty, text);
            scope.Set(item.Description, TextBlock.ForegroundProperty, secondary);
            if (album)
            {
                scope.Set(item.Description, TextBlock.FontSizeProperty, 11.5d);
                scope.Set(item.Description, UIElement.OpacityProperty, .82d);
                if (button.Content is Grid face) AddAlbumSeal(button, face, stamp, animate, scope);
            }
            scope.Set(item.Icon, IconElement.ForegroundProperty, accent);
            if (list && button.Content is Grid content) AddOverviewMarker(button, content, accent, animate, scope);
        }

        void StyleButton(Button button, Thickness stroke)
        {
            scope.Set(button, FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            scope.Set(button, Control.BackgroundProperty, surface);
            scope.Set(button, Control.BorderBrushProperty, edge);
            scope.Set(button, Control.BorderThicknessProperty, stroke);
            scope.Set(button, Button.FocusVisualPrimaryBrushProperty, accent);
            scope.Set(button, Button.FocusVisualSecondaryBrushProperty, surface);

            // Preserve WinUI's built-in transitions and keyboard/pressed semantics.
            var states = button.Resources;
            scope.OnReset(() => SetPanelControlStates(button));
            states["ButtonBackgroundPointerOver"] = over;
            states["ButtonBackgroundPressed"] = down;
            states["ButtonBorderBrushPointerOver"] = list ? edge : accent;
            states["ButtonBorderBrushPressed"] = accent;
            if (!list && (grouped || button != OverviewOptions)) return;

            LauncherCornerStyle.SetSkinOverride(button, 0);
            scope.OnReset(() => LauncherCornerStyle.SetSkinOverride(button, null));
            scope.Set(button, Control.CornerRadiusProperty, new CornerRadius(0));
        }
    }

    private void AddOverviewScrollBar(Brush surface, Brush accent, SkinLayoutScope scope)
    {
        // Keep the viewer in charge of touch, wheel and keyboard scrolling. Its
        // auto-hiding thumb is replaced by one always-interactive native control.
        scope.Set(CategoryScroll, ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        var bar = new ScrollBar
        {
            Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.MouseIndicator,
            IsTabStop = false, AllowFocusOnInteraction = false, Visibility = Visibility.Collapsed,
            Background = surface, Width = SettingsOverviewLayout.ScrollBarWidth
        };
        AutomationProperties.SetName(bar, _text("settings"));
        AutomationProperties.SetAutomationId(bar, "SettingsOverviewScrollBar");
        bar.Resources["ScrollBarPanningThumbBackground"] = accent;
        bar.Resources["ScrollBarThumbBackground"] = accent;
        bar.Resources["ScrollBarThumbFill"] = accent;
        bar.Resources["ScrollBarTrackFillPointerOver"] = surface;
        bar.Resources["ScrollBarVerticalThumbMinWidth"] = 12d;
        // The stock template also animates Width back to 8 after pointer exit.
        // A MinWidth keeps the actual thumb target usable in that state.
        void EnsureThumbWidth(object sender, RoutedEventArgs args)
        {
            if (VisualTreeHelper.GetChildrenCount(bar) > 0 &&
                VisualTreeHelper.GetChild(bar, 0) is FrameworkElement root &&
                root.FindName("VerticalThumb") is Thumb thumb) thumb.MinWidth = 12;
        }
        bar.Loaded += EnsureThumbWidth;
        var content = new ColumnDefinition();
        var track = new ColumnDefinition { Width = new GridLength(SettingsOverviewLayout.ScrollBarWidth) };
        CategoryNavigation.ColumnDefinitions.Add(content);
        CategoryNavigation.ColumnDefinitions.Add(track);
        Grid.SetColumn(bar, 1);
        Grid.SetRow(bar, 1);
        CategoryNavigation.Children.Add(bar);
        bool updating = false;
        void Scroll(object sender, RangeBaseValueChangedEventArgs args)
        {
            if (!updating && bar.Visibility == Visibility.Visible)
                CategoryScroll.ChangeView(null, args.NewValue, null, true);
        }
        bar.ValueChanged += Scroll;
        scope.OnReset(() =>
        {
            bar.ValueChanged -= Scroll;
            bar.Loaded -= EnsureThumbWidth;
            CategoryNavigation.Children.Remove(bar);
            CategoryNavigation.ColumnDefinitions.Remove(track);
            CategoryNavigation.ColumnDefinitions.Remove(content);
        });
        void Refresh(DependencyObject _, DependencyProperty __)
        {
            var range = SettingsOverviewLayout.ScrollRange(CategoryScroll.ViewportHeight,
                CategoryScroll.ScrollableHeight, CategoryScroll.VerticalOffset);
            if (range.Maximum == 0 || CategoryScroll.Visibility != Visibility.Visible)
            {
                bar.Visibility = Visibility.Collapsed;
                return;
            }
            updating = true;
            try
            {
                bar.Maximum = range.Maximum;
                bar.ViewportSize = bar.LargeChange = range.Page;
                bar.SmallChange = _overviewLayout.TileMinHeight + _overviewLayout.RowGap;
                bar.Value = range.Value;
                bar.Visibility = Visibility.Visible;
            }
            finally { updating = false; }
        }
        foreach (var property in new[] { ScrollViewer.ViewportHeightProperty, ScrollViewer.ScrollableHeightProperty,
                     ScrollViewer.VerticalOffsetProperty, UIElement.VisibilityProperty })
        {
            long token = CategoryScroll.RegisterPropertyChangedCallback(property, Refresh);
            scope.OnReset(() => CategoryScroll.UnregisterPropertyChangedCallback(property, token));
        }
        Refresh(CategoryScroll, UIElement.VisibilityProperty);
    }

    private void AddOverviewMarker(Button button, Grid content, Brush accent, bool animate, SkinLayoutScope scope)
    {
        var marker = new Border
        {
            Width = 4, Height = 28, Background = accent, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            OpacityTransition = animate ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(100) } : null
        };
        AutomationProperties.SetAccessibilityView(marker, AccessibilityView.Raw);
        content.Children.Add(marker);
        void Refresh(DependencyObject _, DependencyProperty __)
        {
            marker.Opacity = button.IsPressed || button.FocusState == FocusState.Keyboard ? 1 :
                button.IsPointerOver ? .85 : 0;
        }
        long over = button.RegisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, Refresh);
        long press = button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, Refresh);
        long focus = button.RegisterPropertyChangedCallback(Control.FocusStateProperty, Refresh);
        scope.OnReset(() =>
        {
            button.UnregisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, over);
            button.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, press);
            button.UnregisterPropertyChangedCallback(Control.FocusStateProperty, focus);
            content.Children.Remove(marker);
        });
        Refresh(button, Control.FocusStateProperty);
    }
}
