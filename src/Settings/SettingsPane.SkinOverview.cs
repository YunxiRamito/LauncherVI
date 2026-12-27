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

    // Keep the real buttons, accessible names and index order. The author and the
    // layout editor can still move the same controls after this base layout is applied.
    internal void ApplySkinOverview(string preset, SkinLayoutScope scope)
    {
        if (!_isOpen || !IsSettingsOverview || _highContrast || preset is not ("tiles" or "list")) return;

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
            list ? SettingsOverviewLayout.ListWidthLimit : SettingsOverviewLayout.TileWidthLimit);
        LayoutOverviewFrame(BackButton.Visibility == Visibility.Visible);
        LayoutOverviewTiles(force: true);
        StyleSkinOverview(list, scope);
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

    private void StyleSkinOverview(bool list, SkinLayoutScope scope)
    {
        var (surface, over, down, text, secondary, accent, edge) = SkinSettingsColors(list);
        var border = list ? new Thickness(0, 0, 0, 1) : new Thickness(2, 2, 2, 4);
        bool animate = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        AddOverviewScrollHint(accent, animate, scope);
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
            if (!list && button != OverviewOptions) return;

            LauncherCornerStyle.SetSkinOverride(button, 0);
            scope.OnReset(() => LauncherCornerStyle.SetSkinOverride(button, null));
            scope.Set(button, Control.CornerRadiusProperty, new CornerRadius(0));
        }
    }

    // WinUI fades the interactive scrollbar when idle. Keep a passive cue just
    // outside the frame, so the native drag target and the labels stay untouched.
    private void AddOverviewScrollHint(Brush accent, bool animate, SkinLayoutScope scope)
    {
        // WinUI composition transitions require the same transform family. Mixing
        // a XAML RenderTransform with OpacityTransition makes the entire page fail.
        var hint = new Border
        {
            Width = 2, Background = accent, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            OpacityTransition = animate ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(100) } : null
        };
        AutomationProperties.SetAccessibilityView(hint, AccessibilityView.Raw);
        Grid.SetRow(hint, 1);
        CategoryNavigation.Children.Add(hint);
        scope.OnReset(() => CategoryNavigation.Children.Remove(hint));
        void Refresh(DependencyObject _, DependencyProperty __)
        {
            var (top, height) = SettingsOverviewLayout.ScrollHint(CategoryScroll.ViewportHeight,
                CategoryScroll.ScrollableHeight, CategoryScroll.VerticalOffset);
            hint.Opacity = height > 0 && CategoryScroll.Visibility == Visibility.Visible ? .8 : 0;
            if (hint.Height != height) hint.Height = height;
            hint.Translation = new System.Numerics.Vector3(6, (float)top, 0);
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
            bool selected = _lastCategoryIndex >= 0 && _lastCategoryIndex < _categories.Length &&
                _categories[_lastCategoryIndex] == button;
            marker.Opacity = button.IsPressed || button.FocusState == FocusState.Keyboard ? 1 :
                button.IsPointerOver ? .85 : selected ? .7 : 0;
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
