using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private void RefreshWallpaperGalleryVisibility()
    {
        UpdateWallpaperControls();
        if (!IsWallpaperGalleryOpen)
        {
            LeaveWallpaperGallery();
            return;
        }
        if (_weScanning)
            return;
        if (_weScannedOnce)
            ShowWallpaperLibrary();
        else
            EnsureWallpaperLibraryScanned();
    }

    private void ShowWallpaperLibrary()
    {
        if (!IsWallpaperGalleryOpen)
            return;
        bool hasItems = _weLibrary.Count != 0;
        WallpaperWeToolbar.Visibility = WallpaperGalleryScroller.Visibility =
            hasItems ? Visibility.Visible : Visibility.Collapsed;
        if (!hasItems)
        {
            ClearWallpaperGallery();
            SetWallpaperStatus(_text(_weDetected ? "wallpaperWeEmpty" : "wallpaperWeNotFound"));
            return;
        }
        SetWallpaperStatus(string.Empty);
        RenderWallpaperGallery();
    }

    private void ClearWallpaperGallery()
    {
        WallpaperGalleryScroller.Children.Clear();
        WallpaperFilterEmpty.Visibility = Visibility.Collapsed;
        foreach (var operation in _weRealized.Values)
        {
            operation.Cancel();
            operation.Dispose();
        }
        _weRealized.Clear();
    }

    private void LeaveWallpaperGallery()
    {
        ++_weScanVersion;
        _weScanning = false;
        _weSearchTimer?.Stop();
        WallpaperScanButton.IsEnabled = true;
        WallpaperScanProgress.Visibility = WallpaperWeToolbar.Visibility = WallpaperGalleryScroller.Visibility =
            Visibility.Collapsed;
        ClearWallpaperGallery();
        _weThumbCache.Clear();
        _weThumbOrder.Clear();
    }

    private void WallpaperGalleryScroller_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (WallpaperGalleryScroller.Children.FirstOrDefault() is ItemsRepeater results)
            SizeWallpaperTiles(results, args.NewSize.Width);
    }

    private static void SizeWallpaperTiles(ItemsRepeater results, double width)
    {
        if (width <= 0 || results.Layout is not UniformGridLayout layout) return;
        int columns = width switch { >= 740 => 4, >= 540 => 3, >= 316 => 2, _ => 1 };
        layout.MaximumRowsOrColumns = columns;
        double cell = (width - 8 * (columns - 1)) / columns;
        layout.MinItemHeight = Math.Round((cell - 12) * 9 / 16) + 34;
    }

    private bool IsActiveWallpaper(WallpaperEngineItem item) =>
        _appearance.WallpaperMode == "we" &&
        string.Equals(_appearance.WallpaperSource, item.ProjectDir, StringComparison.OrdinalIgnoreCase);

    private void WallpaperTile_Click(object sender, RoutedEventArgs args)
    {
        if (IsWallpaperGalleryOpen && sender is Button { Tag: WallpaperEngineItem item } button &&
            _weRealized.ContainsKey(button))
            SelectWallpaperEngineItem(item);
    }

    private void WallpaperTile_Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (sender.Parent != WallpaperGalleryScroller || args.Element is not Button button || !IsWallpaperGalleryOpen ||
            sender.ItemsSource is not List<WallpaperEngineItem> items || (uint)args.Index >= (uint)items.Count)
            return;
        var item = items[args.Index];
        ReleaseWallpaperTile(button);
        var request = new CancellationTokenSource();
        _weRealized.Add(button, request);
        button.Tag = item;
        AutomationProperties.SetName(button, item.Title);
        AutomationProperties.SetAutomationId(button, "WallpaperTile_" + item.Id);
        ToolTipService.SetToolTip(button, item.Title);
        var image = (Image)button.FindName("TilePreview");
        var placeholder = (FontIcon)button.FindName("TilePlaceholder");
        placeholder.Glyph = item.Kind == WallpaperMediaKind.Video ? "\uE714" : "\uE91B";
        placeholder.Visibility = Visibility.Visible;
        ((TextBlock)button.FindName("TileTitle")).Text = item.Title;
        var desktop = (Border)button.FindName("DesktopBadge");
        desktop.Visibility = item.IsDesktopCurrent ? Visibility.Visible : Visibility.Collapsed;
        desktop.Background = (Brush)ContentArea.Resources["DetailAccent"];
        ((TextBlock)button.FindName("DesktopText")).Foreground = (Brush)ContentArea.Resources["DetailOnAccent"];
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        button.CornerRadius = new CornerRadius(rounded ? 6 : 0);
        ((Grid)button.FindName("TileImage")).CornerRadius = new CornerRadius(rounded ? 4 : 0);
        desktop.CornerRadius = ((Border)button.FindName("KindBadge")).CornerRadius = new CornerRadius(rounded ? 4 : 0);
        UpdateWallpaperTile(button, item);
        if (!string.IsNullOrEmpty(item.PreviewPath))
            _ = LoadWallpaperThumbnailAsync(item.PreviewPath, image, placeholder, request.Token);
    }

    private void WallpaperTile_Clearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is Button button) ReleaseWallpaperTile(button);
    }

    private void ReleaseWallpaperTile(Button button)
    {
        if (_weRealized.Remove(button, out var request))
        {
            request.Cancel();
            request.Dispose();
        }
        button.Tag = null;
        ((Image)button.FindName("TilePreview")).Source = null;
    }

    private void UpdateRealizedWallpaperTiles()
    {
        foreach (var button in _weRealized.Keys)
            if (button.Tag is WallpaperEngineItem item) UpdateWallpaperTile(button, item);
    }

    private void UpdateWallpaperTile(Button button, WallpaperEngineItem item)
    {
        bool selected = IsActiveWallpaper(item);
        button.BorderBrush = (Brush)Resources[selected ? "AccentBrush" : "LineBrush"];
        button.Background = (Brush)Resources[selected ? "AccentSoftBrush" : "SurfaceBrush"];
        ((FontIcon)button.FindName("TileSelected")).Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)button.FindName("TileTitle")).Foreground = (Brush)Resources[selected ? "OnAccentSoftBrush" : "TextBrush"];
        ((TextBlock)button.FindName("KindText")).Text = WallpaperKindLabel(item.Kind.ToString().ToLowerInvariant());
        ((TextBlock)button.FindName("DesktopText")).Text = _text("wallpaperDesktopBadge");
        AutomationProperties.SetItemStatus(button, selected ? _text("updatesSelected") : string.Empty);
    }

    private async Task LoadWallpaperThumbnailAsync(string path, Image target, FontIcon placeholder, CancellationToken token)
    {
        try
        {
            if (!_weThumbCache.TryGetValue(path, out var source))
            {
                await _weThumbnailSlots.WaitAsync(token);
                try
                {
                    // Decode a bounded first frame on a worker. XAML objects stay on the dispatcher.
                    using var pixels = await Task.Run(() => DecodeWallpaperThumbnailAsync(path, token), token);
                    if (pixels is null || token.IsCancellationRequested) return;
                    // A completed pixel buffer can be reused across filters without leaving a
                    // pending SoftwareBitmapSource upload on a recycled image.
                    source = new WriteableBitmap(pixels.PixelWidth, pixels.PixelHeight);
                    pixels.CopyToBuffer(source.PixelBuffer);
                    source.Invalidate();
                    if (_weThumbCache.TryAdd(path, source))
                    {
                        _weThumbOrder.Enqueue(path);
                        if (_weThumbOrder.Count > WallpaperThumbnailLimit)
                            _weThumbCache.Remove(_weThumbOrder.Dequeue());
                    }
                }
                finally { _weThumbnailSlots.Release(); }
            }
            if (token.IsCancellationRequested || !IsWallpaperGalleryOpen) return;
            target.Source = source;
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or OperationCanceledException or NotSupportedException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            // A missing, unsupported or recycled preview keeps its placeholder.
        }
    }

    private static async Task<SoftwareBitmap?> DecodeWallpaperThumbnailAsync(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 16L * 1024 * 1024) return null;
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) return null;
        double scale = Math.Min(1, 384d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale))
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }
}
