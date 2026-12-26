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
using Windows.Storage.Streams;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private readonly List<WallpaperEngineItem> _weLibrary = [];
    private const int WallpaperPageSize = 12;
    private readonly Dictionary<string, BitmapImage> _weThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _weThumbOrder = new();
    private readonly SemaphoreSlim _weThumbnailSlots = new(3);
    private CancellationTokenSource? _wePageLoad;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _weSearchTimer;
    private readonly List<Button> _wePageButtons = [];
    private int _wePage;
    private int _weScanVersion;
    private int _weColumns;
    private bool IsWallpaperGalleryOpen => BackgroundDialogOpen && _backgroundSource == BackgroundSource.Engine;
    private bool _wallpaperControlsReady;
    private bool _weScanning;
    private bool _weScannedOnce;
    private bool _weDetected;
    private string _weFilter = "all";
    private string _weSearchQuery = string.Empty;
    private int _wallpaperGalleryRenderVersion;

    internal event EventHandler? WallpaperImportRequested;

    private void ApplyWallpaperLabels()
    {
        if (WallpaperHeading is null)
            return;

        WallpaperHeading.Text = _text("wallpaperHeading");
        ApplyBackgroundLabels();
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
        if (IsWallpaperGalleryOpen && _weLibrary.Count > 0)
            RenderWallpaperGallery();
    }

    private void UpdateScanButtonLabel()
    {
        string label = _text(_weScannedOnce ? "wallpaperRescan" : "wallpaperScanWe");
        AutomationProperties.SetName(WallpaperScanButton, label);
        ToolTipService.SetToolTip(WallpaperScanButton, label);
    }

    private void UpdateWallpaperControls()
    {
        if (WallpaperHeading is null)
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
            bool custom = hasWp && _appearance.CanCustomizeBackgroundAccent;
            WallpaperAccentRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            WallpaperAccentComboBox.IsEnabled = custom;
            if (custom)
            {
                LauncherPreferenceOption[] options = [
                    new(string.Empty, _text("themeColorFollowWallpaper")),
                    .. LauncherPalette.AccentPresetIds.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id))))
                ];
                SyncComboBoxOptions(WallpaperAccentComboBox, options, _appearance.EffectiveLauncherAccentId ?? string.Empty);
            }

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

    internal void ApplyImportedWallpaper(ImportedWallpaperResult imported)
    {
        Commit(_appearance with
        {
            WallpaperMode = "custom",
            AccentMode = "wallpaper",
            LauncherAccentId = null,
            WallpaperSource = imported.StoredFileName,
            WallpaperKind = imported.Kind == WallpaperMediaKind.Video ? "video" : "image",
            WallpaperTitle = imported.Title,
        });
        SetWallpaperStatus(string.Format(CultureInfo.CurrentCulture, _text("wallpaperImportedFormat"), imported.Title));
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
            if (_appearance.WallpaperMode == "we" && _weFilter == "all" && string.IsNullOrWhiteSpace(_weSearchQuery))
            {
                int active = _weLibrary.FindIndex(item =>
                    string.Equals(item.ProjectDir, _appearance.WallpaperSource, StringComparison.OrdinalIgnoreCase));
                if (active >= 0) _wePage = active / WallpaperPageSize;
            }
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

    private void RenderWallpaperGallery(bool focusFirst = false)
    {
        if (!IsWallpaperGalleryOpen || WallpaperGalleryPanel is null || _weLibrary.Count == 0)
            return;

        string? priorFocus = _wePageButtons.FirstOrDefault(b => b.FocusState != FocusState.Unfocused) is { } focused
            ? AutomationProperties.GetAutomationId(focused) : null;
        ClearWallpaperGalleryPage();
        int renderVersion = _wallpaperGalleryRenderVersion;
        _weColumns = WallpaperGalleryColumns();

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

        if (filtered.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = _text("wallpaperFilterEmpty"),
                FontSize = 12,
                Foreground = (Brush)Resources["MutedBrush"],
                Margin = new Thickness(4, 12, 4, 12),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            WallpaperGalleryPanel.Children.Add(empty);
            return;
        }

        _wePageLoad = new CancellationTokenSource();
        int columns = _weColumns;
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        string activeWeDir = string.Equals(_appearance.WallpaperMode, "we", StringComparison.OrdinalIgnoreCase)
            ? (_appearance.WallpaperSource ?? string.Empty)
            : string.Empty;

        int pages = (filtered.Count + WallpaperPageSize - 1) / WallpaperPageSize;
        _wePage = Math.Clamp(_wePage, 0, pages - 1);
        AddWallpaperPagination(pages, filtered.Count, rounded);
        int first = _wePage * WallpaperPageSize;
        int end = Math.Min(first + WallpaperPageSize, filtered.Count);
        int firstCard = _wePageButtons.Count;
        for (int i = first; i < end; i += columns)
        {
            var rowGrid = new Grid { ColumnSpacing = 8 };
            for (int c = 0; c < columns; c++)
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (int c = 0; c < columns && i + c < end; c++)
            {
                WallpaperEngineItem item = filtered[i + c];
                bool selected = activeWeDir.Length > 0 &&
                    string.Equals(activeWeDir, item.ProjectDir, StringComparison.OrdinalIgnoreCase);
                Button card = BuildWallpaperTile(item, selected, rounded, renderVersion);
                _wePageButtons.Add(card);
                Grid.SetColumn(card, c);
                rowGrid.Children.Add(card);
            }

            WallpaperGalleryPanel.Children.Add(rowGrid);
        }

        LauncherCornerStyle.Sweep(WallpaperGalleryPanel, rounded);
        Button? target = focusFirst ? _wePageButtons[firstCard] : _wePageButtons.FirstOrDefault(b =>
            b.IsEnabled && priorFocus is not null && AutomationProperties.GetAutomationId(b) == priorFocus);
        if (target is not null)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (renderVersion != _wallpaperGalleryRenderVersion || !IsWallpaperGalleryOpen)
                    return;
                target.Focus(FocusState.Programmatic);
                if (focusFirst)
                    WallpaperWeToolbar.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = !_reduceMotion });
            });
    }

    private Button BuildWallpaperTile(WallpaperEngineItem item, bool selected, bool rounded, int renderVersion)
    {
        var surfaceBrush = (Brush)Resources["SurfaceBrush"];
        var lineBrush = (Brush)Resources["LineBrush"];
        var accentBrush = (Brush)Resources["AccentBrush"];
        var accentSoftBrush = (Brush)Resources["AccentSoftBrush"];
        var onAccentSoftBrush = (Brush)Resources["OnAccentSoftBrush"];
        var textBrush = (Brush)Resources["TextBrush"];

        var thumbContainer = new Grid
        {
            Height = 88,
            CornerRadius = new CornerRadius(rounded ? 6 : 0),
            Background = surfaceBrush,
        };

        thumbContainer.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width > 0)
                thumbContainer.Height = Math.Round(args.NewSize.Width * 9 / 16);
        };

        var placeholderIcon = new FontIcon
        {
            Glyph = item.Kind == WallpaperMediaKind.Video ? "\uE714" : "\uE91B",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 22,
            Foreground = (Brush)Resources["MutedBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        thumbContainer.Children.Add(placeholderIcon);

        // Use a clipped Border with ImageBrush (UniformToFill + Center) so square/portrait thumbnails
        // always center cleanly inside the 16:9 card instead of overflowing top-left.
        var thumbFill = new Border
        {
            CornerRadius = new CornerRadius(rounded ? 6 : 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        thumbContainer.Children.Add(thumbFill);

        if (item.PreviewPath.Length > 0)
            _ = LoadWallpaperThumbnailAsync(item.PreviewPath, thumbFill, placeholderIcon, renderVersion);

        // Top badges (kind + desktop current indicator)
        var badgeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(5, 5, 5, 0),
        };
        badgeRow.Children.Add(CreateTileBadge(WallpaperKindLabel(item.Kind switch
        {
            WallpaperMediaKind.Video => "video",
            WallpaperMediaKind.Web => "web",
            WallpaperMediaKind.Image => "image",
            _ => "scene",
        }), Color.FromArgb(205, 16, 18, 26), Colors.White, rounded));

        if (item.IsDesktopCurrent)
        {
            Color desktopBg = (Resources["AccentBrush"] as SolidColorBrush)?.Color ?? Color.FromArgb(255, 214, 43, 108);
            badgeRow.Children.Add(CreateTileBadge(_text("wallpaperDesktopBadge"), desktopBg, Colors.White, rounded));
        }
        thumbContainer.Children.Add(badgeRow);

        if (selected)
        {
            var checkBadge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Padding = new Thickness(5, 2, 5, 2),
                CornerRadius = new CornerRadius(rounded ? 4 : 0),
                Background = accentBrush,
                Child = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 12,
                    Foreground = Brush(Colors.White),
                },
            };
            thumbContainer.Children.Add(checkBadge);
        }

        var titleText = new TextBlock
        {
            Text = item.Title,
            FontSize = 12,
            FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = selected ? onAccentSoftBrush : textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Margin = new Thickness(2, 5, 2, 0),
        };

        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(thumbContainer);
        stack.Children.Add(titleText);

        var button = new Button
        {
            Content = stack,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(5),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(rounded ? 6 : 0),
            Background = selected ? accentSoftBrush : surfaceBrush,
            BorderBrush = selected ? accentBrush : lineBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
        };
        AutomationProperties.SetName(button, item.Title);
        AutomationProperties.SetAutomationId(button, "WallpaperTile_" + item.Id);
        ToolTipService.SetToolTip(button, item.Title);
        button.Click += (_, _) =>
        {
            if (IsWallpaperGalleryOpen && renderVersion == _wallpaperGalleryRenderVersion)
                SelectWallpaperEngineItem(item);
        };
        if (!_reduceMotion)
            LauncherButtonMotion.AttachFade(button);
        return button;
    }

    private static Border CreateTileBadge(string text, Color bg, Color fg, bool rounded) => new()
    {
        Padding = new Thickness(5, 1, 5, 2),
        CornerRadius = new CornerRadius(rounded ? 4 : 0),
        Background = new SolidColorBrush(bg),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(fg),
        },
    };

    private async Task LoadWallpaperThumbnailAsync(string path, Border target, FontIcon placeholder, int renderVersion)
    {
        if (_wePageLoad is null)
            return;
        var cancellation = _wePageLoad.Token;
        if (_weThumbCache.TryGetValue(path, out BitmapImage? cached))
        {
            Show(cached);
            return;
        }

        try
        {
            await _weThumbnailSlots.WaitAsync(cancellation);
            try
            {
                byte[] bytes = await Task.Run(async () =>
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length <= 0 || info.Length > 16L * 1024 * 1024)
                        return Array.Empty<byte>();
                    return await File.ReadAllBytesAsync(path, cancellation);
                }, cancellation);
                if (renderVersion != _wallpaperGalleryRenderVersion || !IsWallpaperGalleryOpen || bytes.Length == 0)
                    return;

                using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = 260 };
                await bitmap.SetSourceAsync(stream);
                if (renderVersion != _wallpaperGalleryRenderVersion || !IsWallpaperGalleryOpen)
                    return;
                if (_weThumbCache.TryAdd(path, bitmap))
                {
                    _weThumbOrder.Enqueue(path);
                    if (_weThumbOrder.Count > WallpaperPageSize * 2)
                        _weThumbCache.Remove(_weThumbOrder.Dequeue());
                }
                Show(bitmap);
            }
            finally
            {
                _weThumbnailSlots.Release();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or ArgumentException or OperationCanceledException)
        {
            // Keep the placeholder on unreadable images. A later visit can retry.
        }

        void Show(BitmapImage bitmap)
        {
            target.Background = new ImageBrush
            {
                ImageSource = bitmap,
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
            placeholder.Visibility = Visibility.Collapsed;
        }
    }

    private void SelectWallpaperEngineItem(WallpaperEngineItem item)
    {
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
        RenderWallpaperGallery();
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

    private void WallpaperAccentComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_wallpaperControlsReady || !_appearanceReady || !BackgroundDialogOpen || _backgroundSource != BackgroundSource.Custom ||
            !_appearance.CanCustomizeBackgroundAccent ||
            WallpaperAccentComboBox.SelectedValue is not string id)
            return;
        string? accent = id.Length == 0 ? null : id;
        if (accent == _appearance.EffectiveLauncherAccentId)
            return;
        Commit(_appearance with { AccentMode = accent is null ? "wallpaper" : "custom", LauncherAccentId = accent });
    }

    private void WallpaperClearButton_Click(object sender, RoutedEventArgs args)
    {
        if (_appearance.WallpaperMode == "custom")
            LauncherWallpaperStore.ClearCustomFiles();
        Commit(_appearance with
        {
            WallpaperMode = "none",
            WallpaperSource = null,
            WallpaperKind = null,
            WallpaperTitle = null,
        });
        SetWallpaperStatus(string.Empty);
        if (_weLibrary.Count > 0)
            RenderWallpaperGallery();
    }

    private void WallpaperFilterButton_Click(object sender, RoutedEventArgs args)
    {
        if (IsWallpaperGalleryOpen && sender is Button { Tag: string tag } && tag != _weFilter)
        {
            _weSearchTimer?.Stop();
            _wePage = 0;
            _weFilter = tag;
            UpdateWallpaperFilterVisuals();
            RenderWallpaperGallery();
        }
    }

    private void WallpaperSearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        _weSearchQuery = WallpaperSearchBox.Text ?? string.Empty;
        _wePage = 0;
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

    private void WallpaperGalleryScroller_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (IsWallpaperGalleryOpen && _weLibrary.Count > 0 && args.NewSize.Width > 0 && _weColumns != WallpaperGalleryColumns())
            RenderWallpaperGallery();
    }
}
