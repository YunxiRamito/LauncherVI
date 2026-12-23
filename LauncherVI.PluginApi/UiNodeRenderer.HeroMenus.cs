using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

public sealed partial class UiNodeRenderer
{
    // Only the triggers change on a cover. The flyout shares the host palette, accessibility,
    // argument dispatch, item cap, filtering and keyboard behavior with regular plugin menus.
    private UIElement? RenderHeroControl(UiNode node, string kind) => (kind, node.Variant) switch
    {
        (UiNodeKindName.MenuButton, UiHeroVariants.More) => HeroTrigger(node, HeroGlyph("\uE712", 15), node.Tooltip),
        (UiNodeKindName.MenuButton, UiHeroVariants.Account) => HeroAccount(node),
        (UiNodeKindName.Select, UiHeroVariants.Select) => HeroSelect(node),
        (UiNodeKindName.Badge, UiHeroVariants.Vip) => BuildHeroVip(node.ImageSource, node.Text, node.Tooltip),
        _ => null,
    };

    private FontIcon HeroGlyph(string glyph, double size) => new()
    {
        Glyph = glyph,
        FontFamily = new FontFamily(IconFontStack),
        FontSize = size,
        Foreground = _brush(ThemeBrushKeys.Text),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private TextBlock HeroLabel(string? value, bool strong) => new()
    {
        Text = value ?? string.Empty,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        FontSize = strong ? 14 : 13,
        Foreground = _brush(strong ? ThemeBrushKeys.Text : ThemeBrushKeys.Muted),
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static void HeroColumn(Grid row, FrameworkElement child, bool stretch = false)
    {
        Grid.SetColumn(child, row.ColumnDefinitions.Count);
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
        });
        row.Children.Add(child);
    }

    private UIElement HeroAccount(UiNode node)
    {
        // Only read the supported, shallow avatar/name/badge shape. Never recursively walk
        // plugin-supplied content outside RenderNode's depth and node limits.
        var parts = node.Children is [{ Kind: UiNodeKindName.Row } row] ? row.Children : node.Children;
        var fields = (parts ?? []).Take(5).ToArray();
        var avatar = fields.FirstOrDefault(n => n?.Kind == UiNodeKindName.Avatar);
        var name = fields.FirstOrDefault(n => n?.Kind == UiNodeKindName.Text)?.Text ?? node.Text;
        var badge = fields.FirstOrDefault(n => n?.Kind == UiNodeKindName.Badge);
        var profile = new Grid { ColumnSpacing = 7, VerticalAlignment = VerticalAlignment.Center };
        if (avatar != null && RenderNode(avatar) is FrameworkElement picture)
            HeroColumn(profile, picture);
        HeroColumn(profile, HeroLabel(name, strong: true), stretch: true);
        if (badge != null && !string.IsNullOrWhiteSpace(badge.ImageSource))
            HeroColumn(profile, BuildHeroVip(badge.ImageSource, badge.Text, badge.Tooltip));
        if (node.MenuItems is { Count: > 0 })
            HeroColumn(profile, HeroGlyph("\uE70D", 11));

        if (node.MenuItems is { Count: > 0 } || !string.IsNullOrWhiteSpace(node.Command))
            return HeroTrigger(node, profile, name);

        profile.HorizontalAlignment = HorizontalAlignment.Left;
        ApplyAutomationId(profile, node.AutomationId, "profile", null, null);
        ApplyTooltip(profile, node.Tooltip);
        _options.AttachFade?.Invoke(profile);
        return profile;
    }

    // Never substitute a locally drawn membership badge. An absent, blocked or undecodable
    // image leaves the slot empty, with no text chip while the request is in flight.
    private FrameworkElement BuildHeroVip(string? imageSource, string? name, string? tooltip = null)
    {
        var host = new Grid { VerticalAlignment = VerticalAlignment.Center };
        if (string.IsNullOrWhiteSpace(imageSource))
            return host;
        var image = new Image
        {
            Height = 15,
            MaxWidth = 84,
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Collapsed,
        };
        if (!string.IsNullOrWhiteSpace(name))
            AutomationProperties.SetName(image, name);
        image.ImageFailed += (_, _) => image.Visibility = Visibility.Collapsed;
        ApplyTooltip(image, tooltip);
        _options.AttachFade?.Invoke(image);
        host.Children.Add(image);
        LoadBadgeImageAsync(host, image, null, imageSource.Trim());
        return host;
    }

    private UIElement HeroSelect(UiNode node)
    {
        var row = new Grid { ColumnSpacing = 9, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(node.Glyph))
            HeroColumn(row, HeroGlyph(node.Glyph, 15));
        var title = HeroLabel(node.Text, strong: false);
        title.MaxWidth = 120;
        HeroColumn(row, title);
        var selection = new Grid { ColumnSpacing = 7, HorizontalAlignment = HorizontalAlignment.Right };
        if (!string.IsNullOrWhiteSpace(node.ImageSource) && !string.IsNullOrWhiteSpace(node.Detail))
        {
            var cover = BuildAvatarElement(23, 23, node.ImageSource, node.FallbackText, node.Detail, radius: 4);
            AutomationProperties.SetAutomationId(cover, "PluginUi.Select.Cover");
            HeroColumn(selection, cover);
        }
        HeroColumn(selection, HeroLabel(node.Detail, strong: true), stretch: true);
        HeroColumn(row, selection, stretch: true);
        if (node.MenuItems is { Count: > 0 })
            HeroColumn(row, HeroGlyph("\uE70D", 11));
        return HeroTrigger(node, row, $"{node.Text} {node.Detail}".Trim());
    }

    private static bool IsHeroFlyout(Flyout flyout) =>
        flyout.Content is StackPanel { Tag: "PluginUi.HeroFlyout" };

    private Button HeroTrigger(UiNode node, UIElement content, string? name)
    {
        bool more = node.Variant == UiHeroVariants.More;
        bool profile = node.Variant == UiHeroVariants.Account;
        var items = node.MenuItems ?? [];
        var button = new Button
        {
            Content = content,
            HorizontalAlignment = profile ? HorizontalAlignment.Left :
                more ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
            HorizontalContentAlignment = more ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MinHeight = more ? 28 : profile ? 36 : 42,
            MinWidth = more ? 34 : 0,
            Padding = more ? new Thickness(0) : profile ? new Thickness(5, 3, 7, 3) : new Thickness(13, 6, 13, 6),
            Margin = profile ? new Thickness(-5, -3, 0, -3) : new Thickness(0),
            CornerRadius = Corner(more ? 16 : profile ? 22 : 10),
            BorderThickness = new Thickness(profile || more ? 0 : 1),
            BorderBrush = _brush(ThemeBrushKeys.Line),
            Background = profile || more ? new SolidColorBrush(Colors.Transparent) : _brush(ThemeBrushKeys.Soft),
            Foreground = _brush(ThemeBrushKeys.Text),
            IsEnabled = !node.Disabled && (items.Count > 0 ||
                !string.IsNullOrWhiteSpace(node.Command) && _options.Command != null),
        };
        if (more)
        {
            button.Loaded += (_, _) =>
            {
                for (DependencyObject? parent = button.Parent; parent != null; parent = VisualTreeHelper.GetParent(parent))
                {
                    if (parent is not FrameworkElement element ||
                        !element.Resources.TryGetValue("UnframedButtonTemplate", out object? value) ||
                        value is not ControlTemplate template) continue;
                    button.Template = template;
                    break;
                }
            };
        }
        if (!string.IsNullOrWhiteSpace(name))
            AutomationProperties.SetName(button, name);
        ApplyAutomationId(button, node.AutomationId, node.Variant, node.Command, null);
        ApplyTooltip(button, node.Tooltip);
        if (_options.AttachFade != null)
        {
            _options.AttachFade(button);
            // The host fade owns the composition visual. XAML ScaleTransition on the
            // same element would fail with E_ACCESSDENIED.
            var visual = ElementCompositionPreview.GetElementVisual(button);
            button.SizeChanged += (_, e) => visual.CenterPoint =
                new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
            void ScaleTo(float scale)
            {
                var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertKeyFrame(1, new Vector3(scale, scale, 1),
                    visual.Compositor.CreateCubicBezierEasingFunction(new(0.2f, 0), new(0, 1)));
                animation.Duration = TimeSpan.FromMilliseconds(145);
                visual.StartAnimation("Scale", animation);
            }
            button.PointerEntered += (_, _) => ScaleTo(1.012f);
            button.PointerExited += (_, _) => ScaleTo(1);
            button.PointerCanceled += (_, _) => ScaleTo(1);
        }

        if (items.Count > 0)
        {
            bool searchable = node.Variant == UiHeroVariants.Select && items.Take(MaxMenuItems)
                .Count(item => item is { IsDivider: false, IsGroupHeader: false }) > SelectSearchThreshold;
            var flyout = BuildRichFlyout(items, searchable, account: profile);
            if (flyout.Content is StackPanel panel)
            {
                panel.Tag = "PluginUi.HeroFlyout";
                if (node.Variant == UiHeroVariants.Select && panel.Children.LastOrDefault() is ScrollViewer scroll)
                {
                    flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
                    flyout.Opening += (_, _) =>
                    {
                        if (button.XamlRoot is not { } root) return;
                        var bottom = button.TransformToVisual(null)
                            .TransformPoint(new Windows.Foundation.Point(0, button.ActualHeight));
                        double room = root.Size.Height - bottom.Y - (searchable ? 92 : 50);
                        scroll.MaxHeight = Math.Clamp(room, 54, 260);
                        panel.Width = Math.Clamp(button.ActualWidth - 26, panel.MinWidth, panel.MaxWidth);
                    };
                }
                if (more)
                {
                    panel.MinWidth = 144;
                    panel.MaxWidth = 240;
                    flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
                }
            }
            flyout.AreOpenCloseAnimationsEnabled = _options.AttachFade != null;
            button.Flyout = flyout;
        }
        else if (!string.IsNullOrWhiteSpace(node.Command))
        {
            string command = node.Command.Trim();
            string? argument = node.Argument;
            button.Click += (_, _) => InvokeCommand(command, argument, "selected");
        }
        return button;
    }
}
