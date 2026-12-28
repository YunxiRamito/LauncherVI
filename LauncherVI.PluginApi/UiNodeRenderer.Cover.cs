using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace LauncherVI.Plugins;

public sealed partial class UiNodeRenderer
{
    private bool _onCover;

    private Grid RenderCover(UiNode node)
    {
        // The host already paints a one-DIP stroke around the cover.
        var innerCorner = Corner(HomeCorners.Card - 1);
        var cover = new Grid
        {
            MinHeight = double.IsFinite(node.Height) ? Math.Clamp(node.Height, 0, 480) : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = innerCorner
        };
        if (!string.IsNullOrEmpty(node.AutomationId))
            AutomationProperties.SetAutomationId(cover, node.AutomationId);

        if (!_options.HighContrast && UiAvatarSource.IsAllowedAvatarUrl(node.ImageSource, out var url) &&
            url != null && url.IdnHost.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase))
        {
            // Always keep the host's own surface and outline. Only a decoded media cover
            // adds a background layer, with a scrim matched to the host's text polarity.
            var art = new Border { CornerRadius = innerCorner, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            _options.AttachFade?.Invoke(art);
            cover.Children.Add(art);
            _ = LoadCoverAsync(art, url.AbsoluteUri);
        }

        var content = new Grid { Margin = new Thickness(14, 11, 14, 13), RowSpacing = 10 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var body = new StackPanel { Spacing = node.Spacing, VerticalAlignment = VerticalAlignment.Bottom };
        Grid.SetRow(body, 1);
        _onCover = true;
        try
        {
            foreach (var child in node.Children ?? [])
            {
                if (_nodes >= MaxNodes) break;
                if (RenderNode(child) is not { } element) continue;
                if (content.Children.Count == 0) content.Children.Add(element);
                else body.Children.Add(element);
            }
        }
        finally { _onCover = false; }
        content.Children.Add(body);
        cover.Children.Add(content);
        return cover;
    }

    private async Task LoadCoverAsync(Border art, string url)
    {
        try
        {
            byte[]? bytes = await UiAvatarSource.FetchAsync(url, _options.PluginDirectory, _options.CreateHttpClient);
            if (bytes is not { Length: > 0 }) return;
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 900 };
            await bitmap.SetSourceAsync(stream);
            art.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
            var tint = _options.IsDark ? Color.FromArgb(158, 0, 0, 0) : Color.FromArgb(185, 255, 255, 255);
            art.Child = new Border { Background = new SolidColorBrush(tint), CornerRadius = art.CornerRadius };
            art.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Keep the normal widget appearance if the media cover cannot be loaded.
        }
    }

    private Button RenderCoverButton(UiNode node)
    {
        bool accent = node.Variant == UiHeroVariants.Accent;
        bool detail = !string.IsNullOrWhiteSpace(node.Detail);
        Brush foreground = _brush(ThemeBrushKeys.Text);
        Brush background = _brush(ThemeBrushKeys.Soft);
        if (accent && !_options.HighContrast)
        {
            background = _brush(ThemeBrushKeys.Accent);
            foreground = ContrastBrushFor(background, foreground);
        }
        var line = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(node.Glyph))
        {
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.Children.Add(new FontIcon
            {
                Glyph = node.Glyph, FontFamily = new FontFamily(IconFontStack),
                FontSize = 16, Foreground = foreground, VerticalAlignment = VerticalAlignment.Center
            });
        }
        var label = new TextBlock
        {
            Text = node.Text, FontSize = node.FontSize > 0 ? node.FontSize : 13,
            FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = foreground, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        };
        Grid.SetColumn(label, line.ColumnDefinitions.Count);
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(label);
        if (detail)
        {
            var value = new TextBlock
            {
                Text = node.Detail, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 112, MaxLines = 1
            };
            Grid.SetColumn(value, line.ColumnDefinitions.Count);
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.Children.Add(value);
        }
        string command = node.Command?.Trim() ?? "";
        var button = new Button
        {
            Content = line, MinHeight = 42, CornerRadius = Corner(HomeCorners.Control), Background = background,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = detail ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 7, 12, 7), Foreground = foreground, BorderThickness = new Thickness(1),
            BorderBrush = _brush(ThemeBrushKeys.Line),
            IsEnabled = !node.Disabled && command.Length != 0 && _options.Command != null
        };
        if (button.IsEnabled)
        {
            string? argument = node.Argument;
            button.Click += (_, _) => InvokeCommand(command, argument, "selected");
        }
        ApplyTooltip(button, node.Tooltip);
        ApplyAutomationId(button, node.AutomationId, "button", command, node.Argument);
        AutomationProperties.SetName(button, detail ? node.Text + " " + node.Detail : node.Text);
        return button;
    }
}
