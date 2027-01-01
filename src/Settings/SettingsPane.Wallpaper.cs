using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private readonly List<WallpaperEngineItem> _weLibrary = [];
    private const int WallpaperThumbnailLimit = 32;
    private readonly Dictionary<string, WriteableBitmap> _weThumbCache = new(StringComparer.OrdinalIgnoreCase);

    internal void ReleaseTransientImageCaches()
    {
        WorkshopControl.ClearPreviewCache();
        if (!IsWallpaperGalleryOpen)
        {
            _weThumbCache.Clear();
            _weThumbOrder.Clear();
        }
    }
    private readonly Queue<string> _weThumbOrder = new();
    private readonly SemaphoreSlim _weThumbnailSlots = new(3);
    private readonly Dictionary<Button, CancellationTokenSource> _weRealized = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _weSearchTimer;
    private int _weScanVersion;
    private bool IsWallpaperGalleryOpen => BackgroundDialogOpen && _backgroundSource == BackgroundSource.Engine;
    private bool _wallpaperControlsReady;
    private readonly Action _closeAccentEditor;
    private bool _weScanning;
    private bool _weScannedOnce;
    private bool _weDetected;
    private string _weFilter = "all";
    private string _weSearchQuery = string.Empty;

    internal event EventHandler? WallpaperImportRequested;
    internal int WallpaperImportGeneration { get; private set; }


    private void ApplyWallpaperLabels()
    {
        if (BackgroundSummaryLabel is null)
            return;

        BackgroundSummaryLabel.Text = _text("skinTheme");
        ApplyBackgroundLabels();
        WallpaperAccentLabel.Text = _text("accentPickerLabel");
        WallpaperAccentAction.Text = _text("accentPickerPalette");
        WallpaperAccentResetText.Text = _text("accentPickerAutomatic");
        AutomationProperties.SetName(WallpaperAccentButton, WallpaperAccentLabel.Text + "\n" + WallpaperAccentAction.Text);
        AutomationProperties.SetName(WallpaperAccentResetButton, WallpaperAccentResetText.Text);
        WallpaperAccentSampleText.Text = _text("accentPickerSample");
        AutomationProperties.SetName(WallpaperAccentSampleButton, WallpaperAccentSampleText.Text);
        WallpaperImportButton.Content = _text("wallpaperImport");
        UpdateScanButtonLabel();
        WallpaperClearButton.Content = _text("wallpaperClear");
        WallpaperDimLabel.Text = _text("wallpaperDimLabel");
        WallpaperFitLabel.Text = _text("wallpaperFitLabel");
        SetItemText(WallpaperFitComboBox, ["wallpaperFitStretch", "wallpaperFitCover", "wallpaperFitContain"]);
        WallpaperFpsLabel.Text = _text("wallpaperFpsLabel");
        WallpaperSearchBox.PlaceholderText = _text("wallpaperSearchPlaceholder");
        WallpaperFilterAllButton.Content = _text("wallpaperFilterAll");
        WallpaperFilterSceneButton.Content = _text("wallpaperFilterScene");
        WallpaperFilterVideoButton.Content = _text("wallpaperFilterVideo");
        WallpaperFilterWebButton.Content = _text("wallpaperFilterWeb");
        WallpaperFilterImageButton.Content = _text("wallpaperFilterImage");

        AutomationProperties.SetName(WallpaperImportButton, _text("wallpaperImport"));
        AutomationProperties.SetName(WallpaperScanButton, _text("wallpaperScanWe"));
        AutomationProperties.SetName(WallpaperClearButton, _text("wallpaperClear"));
        AutomationProperties.SetLabeledBy(WallpaperDimSlider, WallpaperDimLabel);
        AutomationProperties.SetLabeledBy(WallpaperFitComboBox, WallpaperFitLabel);
        AutomationProperties.SetLabeledBy(WallpaperFpsComboBox, WallpaperFpsLabel);
        AutomationProperties.SetName(WallpaperSearchBox, _text("wallpaperSearchPlaceholder"));
        UpdateWallpaperControls();
        WallpaperFilterEmpty.Text = _text("wallpaperFilterEmpty");
        UpdateRealizedWallpaperTiles();
    }

    private void UpdateScanButtonLabel()
    {
        string label = _text(_weScannedOnce ? "wallpaperRescan" : "wallpaperScanWe");
        AutomationProperties.SetName(WallpaperScanButton, label);
        ToolTipService.SetToolTip(WallpaperScanButton, label);
    }

    private void UpdateWallpaperControls()
    {
        if (BackgroundSummaryLabel is null)
            return;

        UpdateBackgroundSection();
        _wallpaperControlsReady = false;
        try
        {
            bool hasWp = BackgroundDialogOpen && _appearance.HasWallpaper &&
                ((_backgroundSource == BackgroundSource.Custom && _appearance.WallpaperMode == "custom") ||
                 (_backgroundSource == BackgroundSource.Engine && _appearance.WallpaperMode == "we"));
            WallpaperClearButton.IsEnabled = hasWp;
            ActiveWallpaperRow.Visibility = WallpaperClearButton.Visibility = hasWp ? Visibility.Visible : Visibility.Collapsed;
            UpdateWallpaperAccent();

            if (hasWp)
            {
                string kindBadge = WallpaperKindLabel(_appearance.WallpaperKind);
                string title = !string.IsNullOrWhiteSpace(_appearance.WallpaperTitle)
                    ? _appearance.WallpaperTitle!
                    : Path.GetFileName(_appearance.WallpaperSource ?? string.Empty);
                CurrentBackgroundText.Text = string.Format(
                    CultureInfo.CurrentCulture,
                    _text("wallpaperActiveFormat"),
                    title,
                    kindBadge);
                CurrentBackgroundText.Visibility = Visibility.Visible;
            }


            int dim = Math.Clamp(_appearance.WallpaperDimPercent, 0, 80);
            WallpaperDimSlider.Value = dim;
            WallpaperDimValue.Text = $"{dim}%";

            int fps = _appearance.WallpaperFps switch { <= 20 => 15, >= 45 => 60, _ => 30 };
            SelectWallpaperFps(fps);
            SelectWallpaperFit(_appearance.WallpaperFit);
            WallpaperFpsRow.Visibility = hasWp && string.Equals(_appearance.WallpaperKind, "scene", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

            bool showWebWarning = hasWp &&
                !LauncherThemeSupport.IsSupported &&
                _appearance.WallpaperKind is "video" or "scene" or "web";
            WallpaperWebViewHint.Text = _text("wallpaperWebViewFallback");
            WallpaperWebViewHint.Visibility = showWebWarning ? Visibility.Visible : Visibility.Collapsed;

            if (IsWallpaperGalleryOpen)
                UpdateWallpaperFilterVisuals();
        }
        finally
        {
            _wallpaperControlsReady = true;
        }
    }

    internal void EnsureWallpaperLibraryScanned()
    {
        if (!IsWallpaperGalleryOpen || _weScannedOnce || _weScanning)
            return;
        _ = ScanWallpaperEngineAsync(force: false);
    }

    internal void SetWallpaperStatus(string message, bool error = false)
    {
        if (WallpaperStatusText is null)
            return;
        WallpaperStatusText.Text = message;
        if (error && !_highContrast && LauncherPalette.TryParseColor("#B42318", out var errorColor))
            WallpaperStatusText.Foreground = Brush(errorColor);
        else
            WallpaperStatusText.Foreground = (Brush)Resources["MutedBrush"];
        WallpaperStatusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal bool ApplyImportedWallpaper(ImportedWallpaperResult imported)
    {
        _closeAccentEditor();
        bool saved = Commit(_appearance with
        {
            WallpaperMode = "custom",
            AccentMode = "wallpaper",
            LauncherAccentId = null,
            WallpaperSource = imported.StoredFileName,
            WallpaperKind = imported.Kind == WallpaperMediaKind.Video ? "video" : "image",
            WallpaperTitle = imported.Title,
        });
        if (saved)
            SetWallpaperStatus(string.Format(CultureInfo.CurrentCulture, _text("wallpaperImportedFormat"), imported.Title));
        else
            SetWallpaperStatus(_text("appearanceSaveUnavailable"), error: true);
        // A failed write can leave a live session-only preview using this copy.
        return saved || string.Equals(_appearance.WallpaperSource, imported.StoredFileName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ScanWallpaperEngineAsync(bool force)
    {
        if (!IsWallpaperGalleryOpen || _weScanning)
            return;
        int version = ++_weScanVersion;
        _weScanning = true;
        WallpaperScanButton.IsEnabled = false;
        WallpaperScanProgress.Visibility = Visibility.Visible;
        SetWallpaperStatus(_text("wallpaperScanning"));
        try
        {
            var (info, items) = await Task.Run(() => LauncherWallpaperEngine.ScanLibrary(force));
            if (!IsWallpaperGalleryOpen || version != _weScanVersion)
                return;
            _weScannedOnce = true;
            _weDetected = info.Installed;
            _weLibrary.Clear();
            _weLibrary.AddRange(items);
            if (force)
            {
                _weThumbCache.Clear();
                _weThumbOrder.Clear();
            }

            UpdateScanButtonLabel();
            ShowWallpaperLibrary();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!IsWallpaperGalleryOpen || version != _weScanVersion)
                return;
            SetWallpaperStatus(_text("wallpaperScanFailed"), error: true);
            LauncherLog.Write("wallpaper", $"扫描本机壁纸失败：{error.Message}");
        }
        finally
        {
            if (version == _weScanVersion)
            {
                _weScanning = false;
                WallpaperScanButton.IsEnabled = true;
                WallpaperScanProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderWallpaperGallery()
    {
        if (!IsWallpaperGalleryOpen || _weLibrary.Count == 0) return;
        string query = _weSearchQuery.Trim();
        var filtered = _weLibrary.Where(item =>
        {
            bool kindOk = _weFilter switch
            {
                "scene" => item.Kind == WallpaperMediaKind.Scene,
                "video" => item.Kind == WallpaperMediaKind.Video,
                "web" => item.Kind == WallpaperMediaKind.Web,
                "image" => item.Kind == WallpaperMediaKind.Image,
                _ => true,
            };
            if (!kindOk)
                return false;
            if (query.Length == 0)
                return true;
            return item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        // Keep one immutable source per repeater. Replacing a live source during recycling
        // can make WinUI reuse a pending removal for a different filter.
        ClearWallpaperGallery();
        if (filtered.Count == 0)
        {
            WallpaperFilterEmpty.Visibility = Visibility.Visible;
            return;
        }
        var results = (ItemsRepeater)((DataTemplate)Resources["WallpaperResultsTemplate"]).LoadContent();
        SizeWallpaperTiles(results, WallpaperGalleryScroller.ActualWidth);
        results.ItemsSource = filtered;
        WallpaperGalleryScroller.Children.Add(results);
    }

    private void SelectWallpaperEngineItem(WallpaperEngineItem item)
    {
        if (IsActiveWallpaper(item)) return;
        string kind = item.Kind switch
        {
            WallpaperMediaKind.Video => "video",
            WallpaperMediaKind.Web => "web",
            WallpaperMediaKind.Image => "image",
            _ => "scene",
        };
        Commit(_appearance with
        {
            WallpaperMode = "we",
            WallpaperSource = item.ProjectDir,
            WallpaperKind = kind,
            WallpaperTitle = item.Title,
        });
    }

    private string WallpaperKindLabel(string? kind) => (kind ?? string.Empty).ToLowerInvariant() switch
    {
        "video" => _text("wallpaperKindVideo"),
        "web" => _text("wallpaperKindWeb"),
        "image" => _text("wallpaperKindImage"),
        _ => _text("wallpaperKindScene"),
    };

    private void UpdateWallpaperFilterVisuals()
    {
        if (WallpaperFilterAllButton is null)
            return;
        var accentSoft = (Brush)Resources["AccentSoftBrush"];
        var onAccentSoft = (Brush)Resources["OnAccentSoftBrush"];
        var surface = (Brush)Resources["SurfaceBrush"];
        var text = (Brush)Resources["TextBrush"];
        var accent = (Brush)Resources["AccentBrush"];
        var line = (Brush)Resources["LineBrush"];

        void StylePill(Button button, bool active)
        {
            button.Background = active ? accentSoft : surface;
            button.Foreground = active ? onAccentSoft : text;
            button.BorderBrush = active ? accent : line;
        }

        StylePill(WallpaperFilterAllButton, _weFilter == "all");
        StylePill(WallpaperFilterSceneButton, _weFilter == "scene");
        StylePill(WallpaperFilterVideoButton, _weFilter == "video");
        StylePill(WallpaperFilterWebButton, _weFilter == "web");
        StylePill(WallpaperFilterImageButton, _weFilter == "image");
    }

    private void WallpaperImportButton_Click(object sender, RoutedEventArgs args)
    {
        WallpaperImportRequested?.Invoke(this, EventArgs.Empty);
    }

    private void WallpaperScanButton_Click(object sender, RoutedEventArgs args)
    {
        _ = ScanWallpaperEngineAsync(force: true);
    }

    private Windows.UI.Color CurrentWallpaperAccent() =>
        LauncherPalette.TryGetLauncherAccentColor(_appearance.EffectiveLauncherAccentId, out var custom)
            ? custom : ((SolidColorBrush)Resources["AccentBrush"]).Color;

    private static string AccentHex(Windows.UI.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void UpdateWallpaperAccent()
    {
        bool visible = BackgroundDialogOpen && _backgroundSource == BackgroundSource.Custom &&
            _appearance.CanCustomizeBackgroundAccent;
        WallpaperAccentRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            _closeAccentEditor();
            return;
        }
        var color = CurrentWallpaperAccent();
        WallpaperAccentSwatch.Fill = Brush(color);
        WallpaperAccentValue.Text = AccentHex(color);
        WallpaperAccentResetButton.IsEnabled = _appearance.EffectiveLauncherAccentId is not null;
        AutomationProperties.SetHelpText(WallpaperAccentButton, WallpaperAccentValue.Text);
    }

    private void SetWallpaperAccent(string? accent)
    {
        if (!_wallpaperControlsReady || !_appearanceReady || !BackgroundDialogOpen || _isClosing ||
            _backgroundSource != BackgroundSource.Custom || !_appearance.CanCustomizeBackgroundAccent ||
            accent == _appearance.EffectiveLauncherAccentId) return;
        Commit(_appearance with { AccentMode = accent is null ? "wallpaper" : "custom", LauncherAccentId = accent });
    }

    private void WallpaperAccentResetButton_Click(object sender, RoutedEventArgs args)
    {
        _closeAccentEditor();
        WallpaperAccentButton.Focus(FocusState.Programmatic);
        SetWallpaperAccent(null);
    }

    private void WallpaperClearButton_Click(object sender, RoutedEventArgs args)
    {
        // The host removes the old copy only after the new settings have been saved.
        WallpaperImportGeneration++;
        Commit(_appearance with
        {
            WallpaperMode = "none",
            WallpaperSource = null,
            WallpaperKind = null,
            WallpaperTitle = null,
        });
        SetWallpaperStatus(string.Empty);
    }

    private void WallpaperFilterButton_Click(object sender, RoutedEventArgs args)
    {
        if (IsWallpaperGalleryOpen && sender is Button { Tag: string tag } && tag != _weFilter)
        {
            _weSearchTimer?.Stop();
            _weFilter = tag;
            UpdateWallpaperFilterVisuals();
            // Let WinUI finish routing the click and moving focus before recycling results.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RenderWallpaperGallery);
        }
    }

    private void WallpaperSearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        _weSearchQuery = WallpaperSearchBox.Text ?? string.Empty;
        if (!IsWallpaperGalleryOpen || _weLibrary.Count == 0)
            return;
        if (_weSearchTimer is null)
        {
            _weSearchTimer = DispatcherQueue.CreateTimer();
            _weSearchTimer.Interval = TimeSpan.FromMilliseconds(200);
            _weSearchTimer.IsRepeating = false;
            _weSearchTimer.Tick += (_, _) => RenderWallpaperGallery();
        }
        _weSearchTimer.Stop();
        _weSearchTimer.Start();
    }

    private void WallpaperDimSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        int dim = Math.Clamp((int)Math.Round(args.NewValue / 5d, MidpointRounding.AwayFromZero) * 5, 0, 80);
        if (WallpaperDimValue is not null)
            WallpaperDimValue.Text = $"{dim}%";
        if (!_wallpaperControlsReady || _appearance.WallpaperDimPercent == dim)
            return;
        Commit(_appearance with { WallpaperDimPercent = dim });
    }

    private void WallpaperFitComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_wallpaperControlsReady || WallpaperFitComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        if (string.Equals(_appearance.WallpaperFit, tag, StringComparison.OrdinalIgnoreCase))
            return;
        Commit(_appearance with { WallpaperFit = tag });
    }

    private void SelectWallpaperFit(string? fit)
    {
        string target = fit is "cover" or "contain" ? fit : "stretch";
        for (int i = 0; i < WallpaperFitComboBox.Items.Count; i++)
        {
            if (WallpaperFitComboBox.Items[i] is ComboBoxItem { Tag: string tag } && tag == target)
            {
                WallpaperFitComboBox.SelectedIndex = i;
                return;
            }
        }
        WallpaperFitComboBox.SelectedIndex = 0;
    }

    private void WallpaperFpsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_wallpaperControlsReady || WallpaperFpsComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        if (!int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
            return;
        if (_appearance.WallpaperFps == fps)
            return;
        Commit(_appearance with { WallpaperFps = fps });
    }

    private void SelectWallpaperFps(int fps)
    {
        string target = fps.ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i < WallpaperFpsComboBox.Items.Count; i++)
        {
            if (WallpaperFpsComboBox.Items[i] is ComboBoxItem { Tag: string tag } && tag == target)
            {
                WallpaperFpsComboBox.SelectedIndex = i;
                return;
            }
        }
        WallpaperFpsComboBox.SelectedIndex = 1;
    }

}
