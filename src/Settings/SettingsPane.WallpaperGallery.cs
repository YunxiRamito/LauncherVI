using System.Globalization;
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
            ClearWallpaperGalleryPage();
            SetWallpaperStatus(_text(_weDetected ? "wallpaperWeEmpty" : "wallpaperWeNotFound"));
            return;
        }
        SetWallpaperStatus(string.Format(CultureInfo.CurrentCulture, _text("wallpaperWeFoundFormat"), _weLibrary.Count));
        RenderWallpaperGallery();
    }

    private void ClearWallpaperGalleryPage()
    {
        ++_wallpaperGalleryRenderVersion;
        _wePageLoad?.Cancel();
        _wePageLoad?.Dispose();
        _wePageLoad = null;
        _wePageButtons.Clear();
        WallpaperGalleryPanel.Children.Clear();
    }

    private void LeaveWallpaperGallery()
    {
        ++_weScanVersion;
        _weScanning = false;
        _weSearchTimer?.Stop();
        WallpaperScanButton.IsEnabled = true;
        WallpaperScanProgress.Visibility = WallpaperWeToolbar.Visibility = WallpaperGalleryScroller.Visibility =
            Visibility.Collapsed;
        ClearWallpaperGalleryPage();
        _weThumbCache.Clear();
        _weThumbOrder.Clear();
    }

    private IEnumerable<Control> WallpaperGalleryFocusStops()
    {
        if (!IsWallpaperGalleryOpen || WallpaperWeToolbar.Visibility != Visibility.Visible)
            yield break;
        yield return WallpaperSearchBox;
        yield return WallpaperFilterAllButton;
        yield return WallpaperFilterSceneButton;
        yield return WallpaperFilterVideoButton;
        yield return WallpaperFilterWebButton;
        yield return WallpaperFilterImageButton;
        foreach (Button button in _wePageButtons)
            if (button.IsEnabled)
                yield return button;
    }

    private int WallpaperGalleryColumns() => WallpaperGalleryScroller.ActualWidth switch
    {
        >= 576 => 3,
        >= 360 => 2,
        _ => 1,
    };

    private void AddWallpaperPagination(int pages, int count, bool rounded)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var status = new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _text("wallpaperPageFormat"), _wePage + 1, pages, count),
            FontSize = 12,
            Foreground = (Brush)Resources["MutedBrush"],
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(status, 1);
        row.Children.Add(status);
        AddButton("wallpaperPreviousPage", _wePage - 1, 0);
        AddButton("wallpaperNextPage", _wePage + 1, 2);
        WallpaperGalleryPanel.Children.Add(row);

        void AddButton(string key, int page, int column)
        {
            var button = new Button
            {
                Content = _text(key),
                FontSize = 12,
                MinHeight = 32,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(rounded ? 6 : 0),
                IsEnabled = page >= 0 && page < pages,
            };
            AutomationProperties.SetName(button, _text(key));
            AutomationProperties.SetAutomationId(button, key);
            button.Click += (_, _) =>
            {
                if (!IsWallpaperGalleryOpen || !_wePageButtons.Contains(button))
                    return;
                _wePage = page;
                RenderWallpaperGallery(focusFirst: true);
            };
            if (!_reduceMotion)
                LauncherButtonMotion.AttachFade(button);
            Grid.SetColumn(button, column);
            row.Children.Add(button);
            _wePageButtons.Add(button);
        }
    }
}
