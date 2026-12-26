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
    private readonly Dictionary<string, BitmapImage?> _weThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _wallpaperControlsReady;
    private const int WallpaperPageSize = 6;
    private int _wePage;
    private int _wePageCount;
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

        ThemeColorLabel.Text = _text("customBackground");
        AutomationProperties.SetLabeledBy(ThemeColorComboBox, ThemeColorLabel);
        WallpaperHeading.Text = _text("wallpaperHeading");
        WallpaperDescription.Text = _text("wallpaperDescription");
        WallpaperImportButton.Content = _text("wallpaperImport");
        WallpaperScanButton.Content = _text(_weScannedOnce ? "wallpaperRescan" : "wallpaperScanWe");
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
        WallpaperPreviousButton.Content = _text("backgroundPrevious");
        WallpaperNextButton.Content = _text("backgroundNext");
        AutomationProperties.SetName(WallpaperPreviousButton, _text("backgroundPrevious"));
        AutomationProperties.SetName(WallpaperNextButton, _text("backgroundNext"));

        AutomationProperties.SetName(WallpaperImportButton, _text("wallpaperImport"));
        AutomationProperties.SetName(WallpaperScanButton, _text(_weScannedOnce ? "wallpaperRescan" : "wallpaperScanWe"));
        AutomationProperties.SetName(WallpaperClearButton, _text("wallpaperClear"));
        AutomationProperties.SetLabeledBy(WallpaperDimSlider, WallpaperDimLabel);
        AutomationProperties.SetLabeledBy(WallpaperFitComboBox, WallpaperFitLabel);
        AutomationProperties.SetLabeledBy(WallpaperFpsComboBox, WallpaperFpsLabel);
        AutomationProperties.SetName(WallpaperSearchBox, _text("wallpaperSearchPlaceholder"));
        UpdateWallpaperControls();
        if (IsWallpaperLibraryVisible)
            UpdateWallpaperLibraryView();
    }

    private LauncherPreferenceOption[] WallpaperAccentOptions() =>
        [new LauncherPreferenceOption(string.Empty, _text("themeColorFollowWallpaper")),
            .. LauncherPalette.AccentPresetIds.Where(id => id != LauncherPalette.RepositoryAccentId)
                .Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id))))];

    private void ThemeColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_wallpaperControlsReady || _appearance.WallpaperMode != "custom" ||
            ThemeColorComboBox.SelectedValue is not string id)
            return;
        if (id.Length == 0)
            Commit(_appearance with { AccentMode = "wallpaper", LauncherAccentId = null });
        else if (id != LauncherPalette.RepositoryAccentId && LauncherPalette.IsValidAccentPreset(id))
            Commit(_appearance with { AccentMode = "custom", LauncherAccentId = id });
    }

    private void UpdateWallpaperControls()
    {
        if (WallpaperHeading is null)
            return;

        _wallpaperControlsReady = false;
        try
        {
            bool hasWp = _appearance.HasWallpaper;
            CustomBackgroundPanel.Visibility = _appearance.WallpaperMode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            var options = WallpaperAccentOptions();
            string selected = _appearance.AccentMode == "custom" && _appearance.LauncherAccentId is string preset &&
                options.Any(option => option.Id == preset) ? preset : string.Empty;
            SyncComboBoxOptions(ThemeColorComboBox, options, selected);
            WallpaperClearButton.IsEnabled = hasWp;
            WallpaperClearButton.Visibility = hasWp ? Visibility.Visible : Visibility.Collapsed;
            WallpaperAdjustPanel.Visibility = hasWp ? Visibility.Visible : Visibility.Collapsed;

            if (hasWp)
            {
                string kindBadge = WallpaperKindLabel(_appearance.WallpaperKind);
                string title = !string.IsNullOrWhiteSpace(_appearance.WallpaperTitle)
                    ? _appearance.WallpaperTitle!
                    : Path.GetFileName(_appearance.WallpaperSource ?? string.Empty);
                WallpaperActiveText.Text = string.Format(
                    CultureInfo.CurrentCulture,
                    _text("wallpaperActiveFormat"),
                    title,
                    kindBadge);
                WallpaperActiveBanner.Visibility = Visibility.Visible;
            }
            else
            {
                WallpaperActiveBanner.Visibility = Visibility.Collapsed;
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

            UpdateWallpaperFilterVisuals();
        }
        finally
        {
            _wallpaperControlsReady = true;
        }
        RefreshBackgroundSummary();
    }

    internal void EnterWallpaperLibrary()
    {
        if (!IsWallpaperLibraryVisible) return;
        if (_weScannedOnce || _weScanning)
            UpdateWallpaperLibraryView();
        else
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
        if (_weLibrary.Count > 0)
            RenderWallpaperGallery();
    }

    private async Task ScanWallpaperEngineAsync(bool force)
    {
        if (!IsWallpaperLibraryVisible || _weScanning || (!force && _weScannedOnce))
            return;

        _weScanning = true;
        bool failed = false;
        try
        {
            WallpaperScanButton.IsEnabled = false;
            WallpaperScanProgress.Visibility = Visibility.Visible;
            SetWallpaperStatus(_text("wallpaperScanning"));
            var (info, items) = await Task.Run(() => LauncherWallpaperEngine.ScanLibrary(force));
            // Cache results even if the user has already switched source or left the page.
            _weScannedOnce = true;
            _weDetected = info.Installed;
            _weLibrary.Clear();
            _weLibrary.AddRange(items);
            if (force)
                _weThumbCache.Clear();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            failed = true;
            LauncherLog.Write("wallpaper", $"扫描本机壁纸失败：{error.Message}");
        }
        finally
        {
            _weScanning = false;
        }

        if (!IsWallpaperLibraryVisible) return;
        UpdateWallpaperLibraryView(failed);
    }

    private void UpdateWallpaperLibraryView(bool failed = false)
    {
        if (!IsWallpaperLibraryVisible) return;
        WallpaperScanButton.IsEnabled = !_weScanning;
        WallpaperScanProgress.Visibility = _weScanning ? Visibility.Visible : Visibility.Collapsed;
        string label = _text(_weScannedOnce ? "wallpaperRescan" : "wallpaperScanWe");
        WallpaperScanButton.Content = label;
        AutomationProperties.SetName(WallpaperScanButton, label);
        bool hasItems = _weLibrary.Count > 0;
        var visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        bool toolbarChanged = WallpaperWeToolbar.Visibility != visibility;
        WallpaperWeToolbar.Visibility = WallpaperGalleryScroller.Visibility = visibility;
        SetWallpaperStatus(failed ? _text("wallpaperScanFailed")
            : _weScanning ? _text("wallpaperScanning")
            : hasItems ? string.Format(CultureInfo.CurrentCulture, _text("wallpaperWeFoundFormat"), _weLibrary.Count)
            : _weScannedOnce ? _text(_weDetected ? "wallpaperWeEmpty" : "wallpaperWeNotFound") : string.Empty,
            error: failed);
        RenderWallpaperGallery();
        if (toolbarChanged) InvalidateSettingIndex();
    }

    private void WallpaperPreviousButton_Click(object sender, RoutedEventArgs args) => ChangeWallpaperPage(-1);

    private void WallpaperNextButton_Click(object sender, RoutedEventArgs args) => ChangeWallpaperPage(1);

    private void ChangeWallpaperPage(int delta)
    {
        int page = _wePage + delta;
        if (!IsWallpaperLibraryVisible || page < 0 || page >= _wePageCount) return;
        _wePage = page;
        RenderWallpaperGallery();
        if (WallpaperGalleryPanel.Children.OfType<Grid>().FirstOrDefault() is { } row &&
            row.Children.OfType<Button>().FirstOrDefault() is { } first)
            FocusControl(first);
    }

    private void RenderWallpaperGallery()
    {
        if (!IsWallpaperLibraryVisible || WallpaperGalleryPanel is null)
            return;

        int renderVersion = ++_wallpaperGalleryRenderVersion;
        WallpaperGalleryPanel.Children.Clear();

        string query = _weSearchQuery.Trim();
        var filtered = _weLibrary.Where(item =>
        {
            bool kindOk = _weFilter switch
            {
                "scene" => item.Kind == WallpaperMediaKind.Scene,
                "video" => item.Kind == WallpaperMediaKind.Video,
                "web" => item.Kind == WallpaperMediaKind.Web,
                _ => true,
            };
            if (!kindOk)
                return false;
            if (query.Length == 0)
                return true;
            return item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        _wePageCount = (filtered.Count + WallpaperPageSize - 1) / WallpaperPageSize;
        _wePage = Math.Clamp(_wePage, 0, Math.Max(0, _wePageCount - 1));
        WallpaperPager.Visibility = _wePageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        WallpaperPreviousButton.IsEnabled = _wePage > 0;
        WallpaperNextButton.IsEnabled = _wePage + 1 < _wePageCount;
        WallpaperPageText.Text = _wePageCount == 0 ? string.Empty :
            string.Format(CultureInfo.CurrentCulture, _text("backgroundPageFormat"), _wePage + 1, _wePageCount);

        if (_weLibrary.Count == 0) return;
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

        int columns = WallpaperGalleryColumns(WallpaperGalleryScroller.ActualWidth);
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        string activeWeDir = string.Equals(_appearance.WallpaperMode, "we", StringComparison.OrdinalIgnoreCase)
            ? (_appearance.WallpaperSource ?? string.Empty)
            : string.Empty;

        int start = _wePage * WallpaperPageSize;
        int end = Math.Min(start + WallpaperPageSize, filtered.Count);
        for (int i = start; i < end; i += columns)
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
                Grid.SetColumn(card, c);
                rowGrid.Children.Add(card);
            }

            WallpaperGalleryPanel.Children.Add(rowGrid);
        }

        LauncherCornerStyle.Sweep(WallpaperGalleryPanel, rounded);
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
                    FontSize = 10,
                    Foreground = Brush(Colors.White),
                },
            };
            thumbContainer.Children.Add(checkBadge);
        }

        var titleText = new TextBlock
        {
            Text = item.Title,
            FontSize = 11.5,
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
            CornerRadius = new CornerRadius(rounded ? 8 : 0),
            Background = selected ? accentSoftBrush : surfaceBrush,
            BorderBrush = selected ? accentBrush : lineBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
        };
        AutomationProperties.SetName(button, item.Title);
        AutomationProperties.SetAutomationId(button, "WallpaperTile_" + item.Id);
        ToolTipService.SetToolTip(button, item.Title);
        button.Click += (_, _) =>
        {
            if (IsWallpaperLibraryVisible && renderVersion == _wallpaperGalleryRenderVersion)
                SelectWallpaperEngineItem(item);
        };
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
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(fg),
        },
    };

    private async Task LoadWallpaperThumbnailAsync(string path, Border target, FontIcon placeholder, int renderVersion)
    {
        if (_weThumbCache.TryGetValue(path, out BitmapImage? cached))
        {
            if (cached is not null)
            {
                target.Background = new ImageBrush
                {
                    ImageSource = cached,
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                };
                placeholder.Visibility = Visibility.Collapsed;
            }
            return;
        }

        try
        {
            byte[] bytes = await Task.Run(() =>
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > 16L * 1024 * 1024)
                    return Array.Empty<byte>();
                return File.ReadAllBytes(path);
            });
            if (!IsWallpaperLibraryVisible || renderVersion != _wallpaperGalleryRenderVersion || bytes.Length == 0)
                return;

            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var bitmap = new BitmapImage { DecodePixelWidth = 260 };
            await bitmap.SetSourceAsync(stream);
            if (!IsWallpaperLibraryVisible || renderVersion != _wallpaperGalleryRenderVersion)
                return;
            _weThumbCache[path] = bitmap;

            target.Background = new ImageBrush
            {
                ImageSource = bitmap,
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            if (IsWallpaperLibraryVisible && renderVersion == _wallpaperGalleryRenderVersion)
                _weThumbCache[path] = null;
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
            AccentMode = "wallpaper",
            LauncherAccentId = null,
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
    }

    private void WallpaperImportButton_Click(object sender, RoutedEventArgs args)
    {
        WallpaperImportRequested?.Invoke(this, EventArgs.Empty);
    }

    private void WallpaperScanButton_Click(object sender, RoutedEventArgs args)
    {
        _ = ScanWallpaperEngineAsync(force: true);
    }

    private void WallpaperClearButton_Click(object sender, RoutedEventArgs args)
    {
        Commit(_appearance with
        {
            WallpaperMode = "none",
            AccentMode = "wallpaper",
            LauncherAccentId = null,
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
        if (sender is Button { Tag: string tag } && tag != _weFilter)
        {
            _weFilter = tag;
            _wePage = 0;
            UpdateWallpaperFilterVisuals();
            RenderWallpaperGallery();
        }
    }

    private void WallpaperSearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        _weSearchQuery = WallpaperSearchBox.Text ?? string.Empty;
        _wePage = 0;
        if (_weLibrary.Count > 0)
            RenderWallpaperGallery();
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

    private static int WallpaperGalleryColumns(double width) => width >= 576 ? 3 : 2;

    private void WallpaperGalleryScroller_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (IsWallpaperLibraryVisible && _weLibrary.Count > 0 &&
            WallpaperGalleryColumns(args.NewSize.Width) != WallpaperGalleryColumns(args.PreviousSize.Width))
            RenderWallpaperGallery();
    }
}
