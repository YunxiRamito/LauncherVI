using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Keep one Button per command, including its automation ID, click handler and focus layer.
    private sealed record OverviewEntry(Button Button, StackPanel Group, int Position, Grid Row,
        StackPanel Tile, TextBlock Title, TextBlock Description);

    private readonly List<OverviewEntry> _overviewEntries = [];
    private bool _showingOverview;
    private int _overviewColumnCount = 1;

    private void InitializeOverview()
    {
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
                    FontSize = 34, Foreground = (Brush)Resources["AccentStrongBrush"],
                    Margin = new Thickness(0, 0, 0, 9)
                };
                var title = new TextBlock
                {
                    FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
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
                _overviewEntries.Add(new(button, group, position, row, tile, title, description));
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
            ToolTipService.SetToolTip(item.Button, _showingOverview ? item.Description.Text : item.Title.Text);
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
            ToolTipService.SetToolTip(item.Button, overview ? item.Description.Text : item.Title.Text);
        }
        NavSearchHost.MaxWidth = overview ? 368 : double.PositiveInfinity;
        NavSearchHost.Margin = overview ? new Thickness(0, 0, 0, 14) : new Thickness(2, 2, 8, 8);
        NavSearchBox.FontSize = overview ? 14 : 12.5;
        NavSearchBox.MinHeight = overview ? 36 : 32;
        NavSearchEmptyText.TextAlignment = overview ? TextAlignment.Center : TextAlignment.Left;
        OverviewTiles.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        if (!overview || _reduceMotion || _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed) return;
        var visual = ElementCompositionPreview.GetElementVisual(OverviewTiles);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1, visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1)));
        fade.Duration = TimeSpan.FromMilliseconds(160);
        visual.StartAnimation("Opacity", fade);
    }

    private void LayoutOverviewTiles()
    {
        _overviewColumnCount = ActualWidth switch { >= 800 => 4, >= 605 => 3, >= 390 => 2, _ => 1 };
        if (OverviewTiles.ColumnDefinitions.Count != _overviewColumnCount)
        {
            OverviewTiles.ColumnDefinitions.Clear();
            for (int i = 0; i < _overviewColumnCount; i++)
                OverviewTiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        int count = 0;
        double height = Math.Clamp((ActualHeight - 155) / 3, 108, 144);
        foreach (var button in NavigationButtons())
        {
            int row = count / _overviewColumnCount;
            if (row >= OverviewTiles.RowDefinitions.Count)
                OverviewTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(button, row);
            Grid.SetColumn(button, count % _overviewColumnCount);
            button.Height = height;
            count++;
        }
        int rows = (count + _overviewColumnCount - 1) / _overviewColumnCount;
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
