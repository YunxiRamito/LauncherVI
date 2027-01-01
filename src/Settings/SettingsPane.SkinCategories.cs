using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Keep the original commands, UIA ids, localized titles and search targets.
    // The skin owns only the arrangement while a settings detail is visible.
    private string? _detailCategoryPreset;
    private SkinLayoutScope? _detailCategoryScope;
    private bool? _detailTabs;
    private bool HasDetailCategories => _detailCategoryPreset != null && IsSettingsDetail && !_highContrast;

    private void ApplyDetailCategories(string preset, SkinLayoutScope scope)
    {
        _detailCategoryPreset = preset;
        scope.OnReset(() =>
        {
            _detailCategoryPreset = null;
            ResetDetailCategories();
            InvalidateCategoryLayout();
        });
        InvalidateCategoryLayout();
    }

    private void InvalidateCategoryLayout()
    {
        _navigationLayout = null;
        _lastResponsiveLayout = null;
        _lastDetailResponsiveLayout = null;
        if (_isOpen && !_isClosing)
        {
            SyncCategoryDial();
            UpdateResponsiveLayout();
        }
    }

    private void ResetDetailCategories()
    {
        _detailCategoryScope?.Dispose();
        _detailCategoryScope = null;
        _detailTabs = null;
    }

    private void LayoutDetailCategories(bool tabs)
    {
        if (_detailTabs == tabs) return;
        ResetDetailCategories();
        _detailTabs = tabs;
        var layout = _detailCategoryScope = new SkinLayoutScope();
        var colors = SkinSettingsColors(list: true);
        var activeInk = colors.Surface;
        var activeFill = colors.Text;
        var padding = tabs ? new Thickness(12, 4, 12, 4) : new Thickness(12, 7, 8, 7);
        layout.Set(PaneHeader, UIElement.VisibilityProperty, Visibility.Collapsed);
        layout.Set(CategoryNavigation, FrameworkElement.MarginProperty, tabs ? new Thickness(12, 4, 12, 4) : new Thickness(14, 12, 4, 12));
        layout.Set(CategoryList, FrameworkElement.MarginProperty, new Thickness(0));
        layout.Set(OverviewTiles, FrameworkElement.MaxWidthProperty, double.PositiveInfinity);
        layout.Set(OverviewTiles, Grid.ColumnSpacingProperty, 3d);
        layout.Set(OverviewTiles, Grid.RowSpacingProperty, 3d);
        layout.Set(CategoryScroll, ScrollViewer.HorizontalScrollModeProperty, tabs ? ScrollMode.Enabled : ScrollMode.Disabled);
        layout.Set(CategoryScroll, ScrollViewer.HorizontalScrollBarVisibilityProperty, tabs ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        layout.Set(CategoryScroll, ScrollViewer.VerticalScrollModeProperty, tabs ? ScrollMode.Disabled : ScrollMode.Enabled);
        layout.Set(CategoryScroll, ScrollViewer.VerticalScrollBarVisibilityProperty, tabs ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        if (tabs)
        {
            PointerEventHandler wheel = ScrollCategoryTabs;
            CategoryScroll.AddHandler(UIElement.PointerWheelChangedEvent, wheel, true);
            layout.OnReset(() => CategoryScroll.RemoveHandler(UIElement.PointerWheelChangedEvent, wheel));
        }

        var rows = OverviewTiles.RowDefinitions.ToArray();
        var columns = OverviewTiles.ColumnDefinitions.ToArray();
        OverviewTiles.RowDefinitions.Clear();
        OverviewTiles.ColumnDefinitions.Clear();
        layout.OnReset(() =>
        {
            OverviewTiles.RowDefinitions.Clear();
            OverviewTiles.ColumnDefinitions.Clear();
            foreach (var row in rows) OverviewTiles.RowDefinitions.Add(row);
            foreach (var column in columns) OverviewTiles.ColumnDefinitions.Add(column);
        });

        int visible = 0;
        foreach (var item in _overviewEntries)
        {
            var button = item.Button;
            if (button.Visibility != Visibility.Visible) continue;
            if (tabs) OverviewTiles.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            else OverviewTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.Set(button, Grid.ColumnSpanProperty, 1);
            layout.Set(button, Grid.ColumnProperty, tabs ? visible : 0);
            layout.Set(button, Grid.RowProperty, tabs ? 0 : visible);
            visible++;
            bool active = button == _categories[_selectedIndex];
            Brush ink = active ? activeInk : colors.Text;
            layout.Set(item.Icon, UIElement.VisibilityProperty, Visibility.Collapsed);
            layout.Set(item.Labels, Grid.RowProperty, 0);
            layout.Set(item.Labels, Grid.ColumnProperty, 0);
            layout.Set(item.Labels, Grid.ColumnSpanProperty, 2);
            if (button.Content is Grid content &&
                SkinSlotArt.Create(_categoryArtPack, item.Slot, item.Icon.Glyph, tabs ? 24 : 36) is { } art)
            {
                art.Margin = new Thickness(0, 0, 7, 0);
                content.Children.Add(art);
                layout.OnReset(() => content.Children.Remove(art));
                layout.Set(item.Labels, Grid.ColumnProperty, 1);
                layout.Set(item.Labels, Grid.ColumnSpanProperty, 1);
            }
            layout.Set(item.Title, TextBlock.ForegroundProperty, ink);
            layout.Set(item.Title, TextBlock.TextAlignmentProperty, tabs ? TextAlignment.Center : TextAlignment.Left);
            layout.Set(item.Title, TextBlock.FontSizeProperty, 14d);
            layout.Set(item.Description, TextBlock.TextAlignmentProperty, TextAlignment.Left);
            layout.Set(item.Description, TextBlock.ForegroundProperty, active ? activeInk : colors.Secondary);
            if (tabs) layout.Set(item.Description, UIElement.VisibilityProperty, Visibility.Collapsed);
            layout.Set(button, FrameworkElement.MinHeightProperty, tabs ? 36d : 52d);
            layout.Set(button, Control.PaddingProperty, padding);
            layout.Set(button, Control.BackgroundProperty, active ? activeFill : colors.Surface);
            layout.Set(button, Control.BorderThicknessProperty, new Thickness(1));
            layout.Set(button, Control.BorderBrushProperty, active ? activeFill : colors.Edge);
            layout.Set(button, Control.CornerRadiusProperty, new CornerRadius(0));
            layout.Set(button, Button.FocusVisualPrimaryBrushProperty, colors.Accent);
            // The control's keyboard focus brush belongs to its visual tree. Give
            // pointer/pressed resources independent values with their own lifetime.
            var states = button.Resources;
            layout.OnReset(() => SetPanelControlStates(button));
            states["ButtonBackgroundPointerOver"] = new SolidColorBrush((active ? activeFill : colors.Hover).Color);
            states["ButtonBackgroundPressed"] = new SolidColorBrush((active ? activeFill : colors.Pressed).Color);
            states["ButtonBorderBrushPointerOver"] = new SolidColorBrush(colors.Accent.Color);
            states["ButtonBorderBrushPressed"] = new SolidColorBrush(colors.Accent.Color);
        }
        var selected = _categories[_selectedIndex];
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_detailCategoryScope == layout && selected.IsLoaded)
                selected.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void ScrollCategoryTabs(object sender, PointerRoutedEventArgs args)
    {
        if (!HasDetailCategories || _detailTabs != true || CategoryScroll.ScrollableWidth <= 0) return;
        var input = args.GetCurrentPoint(CategoryScroll).Properties;
        if (input.IsHorizontalMouseWheel || input.MouseWheelDelta == 0) return;
        double offset = Math.Clamp(CategoryScroll.HorizontalOffset - input.MouseWheelDelta, 0, CategoryScroll.ScrollableWidth);
        CategoryScroll.ChangeView(offset, null, null, true);
        args.Handled = true;
    }

    private bool HandleDetailCategoryKey(int category, VirtualKey key)
    {
        if (category < 0 || !HasDetailCategories) return false;
        bool tabs = _detailTabs == true;
        if (key == (tabs ? VirtualKey.Down : VirtualKey.Right))
        {
            OpenCategoryPage(category, focusDetail: true);
            return true;
        }
        if (key != (tabs ? VirtualKey.Left : VirtualKey.Up) && key != (tabs ? VirtualKey.Right : VirtualKey.Down))
            return false;
        var items = NavigationButtons().ToArray();
        int at = Array.IndexOf(items, _categories[category]);
        if (at < 0) return false;
        int step = key is VirtualKey.Left or VirtualKey.Up ? -1 : 1;
        FocusControl(items[(at + items.Length + step) % items.Length]);
        return true;
    }
}
