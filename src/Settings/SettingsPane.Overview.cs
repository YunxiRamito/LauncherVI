using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private sealed record OverviewEntry(Button Button, FontIcon Icon, StackPanel Labels, TextBlock Title, TextBlock Description);

    private readonly List<OverviewEntry> _overviewEntries = [];
    private bool _showingOverview;
    private SettingsOverviewLayout _overviewLayout = SettingsOverviewLayout.Measure(0, 0, 0, 1);

    private void InitializeOverview()
    {
        // Measure the scroll viewport after search and the optional Back button
        // have taken their space. Keep the same controls alive across resizes.
        CategoryScroll.SizeChanged += (_, _) =>
        {
            if (_showingOverview) LayoutOverviewTiles();
        };
        foreach (var button in OverviewTiles.Children.OfType<Button>())
        {
            var glyph = new FontIcon
            {
                Glyph = (string)button.Content, VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Foreground = (Brush)Resources["AccentStrongBrush"]
            };
            var title = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Resources["TextBrush"]
            };
            var description = new TextBlock
            {
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Resources["MutedBrush"]
            };
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { title, description } };
            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition());
            content.Children.Add(glyph);
            content.Children.Add(labels);
            button.Content = content;
            SetPanelControlStates(button);
            _overviewEntries.Add(new(button, glyph, labels, title, description));
        }
    }

    private void LocalizeOverview()
    {
        foreach (var item in _overviewEntries)
        {
            item.Title.Text = NavigationLabel(Array.IndexOf(_categories, item.Button));
            item.Description.Text = _text("settingsOverview" + item.Button.Name[..^"Button".Length]);
            AutomationProperties.SetHelpText(item.Button, item.Description.Text);
        }
    }

    private void SetOverviewMode(bool overview)
    {
        _showingOverview = overview;
        OverviewTiles.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayoutOverviewFrame(bool showBack)
    {
        // On a short window opened from a deep link, keep Back beside search.
        double inset = Math.Max((ActualHeight - 574) / 2, Math.Clamp((ActualHeight - 330) * .12, 8, 40));
        bool inlineBack = showBack && ActualHeight < 360;
        Grid.SetRow(CategoryNavigation, inlineBack ? 0 : 1);
        Grid.SetRowSpan(CategoryNavigation, inlineBack ? 2 : 1);
        PaneHeader.Margin = new Thickness(16, showBack ? 8 : inset, 16, showBack ? 8 : 0);
        CategoryNavigation.Margin = new Thickness(20, inlineBack ? 8 : 0, 20, showBack ? 8 : inset);
        NavSearchHost.MaxWidth = Math.Clamp(ActualWidth * .42, 270, 368);
        double side = inlineBack ? 42 : 0;
        SkinLayoutScope.NativeMargin(NavSearchHost, new Thickness(side, 0, side, Math.Clamp((ActualHeight - 240) * .065, 8, 28)));
        NavSearchBox.MinHeight = ActualHeight < 400 ? 32 : 36;
        OverviewTiles.MaxWidth = Math.Clamp(ActualWidth * .88, 960, 1160);
    }

    private void LayoutOverviewTiles()
    {
        if (CategoryScroll.Visibility != Visibility.Visible) return;
        var items = _overviewEntries.Where(item => item.Button.Visibility == Visibility.Visible && item.Button.IsEnabled).ToArray();
        double width = Math.Min(OverviewTiles.MaxWidth, CategoryScroll.ActualWidth);
        var layout = SettingsOverviewLayout.Measure(width, CategoryScroll.ActualHeight, items.Length,
            CategoryScroll.XamlRoot?.RasterizationScale ?? 1);
        _overviewLayout = layout;
        bool horizontal = layout.IconBesideText;
        bool animate = !_reduceMotion && !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        if (!animate) OverviewTiles.ChildrenTransitions = null;
        else if (OverviewTiles.ChildrenTransitions is not { Count: > 0 })
            OverviewTiles.ChildrenTransitions =
            [
                new EntranceThemeTransition { FromVerticalOffset = 6, IsStaggeringEnabled = false },
                new RepositionThemeTransition { IsStaggeringEnabled = false }
            ];
        while (OverviewTiles.ColumnDefinitions.Count < layout.Columns)
            OverviewTiles.ColumnDefinitions.Add(new ColumnDefinition());
        while (OverviewTiles.ColumnDefinitions.Count > layout.Columns)
            OverviewTiles.ColumnDefinitions.RemoveAt(OverviewTiles.ColumnDefinitions.Count - 1);
        while (OverviewTiles.RowDefinitions.Count < layout.Rows)
            OverviewTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (OverviewTiles.RowDefinitions.Count > layout.Rows)
            OverviewTiles.RowDefinitions.RemoveAt(OverviewTiles.RowDefinitions.Count - 1);
        OverviewTiles.ColumnSpacing = horizontal ? 8 : 12;
        OverviewTiles.RowSpacing = layout.RowGap;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            Grid.SetColumn(item.Button, i % layout.Columns);
            Grid.SetRow(item.Button, i / layout.Columns);
            item.Button.MinHeight = layout.TileMinHeight;
            item.Button.Padding = horizontal ? new Thickness(10, 5, 10, 5) : new Thickness(6, 8, 6, 8);
            Grid.SetColumnSpan(item.Icon, horizontal ? 1 : 2);
            Grid.SetColumnSpan(item.Labels, horizontal ? 1 : 2);
            Grid.SetColumn(item.Labels, horizontal ? 1 : 0);
            Grid.SetRow(item.Labels, horizontal ? 0 : 1);
            item.Icon.FontSize = horizontal ? 24 : Math.Clamp(Math.Round(layout.TileMinHeight * .23), 28, 36);
            item.Icon.Margin = horizontal ? new Thickness(0, 0, 14, 0) : new Thickness(0, 0, 0, 9);
            item.Title.TextAlignment = item.Description.TextAlignment = horizontal ? TextAlignment.Left : TextAlignment.Center;
            item.Title.FontSize = horizontal ? 14 : 15;
        }
    }

    private void MoveOverviewFocus(int category, VirtualKey key)
    {
        var items = NavigationButtons().ToArray();
        int index = category < 0 ? -1 : Array.IndexOf(items, _categories[category]);
        int columns = _overviewLayout.Columns;
        if (items.Length == 0 || (key == VirtualKey.Up && index < columns))
        {
            FocusControl(NavSearchBox);
            return;
        }
        int next = key switch
        {
            VirtualKey.Down => _overviewLayout.Below(index, items.Length),
            VirtualKey.Up => index - columns,
            VirtualKey.Left when index % columns > 0 => index - 1,
            VirtualKey.Right when (index + 1) % columns != 0 && index + 1 < items.Length => index + 1,
            _ => index
        };
        if (next < 0 || next == index) return;
        _lastCategoryIndex = Array.IndexOf(_categories, items[next]);
        FocusControl(items[next]);
    }
}
