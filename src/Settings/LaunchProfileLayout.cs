using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>Shared navigation and field layout for the profile editor and quick settings.</summary>
internal sealed class LaunchProfileTab
{
    internal PortProfilePage Page { get; }
    internal Button Button { get; }
    private readonly TextBlock _title;
    private readonly FontIcon _icon;
    private readonly TextBlock _count;
    private readonly Border _marker;
    private readonly Brush _text, _muted, _selected, _soft;
    private readonly Brush _clear = new SolidColorBrush(Colors.Transparent);

    internal LaunchProfileTab(PortProfilePage page, string locale, string glyph, ResourceDictionary palette,
        bool flyout, bool animate)
    {
        Page = page;
        Brush ColorFor(string role) => (Brush)palette[(flyout ? "Fp" : "Pane") + role + "Brush"];
        _text = ColorFor("Text");
        _muted = ColorFor("Muted");
        _selected = ColorFor("OnAccentSoft");
        _soft = ColorFor("AccentSoft");
        var body = new Grid { ColumnSpacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _icon = new FontIcon
        {
            Glyph = string.IsNullOrWhiteSpace(glyph) ? "\uE713" : glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
        };
        _title = new TextBlock
        {
            Text = page.Title(locale), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _count = new TextBlock
        {
            FontSize = 11, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_title, 1);
        Grid.SetColumn(_count, 2);
        body.Children.Add(_icon);
        body.Children.Add(_title);
        body.Children.Add(_count);

        _marker = new Border
        {
            Background = ColorFor("Accent"), Height = 2, Width = 24, CornerRadius = new CornerRadius(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
        };
        var content = new Grid { MinHeight = 34 };
        body.Margin = new Thickness(5, 6, 5, 6);
        content.Children.Add(body);
        content.Children.Add(_marker);
        Button = new Button
        {
            Content = content, Tag = page.Id, Padding = new Thickness(0), MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = _clear,
            FocusVisualPrimaryBrush = ColorFor("Accent"), FocusVisualSecondaryBrush = _soft,
        };
        if (!flyout)
            Button.Style = (Style)palette["PaneSubPagePillStyle"];
        if (animate)
        {
            LauncherButtonMotion.AttachFade(_marker);
            LauncherButtonMotion.AttachFade(_count);
        }
        AutomationProperties.SetAutomationId(Button, (flyout ? "ParamsFlyoutTab_" : "PortProfileTab_") + page.Id);
        AutomationProperties.SetName(Button, _title.Text);
        string description = page.Description(locale);
        ToolTipService.SetToolTip(Button, description.Length > 0 ? $"{_title.Text}\n{description}" : _title.Text);
    }

    internal void Update(string activeId, int modified, string modifiedLabel)
    {
        bool active = string.Equals(Page.Id, activeId, StringComparison.OrdinalIgnoreCase);
        Button.Background = active ? _soft : _clear;
        _marker.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _title.Foreground = active ? _selected : _text;
        _icon.Foreground = _count.Foreground = active ? _selected : _muted;
        _count.Text = modified.ToString(CultureInfo.InvariantCulture);
        _count.Visibility = modified > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(Button, modified > 0 ? $"{modifiedLabel} {modified}" : string.Empty);
    }

    internal static Grid CreateStrip(IReadOnlyList<LaunchProfileTab> tabs)
    {
        var strip = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        if (tabs.Count == 0) return strip;
        // Reserve space for the glyph, padding and a two-digit modified count. Measure the
        // localized titles once, before the Grid constrains them. Long titles can still wrap.
        double preferred = 120;
        foreach (var tab in tabs)
        {
            tab._title.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            preferred = Math.Max(preferred, tab._title.DesiredSize.Width + 53);
            strip.Children.Add(tab.Button);
        }
        int previous = 0;
        void ArrangeTabs(double width)
        {
            // Balance the last row (e.g. 3 + 2), keeping the same Button instances and focus.
            int capacity = Math.Clamp((int)(width / preferred), width >= 270 ? 2 : 1, 6);
            int rows = (tabs.Count + capacity - 1) / capacity;
            if (previous == rows) return;
            previous = rows;
            int wide = (tabs.Count + rows - 1) / rows;
            int narrow = tabs.Count / rows;
            int columns = wide == narrow ? wide : wide * narrow;
            strip.RowDefinitions.Clear();
            strip.ColumnDefinitions.Clear();
            for (int c = 0; c < columns; c++)
                strip.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0, i = 0; r < rows; r++)
            {
                strip.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                int span = columns / (r < tabs.Count % rows ? wide : narrow);
                for (int c = 0; c < columns; c += span)
                {
                    var button = tabs[i++].Button;
                    Grid.SetRow(button, r);
                    Grid.SetColumn(button, c);
                    Grid.SetColumnSpan(button, span);
                }
            }
        }
        ArrangeTabs(400);
        strip.SizeChanged += (_, args) => ArrangeTabs(args.NewSize.Width);
        LauncherCornerStyle.Sweep(strip);
        return strip;
    }
}

internal static class LaunchProfileLayout
{
    // Grid placement changes in place, so resizing never recreates a NumberBox, reselects
    // a ComboBox item, or commits a partially edited value by taking focus away.
    internal static Grid Field(FrameworkElement heading, FrameworkElement input, double threshold = 440)
    {
        var row = new Grid();
        var fieldColumn = new ColumnDefinition { Width = new GridLength(0), MaxWidth = 310 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(fieldColumn);
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        heading.VerticalAlignment = input.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(heading);
        row.Children.Add(input);
        Grid.SetRow(input, 1);
        row.RowSpacing = 5;
        row.SizeChanged += (_, args) =>
        {
            bool inline = args.NewSize.Width >= threshold;
            if (inline == (Grid.GetColumn(input) == 1)) return;
            fieldColumn.Width = inline ? new GridLength(0.78, GridUnitType.Star) : new GridLength(0);
            Grid.SetRow(input, inline ? 0 : 1);
            Grid.SetColumn(input, inline ? 1 : 0);
            row.ColumnSpacing = inline ? 16 : 0;
            row.RowSpacing = inline ? 0 : 5;
        };
        return row;
    }
}
