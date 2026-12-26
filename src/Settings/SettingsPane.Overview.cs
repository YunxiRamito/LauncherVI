using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Keep one Button per command, including its automation ID, click handler and focus layer.
    private sealed record OverviewEntry(Button Button, StackPanel Group, int Position, Grid Row,
        StackPanel Tile, FontIcon Icon, TextBlock Title, TextBlock Description);

    private readonly List<OverviewEntry> _overviewEntries = [];
    private bool _showingOverview;
    private int _overviewColumnCount = 1;

    private void InitializeOverview()
    {
        // The scroll viewport accounts for the actual search field, optional back
        // button and DPI. It stays constrained even when the tiles need scrolling.
        CategoryScroll.SizeChanged += (_, _) =>
        {
            if (_showingOverview) LayoutOverviewTiles();
        };
        foreach (var group in new[] { BasicsGroup, GameGroup, LauncherGroup })
        {
            for (int position = 0; position < group.Children.Count; position++)
            {
                if (group.Children[position] is not Button button) continue;
                int index = Array.IndexOf(_categories, button);
                if (index < 0 || SectionOf(index) != ShellPage.Settings) continue;
                var glyph = new FontIcon
                {
                    Glyph = button == GeneralButton ? "\uE713" : (_categoryIcons[index] as FontIcon)?.Glyph ?? "\uE8F2",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Foreground = (Brush)Resources["AccentStrongBrush"]
                };
                var title = new TextBlock
                {
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.WrapWholeWords, MaxLines = 2,
                    TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = (Brush)Resources["TextBrush"]
                };
                var description = new TextBlock
                {
                    FontSize = 12, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)Resources["MutedBrush"]
                };
                var tile = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
                    Children = { glyph, title, description }
                };
                var row = (Grid)button.Content;
                button.Content = null;
                button.Content = new Grid { Children = { row, tile } };
                _overviewEntries.Add(new(button, group, position, row, tile, glyph, title, description));
            }
        }
    }

    private void LocalizeOverview()
    {
        foreach (var item in _overviewEntries)
        {
            item.Title.Text = NavigationLabel(Array.IndexOf(_categories, item.Button));
            string key = "settingsOverview" + item.Button.Name[..^"Button".Length];
            item.Description.Text = _text(key);
            AutomationProperties.SetHelpText(item.Button, item.Description.Text);
        }
    }

    private void SetOverviewMode(bool overview)
    {
        if (_showingOverview == overview) return;
        _showingOverview = overview;
        foreach (var item in _overviewEntries)
        {
            if (overview)
            {
                item.Group.Children.Remove(item.Button);
                OverviewTiles.Children.Add(item.Button);
            }
            else
            {
                OverviewTiles.Children.Remove(item.Button);
                item.Group.Children.Insert(item.Position, item.Button);
            }
            item.Row.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
            item.Tile.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!overview)
        {
            NavSearchHost.MaxWidth = double.PositiveInfinity;
            NavSearchHost.Margin = new Thickness(2, 2, 8, 8);
            NavSearchBox.MinHeight = 32;
        }
        NavSearchBox.FontSize = overview ? 14 : 12.5;
        NavSearchEmptyText.TextAlignment = overview ? TextAlignment.Center : TextAlignment.Left;
        OverviewTiles.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayoutOverviewFrame(bool showBack)
    {
        // Centre the search field and the three rows together on tall windows.
        // On shorter windows leave as much space as possible to the categories.
        const double maxGroupHeight = 36 + 30 + 3 * 192 + 2 * 16;
        double inset = Math.Max((ActualHeight - maxGroupHeight) / 2,
            Math.Clamp((ActualHeight - 360) * .14, 8, 60));
        PaneHeader.Margin = new Thickness(16, showBack ? 8 : inset, 16, showBack ? 8 : 0);
        CategoryNavigation.Margin = new Thickness(20, 0, 20, showBack ? 8 : inset);
        NavSearchHost.MaxWidth = Math.Clamp(ActualWidth * .42, 270, 368);
        NavSearchHost.Margin = new Thickness(0, 0, 0, Math.Clamp((ActualHeight - 240) * .065, 8, 30));
        NavSearchBox.MinHeight = ActualHeight < 400 ? 32 : 36;
        OverviewTiles.MaxWidth = Math.Clamp(ActualWidth * .84, 944, 1248);
    }

    private void LayoutOverviewTiles()
    {
        double viewport = CategoryScroll.ActualHeight;
        bool shortPage = ActualHeight < 400 || viewport < 320;
        _overviewColumnCount = ActualWidth switch
        {
            >= 800 => 4,
            >= 450 when shortPage => 4,
            >= 540 => 3,
            >= 360 => 2,
            _ => 1
        };
        if (OverviewTiles.ColumnDefinitions.Count != _overviewColumnCount)
        {
            OverviewTiles.ColumnDefinitions.Clear();
            for (int i = 0; i < _overviewColumnCount; i++)
                OverviewTiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        var items = _overviewEntries.Where(item => item.Button.Visibility == Visibility.Visible && item.Button.IsEnabled).ToArray();
        int rows = (items.Length + _overviewColumnCount - 1) / _overviewColumnCount;
        double rowGap = viewport < 230 ? 5 : shortPage ? 8 : ActualHeight < 600 ? 12 : 16;
        OverviewTiles.ColumnSpacing = ActualWidth < 590 ? 6 : 12;
        OverviewTiles.RowSpacing = rowGap;
        // WinUI rounds each row and gap separately at fractional display scales.
        // Reserve one physical pixel per row so the last row stays inside the viewport.
        double scale = CategoryScroll.XamlRoot?.RasterizationScale ?? 1;
        double pixels = Math.Floor(viewport * scale) - Math.Ceiling(rowGap * scale) * Math.Max(0, rows - 1);
        double height = Math.Clamp((Math.Floor(pixels / Math.Max(rows, 1)) - 1) / scale, 40, 192);
        bool namesOnly = height < 106 || ActualWidth < 590;
        double iconSize = namesOnly ? 22 : Math.Clamp(Math.Round(height * .23), 24, 44);
        for (int count = 0; count < items.Length; count++)
        {
            var item = items[count];
            var button = item.Button;
            item.Icon.Visibility = height < 68 ? Visibility.Collapsed : Visibility.Visible;
            item.Title.MaxLines = height < 52 || height is >= 68 and < 80 ? 1 : 2;
            item.Icon.FontSize = iconSize;
            item.Icon.Margin = new Thickness(0, 0, 0, namesOnly ? 5 : height < 150 ? 8 : 12);
            item.Title.FontSize = namesOnly ? 13 : height < 130 ? 14 : height < 170 ? 16 : 17;
            item.Description.Visibility = namesOnly ? Visibility.Collapsed : Visibility.Visible;
            item.Description.FontSize = height < 130 ? 11 : height < 170 ? 12 : 13;
            int row = count / _overviewColumnCount;
            if (row >= OverviewTiles.RowDefinitions.Count)
                OverviewTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(button, row);
            Grid.SetColumn(button, count % _overviewColumnCount);
            button.Height = height;
        }
        while (OverviewTiles.RowDefinitions.Count > rows)
            OverviewTiles.RowDefinitions.RemoveAt(OverviewTiles.RowDefinitions.Count - 1);
    }

    private void MoveOverviewFocus(int category, VirtualKey key)
    {
        var items = NavigationButtons().ToArray();
        int index = category < 0 ? -1 : Array.IndexOf(items, _categories[category]);
        if (items.Length == 0 || (key == VirtualKey.Up && index < _overviewColumnCount))
        {
            FocusControl(NavSearchBox);
            return;
        }
        int next = key switch
        {
            VirtualKey.Down => index < 0 ? 0 : Math.Min(index + _overviewColumnCount, items.Length - 1),
            VirtualKey.Up => index - _overviewColumnCount,
            VirtualKey.Left when index % _overviewColumnCount > 0 => index - 1,
            VirtualKey.Right when (index + 1) % _overviewColumnCount != 0 && index + 1 < items.Length => index + 1,
            _ => index
        };
        if (next < 0 || next == index) return;
        _lastCategoryIndex = Array.IndexOf(_categories, items[next]);
        FocusControl(items[next]);
    }
}
