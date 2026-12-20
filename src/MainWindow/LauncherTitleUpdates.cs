using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

internal enum TitleUpdateKind { Launcher, Repositories, Mods }

/// <summary>Use the available caption width after branding, tools and system buttons.</summary>
internal sealed class LauncherTitleUpdates
{
    private sealed record Entry(TitleUpdateKind Kind, Button Button, TextBlock Label, MenuFlyoutItem Item);
    private readonly Entry[] _entries;
    private readonly MenuFlyout _menu = new();
    private readonly Button _more;
    private readonly TextBlock _moreLabel;
    private double _width;
    private double _fullWidth;

    internal Button[] Buttons { get; }
    internal event Action<TitleUpdateKind>? Requested;

    internal LauncherTitleUpdates(StackPanel host, Style style, bool reduceMotion)
    {
        if (!reduceMotion)
            host.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition() };
        _menu.AreOpenCloseAnimationsEnabled = !reduceMotion;
        _entries =
        [
            Add(TitleUpdateKind.Launcher, "LauncherUpdateChip", "\uE895"),
            Add(TitleUpdateKind.Repositories, "UpdateChip", "\uE8B7"),
            Add(TitleUpdateKind.Mods, "ModUpdateChip", "\uE7FC"),
        ];
        (_more, _moreLabel) = Create("MoreUpdatesChip", "\uE895");
        _more.Flyout = _menu;
        Buttons = [.. _entries.Select(e => e.Button), _more];

        Entry Add(TitleUpdateKind kind, string id, string glyph)
        {
            var (button, label) = Create(id, glyph);
            var item = new MenuFlyoutItem { Icon = Icon(glyph, 14) };
            AutomationProperties.SetAutomationId(item, id + "MenuItem");
            _menu.Items.Add(item);
            item.Click += (_, _) => Requested?.Invoke(kind);
            button.Click += (_, _) => Requested?.Invoke(kind);
            return new(kind, button, label, item);
        }

        (Button, TextBlock) Create(string id, string glyph)
        {
            var label = new TextBlock { FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center };
            var button = new Button
            {
                Style = style, Visibility = Visibility.Collapsed,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5,
                    Children = { Icon(glyph, 10), label } },
            };
            AutomationProperties.SetAutomationId(button, id);
            host.Children.Add(button);
            if (!reduceMotion) LauncherButtonMotion.AttachFade(button);
            return (button, label);
        }

        static FontIcon Icon(string glyph, double size) => new()
        {
            Glyph = glyph, FontSize = size, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        };
    }

    internal void Refresh(LauncherText text, string? version, int repos, int mods)
    {
        _fullWidth = 0;
        foreach (var entry in _entries)
        {
            string? label = entry.Kind switch
            {
                TitleUpdateKind.Launcher when version != null => text.Get("launcherUpdateChip"),
                TitleUpdateKind.Repositories when repos > 0 => string.Format(text.Get("portUpdateChip"), repos),
                TitleUpdateKind.Mods when mods > 0 => string.Format(text.Get("modUpdateChip"), mods),
                _ => null,
            };
            entry.Item.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
            entry.Label.Text = entry.Item.Text = label ?? string.Empty;
            if (label is null) continue;
            string tip = entry.Kind switch
            {
                TitleUpdateKind.Launcher => $"{label} · {version}",
                TitleUpdateKind.Repositories => text.Get("portUpdateChipTooltip"),
                _ => text.Get("workshopModUpdateTitle"),
            };
            AutomationProperties.SetName(entry.Button, label);
            ToolTipService.SetToolTip(entry.Button, tip);
            // Focus frost wraps the label panel in a Grid. Measure the current visual, including its wrapper.
            var content = (UIElement)entry.Button.Content;
            content.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            _fullWidth += Math.Ceiling(content.DesiredSize.Width) + entry.Button.Padding.Left + entry.Button.Padding.Right + 6;
        }
        _moreLabel.Text = text.Get("titleUpdatesAvailable");
        AutomationProperties.SetName(_more, _moreLabel.Text);
        ToolTipService.SetToolTip(_more, _moreLabel.Text);
        Layout(_width);
    }

    internal void Layout(double width)
    {
        _width = width;
        bool overflow = _fullWidth > 0 && _fullWidth > width;
        if (!overflow && _menu.IsOpen) _menu.Hide();
        _moreLabel.Visibility = width < 115 ? Visibility.Collapsed : Visibility.Visible;
        _more.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        foreach (var entry in _entries)
            entry.Button.Visibility = overflow ? Visibility.Collapsed : entry.Item.Visibility;
    }
}
