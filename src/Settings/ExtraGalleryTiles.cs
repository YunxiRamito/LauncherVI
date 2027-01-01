using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>Variable-height artwork tiles shared by the Mod list and its pack flyout.</summary>
internal sealed class ExtraGalleryTiles(LauncherDialogTheme theme)
{
    internal sealed record Tile(ButtonBase Button, Border Badge, FontIcon Glyph, TextBlock Size);

    private readonly SemaphoreSlim _slots = new(3);
    private readonly SolidColorBrush _surface = new(theme.Surface);
    private readonly SolidColorBrush _line = new(theme.Line);
    private readonly SolidColorBrush _accent = new(theme.Accent);
    private readonly SolidColorBrush _fill = new(theme.ControlAccent);
    private readonly SolidColorBrush _ink = new(theme.OnAccent);
    private readonly SolidColorBrush _muted = new(theme.Muted);
    private readonly bool _animate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled &&
        !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;

    internal static Grid CreateGrid()
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        grid.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) Layout(grid);
        };
        return grid;
    }

    // Match WorkshopPane's pack layout: auto rows allow localized notices to wrap without clipping.
    internal static void Layout(Grid grid)
    {
        int columns = Math.Clamp((int)((grid.ActualWidth + 10) / 210), 1, 3);
        int rows = (grid.Children.Count + columns - 1) / columns;
        while (grid.ColumnDefinitions.Count < columns) grid.ColumnDefinitions.Add(new());
        while (grid.ColumnDefinitions.Count > columns) grid.ColumnDefinitions.RemoveAt(grid.ColumnDefinitions.Count - 1);
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        for (int i = 0; i < grid.Children.Count; i++)
        {
            var control = (FrameworkElement)grid.Children[i];
            Grid.SetRow(control, i / columns);
            Grid.SetColumn(control, i % columns);
        }
    }

    private static FontIcon Icon(string glyph, Brush brush, double size) => new()
    {
        Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = size, Foreground = brush,
    };

    internal Tile Create(string id, string title, WorkshopItem? source, Uri? image, bool pack,
        string? notice = null, string description = "", int? downloads = null)
    {
        ButtonBase button = pack ? new Button() : new ToggleButton();
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Padding = new Thickness(0);
        button.MinWidth = 0;
        button.Background = _surface;
        button.CornerRadius = new CornerRadius(theme.Rounded ? 8 : 0);
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, title);
        string help = string.Join("\n", new[] { title, description, notice }.Where(t => !string.IsNullOrWhiteSpace(t)));
        ToolTipService.SetToolTip(button, new TextBlock { Text = help, MaxWidth = 320, TextWrapping = TextWrapping.Wrap });
        // A checked ToggleButton normally floods its content with the OS accent. Keep the
        // readable card surface and let the badge and outline carry the selection state.
        var content = new StackPanel { Background = _surface };
        button.Content = content;
        var artwork = new Grid { Height = 105 };
        var frame = new Border
        {
            Background = _line, Child = Icon("\uE74C", _muted, 28),
            CornerRadius = theme.Rounded ? new CornerRadius(7, 7, 0, 0) : new CornerRadius(0),
        };
        artwork.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width > 0 && args.NewSize.Width != args.PreviousSize.Width)
                artwork.Height = Math.Clamp(args.NewSize.Width * 0.46, 86, 164);
        };
        artwork.Children.Add(frame);
        if (source != null && image != null) AttachPreview(frame, source with { PreviewImage = image });
        var glyph = Icon("", _accent, 13);
        var badge = new Border
        {
            Child = glyph, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Width = 21, Height = 21, CornerRadius = new CornerRadius(theme.Rounded ? 5 : 0), Margin = new Thickness(9),
            BorderThickness = new Thickness(1), BorderBrush = _muted,
        };
        artwork.Children.Add(badge);
        content.Children.Add(artwork);
        var details = new StackPanel { Spacing = 3, Padding = new Thickness(10, 8, 10, 9) };
        content.Children.Add(details);
        details.Children.Add(new TextBlock
        {
            Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, Foreground = new SolidColorBrush(theme.Title),
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (description.Length != 0)
            details.Children.Add(new TextBlock
            {
                Text = description, Foreground = _muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        if (!string.IsNullOrWhiteSpace(notice))
            details.Children.Add(new TextBlock { Text = notice, Foreground = _muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var stats = new Grid { ColumnSpacing = 9 };
        var size = new TextBlock { FontSize = 12, Foreground = _muted, TextWrapping = TextWrapping.Wrap };
        if (downloads.HasValue)
        {
            stats.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            stats.ColumnDefinitions.Add(new());
            var counter = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
            counter.Children.Add(Icon("\uE896", _accent, 12));
            counter.Children.Add(new TextBlock { Text = downloads.Value.ToString("N0", CultureInfo.CurrentCulture), FontSize = 12, Foreground = _accent });
            stats.Children.Add(counter);
            Grid.SetColumn(size, 1);
        }
        stats.Children.Add(size);
        details.Children.Add(stats);
        AutomationProperties.SetHelpText(button, help);
        if (_animate) LauncherButtonMotion.AttachFade(button, 167);
        return new(button, badge, glyph, size);
    }

    internal void Mark(Tile tile, bool selected, string size)
    {
        if (tile.Button is ToggleButton toggle) toggle.IsChecked = selected;
        tile.Button.BorderBrush = selected ? _accent : _line;
        tile.Badge.Background = selected ? _fill : _surface;
        tile.Glyph.Foreground = selected ? _ink : _accent;
        tile.Glyph.Glyph = selected ? "\uE73E" : tile.Button is Button ? "\uE81E" : "";
        tile.Size.Text = size;
        AutomationProperties.SetItemStatus(tile.Button, size);
    }

    private void AttachPreview(Border frame, WorkshopItem source)
    {
        CancellationTokenSource? loading = null;
        bool tried = false;
        bool visible = false;
        frame.Unloaded += (_, _) =>
        {
            loading?.Cancel();
            loading = null;
        };
        frame.Loaded += (_, _) => LoadVisible();
        frame.EffectiveViewportChanged += (_, e) =>
        {
            visible = Math.Abs(e.BringIntoViewDistanceY) <= 160 && e.EffectiveViewport.Height > 0;
            LoadVisible();
        };
        async void LoadVisible()
        {
            if (!visible || !frame.IsLoaded || tried || loading != null || LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(LauncherOnlineStatus.NetworkToken);
            loading = request;
            try
            {
                await _slots.WaitAsync(request.Token);
                try
                {
                    request.CancelAfter(TimeSpan.FromSeconds(10));
                    var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
                    handler.AllowAutoRedirect = false;
                    using var client = new HttpClient(OnlineOperation.Guard(handler)) { MaxResponseContentBufferSize = WorkshopPreview.MaxBytes };
                    var bytes = await WorkshopPreview.FetchAsync(source, client, request.Token);
                    if (bytes == null) return;
                    using var bitmap = await WorkshopPreview.DecodeAsync(bytes, request.Token);
                    if (bitmap == null || request.IsCancellationRequested || !frame.IsLoaded) return;
                    var image = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
                    bitmap.CopyToBuffer(image.PixelBuffer);
                    image.Invalidate();
                    frame.Child = null;
                    frame.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
                    if (_animate) SkinMotionEffects.FadeInArtwork(frame);
                }
                finally { _slots.Release(); }
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or
                ArgumentException or COMException or InvalidOperationException or NotSupportedException)
            {
                // The image is optional. Keep the icon and all selection controls available.
            }
            finally
            {
                if (ReferenceEquals(loading, request))
                {
                    tried = frame.IsLoaded;
                    loading = null;
                }
            }
        }
    }
}
