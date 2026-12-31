using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private sealed record OverviewEntry(Button Button, FontIcon Icon, StackPanel Labels, TextBlock Title, TextBlock Description)
    {
        internal Grid? Artwork { get; set; }
        internal string Slot => "settings." + ((string)Button.Tag).ToLowerInvariant();
    }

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
        bool skin = _overviewPreset != "native";
        double inset = skin ? Math.Clamp((ActualHeight - 240) * .055, 8, 28)
            : Math.Max((ActualHeight - 574) / 2, Math.Clamp((ActualHeight - 330) * .12, 8, 40));
        bool inlineBack = showBack && ActualHeight < 360;
        Grid.SetRow(CategoryNavigation, inlineBack ? 0 : 1);
        Grid.SetRowSpan(CategoryNavigation, inlineBack ? 2 : 1);
        var frame = skin ? SettingsOverviewLayout.Frame(ActualWidth, inlineBack, _overviewPreset)
            : (Left: 20d, Width: 0d, Right: 20d);
        double headerLeft = skin ? Math.Max(8, frame.Left - (inlineBack ? 46 : 0)) : 16;
        PaneHeader.Margin = new Thickness(headerLeft, showBack ? 8 : inset, 16, showBack ? 8 : 0);
        double bottom = (showBack ? 8 : inset) + (_overviewPreset == "album" ? 10 : 0);
        CategoryNavigation.Margin = new Thickness(frame.Left, inlineBack ? 8 : 0, frame.Right, bottom);
        NavSearchHost.MaxWidth = skin ? frame.Width : Math.Clamp(ActualWidth * .42, 270, 368);
        double side = !skin && inlineBack ? 42 : 0;
        double gap = skin ? Math.Clamp((ActualHeight - 240) * .04, 8, 18) : Math.Clamp((ActualHeight - 240) * .065, 8, 28);
        SkinLayoutScope.NativeMargin(NavSearchHost, new Thickness(side, 0, side, gap));
        NavSearchBox.MinHeight = ActualHeight < 400 ? 32 : 36;
        OverviewTiles.MaxWidth = skin ? frame.Width : Math.Clamp(ActualWidth * .88, 960, 1160);
    }

    private void LayoutOverviewTiles(bool force = false)
    {
        if (!force && CategoryScroll.Visibility != Visibility.Visible) return;
        var items = _overviewEntries.Where(item => item.Button.Visibility == Visibility.Visible && item.Button.IsEnabled).ToArray();
        double width = Math.Min(OverviewTiles.MaxWidth, CategoryScroll.ActualWidth);
        var layout = SettingsOverviewLayout.Measure(width, CategoryScroll.ActualHeight, items.Length,
            CategoryScroll.XamlRoot?.RasterizationScale ?? 1, _overviewPreset);
        _overviewLayout = layout;
        bool album = _overviewPreset == "album";
        bool horizontal = !album && layout.IconBesideText;
        // The page already animates as a unit. Skin ordering may change grid cells
        // during the first layout pass, before the final viewport is measured.
        int tracks = layout.Columns * layout.TrackSpan;
        while (OverviewTiles.ColumnDefinitions.Count < tracks)
            OverviewTiles.ColumnDefinitions.Add(new ColumnDefinition());
        while (OverviewTiles.ColumnDefinitions.Count > tracks)
            OverviewTiles.ColumnDefinitions.RemoveAt(OverviewTiles.ColumnDefinitions.Count - 1);
        while (OverviewTiles.RowDefinitions.Count < layout.Rows)
            OverviewTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (OverviewTiles.RowDefinitions.Count > layout.Rows)
            OverviewTiles.RowDefinitions.RemoveAt(OverviewTiles.RowDefinitions.Count - 1);
        bool tiles = _overviewPreset == "tiles";
        bool list = _overviewPreset == "list";
        OverviewTiles.ColumnSpacing = album ? layout.RowGap : horizontal && !tiles ? 8 : 12;
        OverviewTiles.RowSpacing = layout.RowGap;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            Grid.SetColumn(item.Button, layout.Track(i, items.Length));
            Grid.SetColumnSpan(item.Button, layout.TrackSpan);
            Grid.SetRow(item.Button, i / layout.Columns);
            item.Button.MinHeight = layout.TileMinHeight;
            item.Button.Padding = album ? new Thickness(7, 7, 7, 8)
                : tiles ? new Thickness(12, 4, 12, 4) : list ? new Thickness(0, 4, 12, 4)
                : horizontal ? new Thickness(10, 5, 10, 5) : new Thickness(6, 8, 6, 8);
            Grid.SetColumnSpan(item.Icon, horizontal ? 1 : 2);
            Grid.SetColumnSpan(item.Labels, horizontal ? 1 : 2);
            Grid.SetColumn(item.Labels, horizontal ? 1 : 0);
            Grid.SetRow(item.Labels, horizontal ? 0 : 1);
            item.Icon.FontSize = list ? 20 : tiles ? 22 : horizontal ? 24 : Math.Clamp(Math.Round(layout.TileMinHeight * .23), 28, 36);
            item.Icon.Margin = horizontal ? new Thickness(list ? 16 : 0, 0, tiles || list ? 12 : 14, 0) : new Thickness(0, 0, 0, 9);
            if (item.Artwork is { } art)
            {
                Grid.SetColumnSpan(art, horizontal ? 1 : 2);
                art.Width = art.Height = album ? Math.Clamp(layout.TileMinHeight - 68, 58, 68) : horizontal ? 40 : 54;
                art.Margin = horizontal ? item.Icon.Margin : new Thickness(0, 0, 0, album ? 4 : 5);
            }
            item.Title.TextAlignment = item.Description.TextAlignment = horizontal ? TextAlignment.Left : TextAlignment.Center;
            if (!tiles && !list) item.Title.FontSize = horizontal ? 14 : 15;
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
            VirtualKey.Up => _overviewLayout.Above(index, items.Length),
            VirtualKey.Left when index % columns > 0 => index - 1,
            VirtualKey.Right when (index + 1) % columns != 0 && index + 1 < items.Length => index + 1,
            _ => index
        };
        if (next < 0 || next == index) return;
        _lastCategoryIndex = Array.IndexOf(_categories, items[next]);
        FocusControl(items[next]);
    }
}
