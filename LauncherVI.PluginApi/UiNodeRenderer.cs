using System.Net.Http;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using XamlEllipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace LauncherVI.Plugins;

/// <summary>
/// Optional rendering options for <see cref="UiNodeRenderer"/> (contract v10):
/// parameterized command dispatch, Win10/Win11 corner style, high-contrast fallback,
/// theme sound playback, flyout palette/corner hooks, proxy-aware HTTP client factory,
/// and UI language.
/// </summary>
public sealed class UiNodeRenderOptions
{
    /// <summary>Parameterized command handler (<c>(commandId, argument)</c>).</summary>
    public Action<string, string?>? Command { get; init; }

    /// <summary>True for Windows 11 rounded corners; false for Windows 10 square corners.</summary>
    public bool Rounded { get; init; } = true;

    /// <summary>True when Windows High Contrast is active; custom gradients/colors fall back to palette brushes.</summary>
    public bool HighContrast { get; init; }

    /// <summary>True when the active launcher palette is dark.</summary>
    public bool IsDark { get; init; } = true;

    /// <summary>Optional callback to play launcher theme sounds (<c>"selected"</c>, <c>"toggle"</c>, <c>"select"</c>, <c>"back"</c>).</summary>
    public Action<string>? PlaySound { get; init; }

    /// <summary>Optional callback invoked when a Flyout opens so the host can apply flyout palette and corner style.</summary>
    public Action<FlyoutBase>? PrepareFlyout { get; init; }

    /// <summary>Optional callback invoked to sweep Win10/Win11 corners (e.g. <c>LauncherCornerStyle.Sweep</c>).</summary>
    public Action<DependencyObject>? SweepCorners { get; init; }

    /// <summary>Applies the host's implicit show and hide animations to a newly created element.</summary>
    public Action<UIElement>? AttachFade { get; init; }

    /// <summary>Host-provided client for avatars. The underlying handler must set AllowAutoRedirect=false.</summary>
    public Func<HttpClient>? CreateHttpClient { get; init; }

    /// <summary>Installation directory of the contributing plugin, supplied by the host, never by a UI node.</summary>
    public string PluginDirectory { get; init; } = string.Empty;

    /// <summary>Active UI language code (<c>zh-CN</c>, <c>zh-Hant</c>, <c>en</c>, <c>ja</c>).</summary>
    public string Language { get; init; } = "zh-CN";
}

/// <summary>
/// Renders a declarative <see cref="UiNode"/> tree into WinUI elements.
///
/// This lives in the contract (not in the launcher) so that a surface plugin — which is
/// the thing actually drawing widgets — can render the contributions other plugins make
/// without duplicating the node semantics.
///
/// The tree comes from a manifest, so it is untrusted input: a self-referencing or absurdly deep
/// tree must degrade into a placeholder instead of overflowing the stack.
/// </summary>
public sealed partial class UiNodeRenderer
{
    /// <summary>Depth a declarative tree may reach before it is replaced by a placeholder.</summary>
    private const int MaxDepth = 32;

    /// <summary>Total elements one render may create; guards against "many siblings" blow-ups.</summary>
    private const int MaxNodes = 512;

    /// <summary>Maximum menu/select items rendered in a single flyout.</summary>
    private const int MaxMenuItems = 256;

    /// <summary>Search box threshold for <see cref="UiNodeKindName.Select"/> flyouts.</summary>
    private const int SelectSearchThreshold = 8;

    private const string IconFontStack = "Segoe Fluent Icons, Segoe MDL2 Assets";

    private readonly Func<string, Brush> _brush;
    private readonly UiNodeRenderOptions _options;

    private int _depth;
    private int _nodes;

    /// <param name="brush">Maps a tone name (<c>text</c>, <c>muted</c>, <c>accent</c>, <c>danger</c>, <c>line</c>, <c>soft</c>) to a brush.</param>
    /// <param name="command">Invoked for button nodes carrying a command id.</param>
    public UiNodeRenderer(Func<string, Brush> brush, Action<string>? command = null)
        : this(brush, new UiNodeRenderOptions
        {
            Command = command is null ? null : (cmd, _) => command(cmd),
        })
    {
    }

    /// <summary>Creates a renderer with v10 options (parameterized commands, Win10/Win11 corners, high contrast, sounds, flyout styling).</summary>
    public UiNodeRenderer(Func<string, Brush> brush, UiNodeRenderOptions? options)
    {
        _brush = brush;
        _options = options ?? new UiNodeRenderOptions();
    }

    public UIElement? Render(UiNode? node)
    {
        // Limits are per render, not per renderer: a renderer instance is reused across frames.
        _depth = 0;
        _nodes = 0;
        var root = RenderNode(node);
        if (root is not null)
        {
            _options.SweepCorners?.Invoke(root);
            _options.AttachFade?.Invoke(root);
        }
        return root;
    }

    private UIElement? RenderNode(UiNode? node)
    {
        if (node is null)
            return null;
        if (++_nodes > MaxNodes || _depth >= MaxDepth)
            return Placeholder("…");

        _depth++;
        try
        {
            string kind = (node.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (_depth == 1 && kind == UiNodeKindName.Stack && node.Variant == UiHeroVariants.Cover)
                return RenderCover(node);
            if (RenderHeroControl(node, kind) is { } hero)
                return hero;
            return kind switch
            {
                UiNodeKindName.Stack => RenderStack(node),
                UiNodeKindName.Row => RenderRow(node),
                UiNodeKindName.Text => RenderText(node),
                UiNodeKindName.Icon => RenderIcon(node),
                UiNodeKindName.Avatar => RenderAvatar(node),
                UiNodeKindName.Badge => RenderBadge(node),
                UiNodeKindName.Progress => RenderProgress(node),
                UiNodeKindName.Button => RenderButton(node),
                UiNodeKindName.MenuButton => RenderMenuButton(node),
                UiNodeKindName.Select => RenderSelect(node),
                UiNodeKindName.Divider => new Border
                {
                    Height = 1,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Background = _brush(ThemeBrushKeys.Line),
                    VerticalAlignment = VerticalAlignment.Center,
                },
                UiNodeKindName.Spacer => new Border { Height = node.Value > 0 ? node.Value : 8 },
                _ => Placeholder($"[{kind}]"),
            };
        }
        finally
        {
            _depth--;
        }
    }

    private UIElement Placeholder(string text) => new TextBlock
    {
        Text = text,
        FontSize = 10,
        Foreground = _brush(ThemeBrushKeys.Muted),
        TextWrapping = TextWrapping.NoWrap,
    };

    private UIElement RenderStack(UiNode node)
    {
        bool horizontal = string.Equals(node.Orientation, "horizontal", StringComparison.OrdinalIgnoreCase);
        var panel = new StackPanel
        {
            Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = node.Spacing,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = horizontal ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
        };

        foreach (var child in node.Children ?? [])
        {
            if (_nodes >= MaxNodes) break;
            if (RenderNode(child) is { } element)
                panel.Children.Add(element);
        }
        return panel;
    }

    private UIElement RenderRow(UiNode node)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnSpacing = node.Spacing > 0 ? node.Spacing : 8,
        };

        var rendered = new List<(UiNode Node, FrameworkElement Element)>();
        foreach (var child in node.Children ?? [])
        {
            if (_nodes >= MaxNodes) break;
            if (RenderNode(child) is FrameworkElement element)
                rendered.Add((child, element));
        }

        if (rendered.Count == 0)
            return grid;

        int starIndex = 0;
        if (rendered.Count >= 2)
        {
            string firstKind = (rendered[0].Node.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (firstKind is UiNodeKindName.Avatar or UiNodeKindName.Icon)
                starIndex = 1;
        }

        for (int i = 0; i < rendered.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = i == starIndex
                    ? new GridLength(1, GridUnitType.Star)
                    : GridLength.Auto,
            });
            Grid.SetColumn(rendered[i].Element, i);
            grid.Children.Add(rendered[i].Element);
        }

        return grid;
    }

    private UIElement RenderText(UiNode node)
    {
        bool headline = _onCover && node.Variant == UiHeroVariants.Headline;
        var block = new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = node.FontSize > 0 ? node.FontSize : headline ? 20 : 12,
            Foreground = _brush(UiNodeTones.PaletteKey(node.Tone)),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = headline ? 2 : 3,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (headline)
            block.FontFamily = new FontFamily("Georgia, Yu Mincho, Songti SC, SimSun, PMingLiU");
        if (!string.IsNullOrEmpty(node.AutomationId))
            AutomationProperties.SetAutomationId(block, node.AutomationId);
        block.FontWeight = (node.Weight ?? string.Empty).ToLowerInvariant() switch
        {
            "bold" => FontWeights.Bold,
            "semibold" => FontWeights.SemiBold,
            _ => FontWeights.Normal,
        };
        ApplyTooltip(block, node.Tooltip);
        return block;
    }

    private UIElement RenderIcon(UiNode node)
    {
        var icon = new FontIcon
        {
            Glyph = node.Glyph is { Length: > 0 } glyph ? glyph : "\uE8A5",
            FontFamily = new FontFamily(IconFontStack),
            FontSize = node.FontSize > 0 ? node.FontSize : 14,
            Foreground = _brush(UiNodeTones.PaletteKey(node.Tone)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyTooltip(icon, node.Tooltip);
        return icon;
    }

    private UIElement RenderProgress(UiNode node) => new ProgressBar
    {
        Minimum = 0,
        Maximum = 100,
        Value = Math.Clamp(node.Value, 0, 100),
        Height = 3,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Foreground = _brush(ThemeBrushKeys.Accent),
    };

    private UIElement RenderAvatar(UiNode node)
    {
        double width = node.Width > 0 ? Math.Clamp(node.Width, 16, 96) : 36;
        double height = node.Height > 0 ? Math.Clamp(node.Height, 16, 96) : width;
        var avatar = BuildAvatarElement(width, height, node.ImageSource, node.FallbackText, node.Text);
        ApplyTooltip(avatar, node.Tooltip);
        if (!string.IsNullOrWhiteSpace(node.AutomationId))
            AutomationProperties.SetAutomationId(avatar, node.AutomationId.Trim());
        return avatar;
    }

    private Border BuildAvatarElement(double width, double height, string? imageSource, string? fallbackText, string? secondaryFallback = null, double? radius = null)
    {
        var corner = Corner(radius ?? Math.Min(width, height) / 2.0);

        string initials = ExtractInitials(fallbackText, secondaryFallback);
        var initialsBlock = new TextBlock
        {
            Text = initials,
            FontSize = Math.Max(10, Math.Round(Math.Min(width, height) * 0.40)),
            FontWeight = FontWeights.SemiBold,
            Foreground = _brush(ThemeBrushKeys.Accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.Clip,
            MaxLines = 1,
        };

        var imageLayer = new Border
        {
            CornerRadius = corner,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        var hostGrid = new Grid();
        _options.AttachFade?.Invoke(initialsBlock);
        _options.AttachFade?.Invoke(imageLayer);
        hostGrid.Children.Add(initialsBlock);
        hostGrid.Children.Add(imageLayer);

        var outer = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = corner,
            Background = _brush(ThemeBrushKeys.Soft),
            BorderBrush = _brush(ThemeBrushKeys.Line),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = hostGrid,
        };

        if (!string.IsNullOrWhiteSpace(imageSource))
            LoadAvatarAsync(outer, imageLayer, initialsBlock, imageSource.Trim());

        return outer;
    }

    private void LoadAvatarAsync(Border outer, Border imageLayer, TextBlock initialsBlock, string source)
    {
        _ = LoadAvatarCoreAsync(outer, imageLayer, initialsBlock, source);
    }

    private async Task LoadAvatarCoreAsync(Border outer, Border imageLayer, TextBlock initialsBlock, string source)
    {
        try
        {
            var dq = outer.DispatcherQueue;
            byte[]? bytes = await UiAvatarSource.FetchAsync(source, _options.PluginDirectory, _options.CreateHttpClient).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
                return;

            if (dq is null)
                return;

            dq.TryEnqueue(async () =>
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(bytes);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    imageLayer.Background = new ImageBrush
                    {
                        ImageSource = bitmap,
                        Stretch = Stretch.UniformToFill,
                    };
                    imageLayer.Visibility = Visibility.Visible;
                    initialsBlock.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    // Corrupted or unsupported image data — stay cleanly on the circular initials badge.
                }
            });
        }
        catch
        {
            // Network/IO failure — stay cleanly on the initials fallback.
        }
    }

    /// <summary>Validates the HTTPS URL against the host's avatar allowlist.</summary>
    public static bool IsAllowedAvatarUrl(string? source, out Uri? uri) =>
        UiAvatarSource.IsAllowedAvatarUrl(source, out uri);

    private static string ExtractInitials(string? primary, string? secondary)
    {
        string raw = !string.IsNullOrWhiteSpace(primary) ? primary.Trim() : (secondary ?? string.Empty).Trim();
        if (raw.Length == 0)
            return "?";
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(raw);
        if (!enumerator.MoveNext())
            return "?";
        string first = enumerator.GetTextElement();
        // For ASCII words, up to 2 uppercase characters look balanced; for CJK, 1 character is ideal.
        if (first.Length == 1 && first[0] <= 0x7F && enumerator.MoveNext())
        {
            string second = enumerator.GetTextElement();
            if (second.Length == 1 && char.IsAsciiLetterOrDigit(second[0]))
                return (first + second).ToUpperInvariant();
        }
        return first.ToUpperInvariant();
    }

    private UIElement RenderBadge(UiNode node)
    {
        var pill = BuildBadgeElement(
            text: node.Text,
            variant: node.Variant,
            glyph: node.Glyph,
            imageSource: node.ImageSource,
            imageHeight: node.Height > 0 ? Math.Clamp(node.Height, 12, 32) : 18,
            fontSize: node.FontSize > 0 ? node.FontSize : 10.5,
            compact: false);

        string command = (node.Command ?? string.Empty).Trim();
        if (command.Length == 0)
        {
            ApplyTooltip(pill, node.Tooltip);
            if (!string.IsNullOrWhiteSpace(node.AutomationId))
                AutomationProperties.SetAutomationId(pill, node.AutomationId.Trim());
            return pill;
        }

        bool enabled = !node.Disabled && _options.Command is not null;
        var button = new Button
        {
            Content = pill,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = Corner(string.Equals(node.Variant, UiBadgeVariants.Hotkey, StringComparison.OrdinalIgnoreCase) ? 6 : 10),
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (enabled)
        {
            string? argument = node.Argument;
            button.Click += (_, _) => InvokeCommand(command, argument, "selected");
        }
        ApplyTooltip(button, node.Tooltip);
        ApplyAutomationId(button, node.AutomationId, "badge", command, node.Argument);
        return button;
    }

    private FrameworkElement BuildBadgeElement(string? text, string? variant, string? glyph,
        string? imageSource, double imageHeight, double fontSize, bool compact)
    {
        string key = (variant ?? string.Empty).Trim().ToLowerInvariant();
        bool hc = _options.HighContrast;
        bool isHotkey = key == UiBadgeVariants.Hotkey;
        double cornerDesign = isHotkey ? 6 : 10;

        Brush background;
        Brush borderBrush;
        Brush foreground;
        bool showVinylMark = false;
        Color vinylRingColor = Colors.Gold;
        Color vinylGrooveColor = Colors.Gold;
        Color vinylDiscColor = Color.FromArgb(255, 0x16, 0x14, 0x15);

        if (hc)
        {
            background = key == UiBadgeVariants.Muted
                ? new SolidColorBrush(Colors.Transparent)
                : _brush(ThemeBrushKeys.Soft);
            borderBrush = key is UiBadgeVariants.Accent or UiBadgeVariants.VipCvip or UiBadgeVariants.VipSvip or UiBadgeVariants.VipPackage
                ? _brush(ThemeBrushKeys.Accent)
                : _brush(ThemeBrushKeys.Line);
            foreground = key is UiBadgeVariants.Muted or UiBadgeVariants.VipExpired
                ? _brush(ThemeBrushKeys.Muted)
                : key is UiBadgeVariants.Accent or UiBadgeVariants.Hotkey
                    ? _brush(ThemeBrushKeys.Accent)
                    : _brush(ThemeBrushKeys.Text);
            showVinylMark = string.IsNullOrEmpty(glyph) &&
                key is UiBadgeVariants.VipCvip or UiBadgeVariants.VipSvip or UiBadgeVariants.VipPackage or UiBadgeVariants.VipExpired;
        }
        else
        {
            switch (key)
            {
                case UiBadgeVariants.VipCvip:
                    // Official NetEase Black Vinyl VIP sampled tones (#463C3C -> #2D2727 -> #292626)
                    background = MakeThreeStopGradient(
                        Color.FromArgb(255, 0x46, 0x3C, 0x3C),
                        Color.FromArgb(255, 0x2D, 0x27, 0x27),
                        Color.FromArgb(255, 0x29, 0x26, 0x26));
                    borderBrush = new SolidColorBrush(Color.FromArgb(220, 0x5C, 0x4E, 0x4E));
                    foreground = new SolidColorBrush(Color.FromArgb(255, 0xF4, 0xE2, 0xE0));
                    vinylRingColor = Color.FromArgb(255, 0xE4, 0xC6, 0xBF);
                    vinylGrooveColor = Color.FromArgb(140, 0xE4, 0xC6, 0xBF);
                    vinylDiscColor = Color.FromArgb(255, 0x22, 0x1E, 0x1E);
                    showVinylMark = string.IsNullOrEmpty(glyph);
                    break;

                case UiBadgeVariants.VipSvip:
                    // Official NetEase Black-Gold SVIP sampled tones (#2D2727 -> #3B3330 + #EAB564 gold)
                    background = MakeDiagonalGradient(
                        Color.FromArgb(255, 0x3B, 0x33, 0x30),
                        Color.FromArgb(255, 0x24, 0x1F, 0x1D));
                    borderBrush = new SolidColorBrush(Color.FromArgb(216, 0xEA, 0xB5, 0x64));
                    foreground = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xEE, 0xD1));
                    vinylRingColor = Color.FromArgb(255, 0xE7, 0xB5, 0x6B);
                    vinylGrooveColor = Color.FromArgb(156, 0xEA, 0xB5, 0x64);
                    vinylDiscColor = Color.FromArgb(255, 0x24, 0x1F, 0x1D);
                    showVinylMark = string.IsNullOrEmpty(glyph);
                    break;

                case UiBadgeVariants.VipPackage:
                    // Official NetEase MusicPackage coral sampled tones (#FE7E6E -> #FC605D)
                    background = MakeDiagonalGradient(
                        Color.FromArgb(255, 0xFE, 0x7E, 0x6E),
                        Color.FromArgb(255, 0xFC, 0x60, 0x5D));
                    borderBrush = new SolidColorBrush(Color.FromArgb(200, 0xFF, 0xA8, 0x9C));
                    foreground = new SolidColorBrush(Colors.White);
                    vinylRingColor = Colors.White;
                    vinylGrooveColor = Color.FromArgb(160, 0xFF, 0xFF, 0xFF);
                    vinylDiscColor = Color.FromArgb(255, 0xE2, 0x4E, 0x4B);
                    showVinylMark = string.IsNullOrEmpty(glyph);
                    break;

                case UiBadgeVariants.VipExpired:
                    background = MakeDiagonalGradient(
                        _options.IsDark ? Color.FromArgb(255, 0x4A, 0x4A, 0x4A) : Color.FromArgb(255, 0xE2, 0xE2, 0xE5),
                        _options.IsDark ? Color.FromArgb(255, 0x3A, 0x3A, 0x3A) : Color.FromArgb(255, 0xD4, 0xD4, 0xD8));
                    borderBrush = new SolidColorBrush(_options.IsDark
                        ? Color.FromArgb(140, 0x76, 0x76, 0x7E)
                        : Color.FromArgb(148, 0x98, 0x98, 0xA0));
                    foreground = new SolidColorBrush(_options.IsDark
                        ? Color.FromArgb(255, 0xB8, 0xB8, 0xB8)
                        : Color.FromArgb(255, 0x5E, 0x5E, 0x66));
                    vinylRingColor = _options.IsDark
                        ? Color.FromArgb(255, 0x9C, 0x9C, 0xA2)
                        : Color.FromArgb(255, 0x72, 0x72, 0x7A);
                    vinylGrooveColor = Color.FromArgb(96, vinylRingColor.R, vinylRingColor.G, vinylRingColor.B);
                    vinylDiscColor = _options.IsDark
                        ? Color.FromArgb(255, 0x32, 0x32, 0x34)
                        : Color.FromArgb(255, 0xCC, 0xCC, 0xD0);
                    showVinylMark = string.IsNullOrEmpty(glyph);
                    break;

                case UiBadgeVariants.Accent:
                    background = _brush(ThemeBrushKeys.Soft);
                    borderBrush = _brush(ThemeBrushKeys.Accent);
                    foreground = _brush(ThemeBrushKeys.Accent);
                    break;

                case UiBadgeVariants.Muted:
                    background = new SolidColorBrush(Colors.Transparent);
                    borderBrush = _brush(ThemeBrushKeys.Line);
                    foreground = _brush(ThemeBrushKeys.Muted);
                    break;

                case UiBadgeVariants.Hotkey:
                    background = _brush(ThemeBrushKeys.Soft);
                    borderBrush = _brush(ThemeBrushKeys.Line);
                    foreground = _brush(ThemeBrushKeys.Accent);
                    break;

                default: // subtle or unknown
                    background = _brush(ThemeBrushKeys.Soft);
                    borderBrush = _brush(ThemeBrushKeys.Line);
                    foreground = _brush(ThemeBrushKeys.Text);
                    break;
            }
        }

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = compact ? 3 : 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (!string.IsNullOrEmpty(glyph))
        {
            content.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontFamily = new FontFamily(IconFontStack),
                FontSize = Math.Max(9.5, fontSize - 0.5),
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else if (showVinylMark)
        {
            double discSize = compact ? 10 : 12;
            Brush ringBrush = hc ? foreground : new SolidColorBrush(vinylRingColor);
            Brush grooveBrush = hc ? foreground : new SolidColorBrush(vinylGrooveColor);
            Brush discBrush = hc ? background : new SolidColorBrush(vinylDiscColor);
            content.Children.Add(CreateVinylDiscMark(discSize, discBrush, ringBrush, grooveBrush));
        }

        if (!string.IsNullOrEmpty(text))
        {
            var label = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                MaxLines = 1,
            };
            if (isHotkey)
                label.FontFamily = new FontFamily("Consolas, Segoe UI Variable Text, Segoe UI");
            content.Children.Add(label);
        }

        var fallbackPill = new Border
        {
            CornerRadius = Corner(cornerDesign),
            Background = background,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Padding = compact
                ? new Thickness(5, 1, 5, 1)
                : isHotkey
                    ? new Thickness(7, 2, 7, 2)
                    : new Thickness(6.5, 1.5, 6.5, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };

        if (!string.IsNullOrWhiteSpace(text))
            AutomationProperties.SetName(fallbackPill, text.Trim());

        // Primary official VIP badge image rendering (local cached PNG or allowlisted HTTPS URL).
        // HighContrast always renders the accessible theme-brush fallback pill.
        if (hc || string.IsNullOrWhiteSpace(imageSource))
            return fallbackPill;

        var host = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        if (!string.IsNullOrWhiteSpace(text))
            AutomationProperties.SetName(host, text.Trim());

        var officialImage = new Image
        {
            Height = imageHeight,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        if (!string.IsNullOrWhiteSpace(text))
            AutomationProperties.SetName(officialImage, text.Trim());

        _options.AttachFade?.Invoke(fallbackPill);
        _options.AttachFade?.Invoke(officialImage);
        host.Children.Add(fallbackPill);
        host.Children.Add(officialImage);
        LoadBadgeImageAsync(host, officialImage, fallbackPill, imageSource.Trim());
        return host;
    }

    private void LoadBadgeImageAsync(Grid host, Image officialImage, Border? fallbackPill, string source)
    {
        _ = LoadBadgeImageCoreAsync(host, officialImage, fallbackPill, source);
    }

    private async Task LoadBadgeImageCoreAsync(Grid host, Image officialImage, Border? fallbackPill, string source)
    {
        try
        {
            var dq = host.DispatcherQueue;
            byte[]? bytes = await UiAvatarSource.FetchAsync(source, _options.PluginDirectory, _options.CreateHttpClient).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
                return;

            if (dq is null)
                return;

            dq.TryEnqueue(async () =>
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(bytes);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    officialImage.Source = bitmap;
                    officialImage.Visibility = Visibility.Visible;
                    if (fallbackPill != null) fallbackPill.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    // Stay cleanly on the sampled vector fallback pill.
                }
            });
        }
        catch
        {
            // Offline or blocked — stay cleanly on fallback pill.
        }
    }

    private static LinearGradientBrush MakeThreeStopGradient(Color start, Color mid, Color end)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop { Color = start, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = mid, Offset = 0.55 });
        brush.GradientStops.Add(new GradientStop { Color = end, Offset = 1 });
        return brush;
    }

    private static Grid CreateVinylDiscMark(double size, Brush discFill, Brush ringStroke, Brush grooveStroke)
    {
        var grid = new Grid
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        grid.Children.Add(new XamlEllipse
        {
            Width = size,
            Height = size,
            Fill = discFill,
            Stroke = ringStroke,
            StrokeThickness = 1.1,
        });

        double inner = Math.Round(size * 0.62, 1);
        grid.Children.Add(new XamlEllipse
        {
            Width = inner,
            Height = inner,
            Stroke = grooveStroke,
            StrokeThickness = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });

        double spindle = Math.Max(2.4, Math.Round(size * 0.27, 1));
        grid.Children.Add(new XamlEllipse
        {
            Width = spindle,
            Height = spindle,
            Fill = ringStroke,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });

        return grid;
    }

    private static LinearGradientBrush MakeDiagonalGradient(Color start, Color end)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop { Color = start, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = end, Offset = 1 });
        return brush;
    }

    private UIElement RenderButton(UiNode node)
    {
        if (_onCover && node.Variant is UiHeroVariants.Glass or UiHeroVariants.Accent)
            return RenderCoverButton(node);
        bool isAccent = string.Equals(node.Variant, UiButtonVariants.Accent, StringComparison.OrdinalIgnoreCase);
        Brush background;
        Brush foreground;
        Brush borderBrush;
        Thickness borderThickness;

        if (isAccent && !_options.HighContrast)
        {
            background = _brush(ThemeBrushKeys.Accent);
            foreground = ContrastBrushFor(background, _brush(ThemeBrushKeys.Text));
            borderBrush = background;
            borderThickness = new Thickness(0);
        }
        else if (isAccent && _options.HighContrast)
        {
            background = _brush(ThemeBrushKeys.Soft);
            foreground = _brush(ThemeBrushKeys.Text);
            borderBrush = _brush(ThemeBrushKeys.Accent);
            borderThickness = new Thickness(1);
        }
        else
        {
            background = _brush(ThemeBrushKeys.Soft);
            foreground = _brush(ThemeBrushKeys.Accent);
            borderBrush = _brush(ThemeBrushKeys.Line);
            borderThickness = new Thickness(1);
        }

        double fontSize = node.FontSize > 0 ? node.FontSize : 11.5;
        object buttonContent;
        if (!string.IsNullOrEmpty(node.Glyph))
        {
            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            stack.Children.Add(new FontIcon
            {
                Glyph = node.Glyph,
                FontFamily = new FontFamily(IconFontStack),
                FontSize = Math.Max(11, fontSize),
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (!string.IsNullOrEmpty(node.Text))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = node.Text,
                    FontSize = fontSize,
                    FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = foreground,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                });
            }
            buttonContent = stack;
        }
        else
        {
            buttonContent = node.Text ?? string.Empty;
        }

        var button = new Button
        {
            Content = buttonContent,
            FontSize = fontSize,
            FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal,
            MinHeight = 0,
            Padding = new Thickness(10, 4.5, 10, 4.5),
            CornerRadius = Corner(6),
            BorderThickness = borderThickness,
            BorderBrush = borderBrush,
            Background = background,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
        };

        string command = (node.Command ?? string.Empty).Trim();
        if (!node.Disabled && command.Length > 0 && _options.Command is not null)
        {
            string? argument = node.Argument;
            button.Click += (_, _) => InvokeCommand(command, argument, "selected");
        }
        else
        {
            button.IsEnabled = false;
        }

        ApplyTooltip(button, node.Tooltip);
        ApplyAutomationId(button, node.AutomationId, "button", command, node.Argument);
        return button;
    }

    private UIElement RenderMenuButton(UiNode node)
    {
        UIElement content;
        var children = node.Children ?? [];
        if (children.Count == 1 && RenderNode(children[0]) is { } single)
        {
            content = single;
        }
        else if (children.Count > 1)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = node.Spacing,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            foreach (var child in children)
            {
                if (_nodes >= MaxNodes) break;
                if (RenderNode(child) is { } el)
                    panel.Children.Add(el);
            }
            content = panel;
        }
        else
        {
            content = BuildDefaultMenuTriggerContent(node);
        }

        var button = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 0,
            Padding = new Thickness(9, 7, 9, 7),
            CornerRadius = Corner(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _brush(ThemeBrushKeys.Line),
            Background = _brush(ThemeBrushKeys.Soft),
            Foreground = _brush(ThemeBrushKeys.Text),
            IsEnabled = !node.Disabled,
        };

        var items = node.MenuItems ?? [];
        if (items.Count > 0)
        {
            var flyout = BuildRichFlyout(items, searchable: false);
            button.Flyout = flyout;
        }
        else if (!string.IsNullOrWhiteSpace(node.Command) && _options.Command is not null)
        {
            string cmd = node.Command.Trim();
            string? arg = node.Argument;
            button.Click += (_, _) => InvokeCommand(cmd, arg, "selected");
        }

        ApplyTooltip(button, node.Tooltip);
        ApplyAutomationId(button, node.AutomationId, "menu-button", node.Command, node.Text);
        return button;
    }

    private UIElement BuildDefaultMenuTriggerContent(UiNode node)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnSpacing = 8,
        };
        int col = 0;

        if (!string.IsNullOrEmpty(node.Glyph))
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon
            {
                Glyph = node.Glyph,
                FontFamily = new FontFamily(IconFontStack),
                FontSize = 14,
                Foreground = _brush(ThemeBrushKeys.Accent),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, col++);
            grid.Children.Add(icon);
        }

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(node.Text))
        {
            labels.Children.Add(new TextBlock
            {
                Text = node.Text,
                FontSize = node.FontSize > 0 ? node.FontSize : 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = _brush(ThemeBrushKeys.Text),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
        }
        if (!string.IsNullOrEmpty(node.Detail))
        {
            labels.Children.Add(new TextBlock
            {
                Text = node.Detail,
                FontSize = 11,
                Foreground = _brush(ThemeBrushKeys.Muted),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
        }
        Grid.SetColumn(labels, col++);
        grid.Children.Add(labels);

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontFamily = new FontFamily(IconFontStack),
            FontSize = 10,
            Foreground = _brush(ThemeBrushKeys.Muted),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, col);
        grid.Children.Add(chevron);
        return grid;
    }

    private UIElement RenderSelect(UiNode node)
    {
        var triggerGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnSpacing = 7,
        };
        int col = 0;

        if (!string.IsNullOrEmpty(node.Glyph))
        {
            triggerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon
            {
                Glyph = node.Glyph,
                FontFamily = new FontFamily(IconFontStack),
                FontSize = 13,
                Foreground = _brush(ThemeBrushKeys.Accent),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, col++);
            triggerGrid.Children.Add(icon);
        }

        triggerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var titleBlock = new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = node.FontSize > 0 ? node.FontSize : 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _brush(ThemeBrushKeys.Text),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleBlock, col++);
        triggerGrid.Children.Add(titleBlock);

        if (!string.IsNullOrEmpty(node.Detail))
        {
            triggerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var detailBlock = new TextBlock
            {
                Text = node.Detail,
                FontSize = 11,
                Foreground = _brush(ThemeBrushKeys.Muted),
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(detailBlock, col++);
            triggerGrid.Children.Add(detailBlock);
        }

        triggerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontFamily = new FontFamily(IconFontStack),
            FontSize = 10,
            Foreground = _brush(ThemeBrushKeys.Muted),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, col);
        triggerGrid.Children.Add(chevron);

        var items = node.MenuItems ?? [];
        var button = new Button
        {
            Content = triggerGrid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 0,
            Padding = new Thickness(9, 6, 9, 6),
            CornerRadius = Corner(7),
            BorderThickness = new Thickness(1),
            BorderBrush = _brush(ThemeBrushKeys.Line),
            Background = _brush(ThemeBrushKeys.Soft),
            Foreground = _brush(ThemeBrushKeys.Text),
            IsEnabled = !node.Disabled && items.Count > 0,
        };

        if (items.Count > 0)
        {
            int selectableCount = items.Take(MaxMenuItems).Count(item => item is not null && !item.IsDivider && !item.IsGroupHeader);
            button.Flyout = BuildRichFlyout(items, searchable: selectableCount > SelectSearchThreshold);
        }

        ApplyTooltip(button, node.Tooltip);
        ApplyAutomationId(button, node.AutomationId, "select", node.Command, node.Text);
        return button;
    }

    private Flyout BuildRichFlyout(List<UiMenuItem> rawItems, bool searchable, bool account = false)
    {
        var boundedItems = rawItems.Where(i => i is not null).Take(MaxMenuItems).ToList();
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShouldConstrainToRootBounds = true,
        };

        var rootPanel = new StackPanel
        {
            Spacing = 6,
            MinWidth = 248,
            MaxWidth = 344,
        };

        var listPanel = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer
        {
            Content = listPanel,
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        void Populate(string query)
        {
            listPanel.Children.Clear();
            string trimmed = (query ?? string.Empty).Trim();
            bool filtering = trimmed.Length > 0;

            var visible = FilterMenuItems(boundedItems, trimmed);
            if (visible.Count == 0 && filtering)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = EmptySearchText(_options.Language),
                    FontSize = 11.5,
                    Foreground = _brush(ThemeBrushKeys.Muted),
                    Margin = new Thickness(8, 8, 8, 8),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
                return;
            }

            for (int index = 0; index < visible.Count; index++)
            {
                var element = BuildFlyoutItem(visible[index], flyout, index, account);
                _options.AttachFade?.Invoke(element);
                listPanel.Children.Add(element);
            }
            _options.SweepCorners?.Invoke(listPanel);
        }

        TextBox? searchBox = null;
        if (searchable)
        {
            searchBox = new TextBox
            {
                PlaceholderText = SearchPlaceholderText(_options.Language),
                FontSize = 12,
                MinHeight = 30,
                CornerRadius = Corner(6),
            };
            AutomationProperties.SetAutomationId(searchBox, "PluginUi.Select.SearchBox");
            searchBox.TextChanged += (_, _) => Populate(searchBox.Text);
            rootPanel.Children.Add(searchBox);
        }

        rootPanel.Children.Add(scroll);
        flyout.Content = rootPanel;

        flyout.Opening += (_, _) =>
        {
            if (searchBox is not null)
                searchBox.Text = string.Empty;
            Populate(string.Empty);
            _options.PlaySound?.Invoke("selected");
            _options.PrepareFlyout?.Invoke(flyout);
            _options.SweepCorners?.Invoke(rootPanel);
        };

        flyout.Opened += (_, _) =>
        {
            _options.SweepCorners?.Invoke(rootPanel);
        };

        return flyout;
    }

    private UIElement BuildFlyoutItem(UiMenuItem item, Flyout flyout, int index, bool account)
    {
        if (item.IsDivider)
        {
            return new Border
            {
                Height = 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = _brush(ThemeBrushKeys.Line),
                Margin = new Thickness(4, 4, 4, 4),
            };
        }

        if (item.IsGroupHeader)
        {
            return new TextBlock
            {
                Text = item.Text ?? string.Empty,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = _brush(ThemeBrushKeys.Muted),
                Margin = new Thickness(8, 6, 8, 2),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
        }

        bool hasSecondary = !string.IsNullOrWhiteSpace(item.SecondaryCommand) ||
            (account && !string.IsNullOrWhiteSpace(item.SecondaryGlyph));
        var rowGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnSpacing = 4,
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (hasSecondary)
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var contentGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnSpacing = 8,
        };
        int col = 0;

        bool hasAvatar = !string.IsNullOrWhiteSpace(item.ImageSource) || !string.IsNullOrWhiteSpace(item.FallbackText);
        if (hasAvatar)
        {
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            double size = account ? 38 : 24;
            var miniAvatar = BuildAvatarElement(size, size, item.ImageSource, item.FallbackText, item.Text);
            Grid.SetColumn(miniAvatar, col++);
            contentGrid.Children.Add(miniAvatar);
        }
        else if (!string.IsNullOrEmpty(item.Glyph))
        {
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon
            {
                Glyph = item.Glyph,
                FontFamily = new FontFamily(IconFontStack),
                FontSize = account ? 16 : 13.5,
                Width = account ? 38 : double.NaN,
                Foreground = item.IsChecked ? _brush(ThemeBrushKeys.Accent) : _brush(ThemeBrushKeys.Muted),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, col++);
            contentGrid.Children.Add(icon);
        }

        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };

        var titleLine = new Grid { ColumnSpacing = 6 };
        titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var primaryText = new TextBlock
        {
            Text = item.Text ?? string.Empty,
                FontSize = account ? 14 : 12.5,
                FontWeight = item.IsChecked || account && hasAvatar ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = _brush(ThemeBrushKeys.Text),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(primaryText, 0);
        titleLine.Children.Add(primaryText);

        if (!string.IsNullOrWhiteSpace(item.BadgeText) || !string.IsNullOrWhiteSpace(item.BadgeImageSource))
        {
            titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var miniBadge = IsHeroFlyout(flyout) && item.BadgeVariant is UiBadgeVariants.VipCvip
                or UiBadgeVariants.VipSvip or UiBadgeVariants.VipPackage or UiHeroVariants.Vip
                ? BuildHeroVip(item.BadgeImageSource, item.BadgeText)
                : BuildBadgeElement(item.BadgeText, item.BadgeVariant, glyph: null,
                    imageSource: item.BadgeImageSource, imageHeight: 15, fontSize: 9.5, compact: true);
            Grid.SetColumn(miniBadge, 1);
            titleLine.Children.Add(miniBadge);
        }
        textStack.Children.Add(titleLine);

        if (!string.IsNullOrWhiteSpace(item.Detail))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = item.Detail,
                FontSize = account ? 12 : 11,
                Foreground = _brush(ThemeBrushKeys.Muted),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
        }
        Grid.SetColumn(textStack, col++);
        contentGrid.Children.Add(textStack);

        if (item.IsChecked)
        {
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var check = new FontIcon
            {
                Glyph = "\uE73E",
                FontFamily = new FontFamily(IconFontStack),
                FontSize = 12,
                Foreground = _brush(ThemeBrushKeys.Accent),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(check, col);
            contentGrid.Children.Add(check);
        }

        string primaryCmd = (item.Command ?? string.Empty).Trim();
        bool primaryEnabled = !item.IsDisabled && primaryCmd.Length > 0 && _options.Command is not null;
        if (account && hasAvatar && primaryCmd.Length == 0)
        {
            contentGrid.Margin = new Thickness(8, 5, 8, 5);
            ApplyAutomationId(contentGrid, null, "menu-item", null, index.ToString());
            rowGrid.Children.Add(contentGrid);
        }
        else
        {
            var mainButton = new Button
            {
                Content = contentGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                MinHeight = 32,
                Padding = new Thickness(8, 5, 8, 5),
                CornerRadius = Corner(6),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Foreground = _brush(ThemeBrushKeys.Text),
                IsEnabled = primaryEnabled,
                Opacity = item.IsDisabled ? (account ? 0.75 : 0.55) : 1.0,
            };
            if (primaryEnabled)
            {
                string? arg = item.Argument;
                mainButton.Click += (_, _) =>
                {
                    flyout.Hide();
                    InvokeCommand(primaryCmd, arg, "selected");
                };
            }
            ApplyAutomationId(mainButton, null, "menu-item", primaryCmd, index.ToString());
            Grid.SetColumn(mainButton, 0);
            rowGrid.Children.Add(mainButton);
        }

        if (hasSecondary)
        {
            string secondaryCmd = (item.SecondaryCommand ?? string.Empty).Trim();
            bool secondaryEnabled = secondaryCmd.Length > 0 && !item.IsDisabled && _options.Command is not null;
            var secondaryButton = new Button
            {
                Content = new FontIcon
                {
                    Glyph = !string.IsNullOrEmpty(item.SecondaryGlyph) ? item.SecondaryGlyph : "\uE74D",
                    FontFamily = new FontFamily(IconFontStack),
                    FontSize = 12.5,
                    Foreground = _brush(ThemeBrushKeys.Muted),
                },
                MinWidth = 28,
                MinHeight = 28,
                Padding = new Thickness(6, 5, 6, 5),
                CornerRadius = Corner(6),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = secondaryEnabled,
                Opacity = account && !secondaryEnabled ? 0.55 : 1,
            };
            if (secondaryEnabled)
            {
                string? secArg = item.SecondaryArgument;
                secondaryButton.Click += (_, _) =>
                {
                    flyout.Hide();
                    InvokeCommand(secondaryCmd, secArg, "selected");
                };
            }
            if (account && !string.IsNullOrWhiteSpace(item.SecondaryTooltip))
                AutomationProperties.SetName(secondaryButton, item.SecondaryTooltip);
            ApplyAutomationId(secondaryButton, null, "menu-item-secondary", secondaryCmd, index.ToString());
            FrameworkElement secondary = account && !secondaryEnabled
                ? new Border { Background = new SolidColorBrush(Colors.Transparent), Child = secondaryButton }
                : secondaryButton;
            ApplyTooltip(secondary, item.SecondaryTooltip);
            Grid.SetColumn(secondary, 1);
            rowGrid.Children.Add(secondary);
        }

        return rowGrid;
    }

    private static List<UiMenuItem> FilterMenuItems(List<UiMenuItem> items, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return items;

        var result = new List<UiMenuItem>();
        UiMenuItem? pendingHeader = null;

        foreach (var item in items)
        {
            if (item.IsDivider)
                continue;
            if (item.IsGroupHeader)
            {
                pendingHeader = item;
                continue;
            }

            bool match =
                (!string.IsNullOrEmpty(item.Text) && item.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(item.Detail) && item.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(item.BadgeText) && item.BadgeText.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (!match)
                continue;

            if (pendingHeader is not null)
            {
                result.Add(pendingHeader);
                pendingHeader = null;
            }
            result.Add(item);
        }

        return result;
    }

    private void InvokeCommand(string commandId, string? argument, string soundId)
    {
        _options.PlaySound?.Invoke(soundId);
        _options.Command?.Invoke(commandId, argument);
    }

    private CornerRadius Corner(double design)
    {
        // When the host supplies SweepCorners (LauncherCornerStyle.Sweep), keep the design
        // radius here so Sweep registers the true Win11 design radius and flattens to 0 in Win10.
        if (_options.SweepCorners is not null)
            return new CornerRadius(design);
        return new CornerRadius(_options.Rounded ? design : 0);
    }

    private static Brush ContrastBrushFor(Brush background, Brush fallback)
    {
        if (background is SolidColorBrush solid)
        {
            double lum = (0.299 * solid.Color.R + 0.587 * solid.Color.G + 0.114 * solid.Color.B) / 255d;
            return new SolidColorBrush(lum > 0.55 ? Colors.Black : Colors.White);
        }
        return fallback;
    }

    private static void ApplyTooltip(DependencyObject target, string? tooltip)
    {
        if (!string.IsNullOrWhiteSpace(tooltip))
            ToolTipService.SetToolTip(target, tooltip.Trim());
    }

    private static void ApplyAutomationId(DependencyObject target, string? explicitId, string kind, string? command, string? discriminator)
    {
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            AutomationProperties.SetAutomationId(target, explicitId.Trim());
            return;
        }

        string cmdSlug = SanitizeIdPart(command);
        string argSlug = SanitizeIdPart(discriminator);
        string id = cmdSlug.Length > 0
            ? (argSlug.Length > 0 ? $"PluginUi.{kind}.{cmdSlug}.{argSlug}" : $"PluginUi.{kind}.{cmdSlug}")
            : (argSlug.Length > 0 ? $"PluginUi.{kind}.{argSlug}" : $"PluginUi.{kind}");
        AutomationProperties.SetAutomationId(target, id);
    }

    private static string SanitizeIdPart(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var chars = new List<char>(Math.Min(raw.Length, 32));
        foreach (char c in raw.Trim())
        {
            if (chars.Count >= 32)
                break;
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
                chars.Add(c);
            else if (c is ' ' or ':' or '/')
                chars.Add('-');
        }
        return new string(chars.ToArray()).Trim('-');
    }

    private static string SearchPlaceholderText(string? language) => NormalizeLang(language) switch
    {
        "zh-hant" => "搜尋…",
        "en" => "Search…",
        "ja" => "検索…",
        _ => "搜索…",
    };

    private static string EmptySearchText(string? language) => NormalizeLang(language) switch
    {
        "zh-hant" => "沒有相符項目",
        "en" => "No matching items",
        "ja" => "一致する項目がありません",
        _ => "没有匹配项",
    };

    private static string NormalizeLang(string? language)
    {
        string value = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (value.StartsWith("zh-hant") || value.StartsWith("zh-tw") || value.StartsWith("zh-hk"))
            return "zh-hant";
        if (value.StartsWith("en"))
            return "en";
        if (value.StartsWith("ja"))
            return "ja";
        return "zh-cn";
    }
}
