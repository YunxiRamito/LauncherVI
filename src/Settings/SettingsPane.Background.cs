using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private enum BackgroundSource { Launcher, Engine, Custom }
    private bool _backgroundPageOpen;
    private bool _syncingSources;
    private BackgroundSource _backgroundSource;
    private double _personalizationOffset;
    private string? _previewKey;
    private int _previewVersion;

    private BackgroundSource ActiveBackgroundSource => _appearance.HasWallpaper
        ? _appearance.WallpaperMode switch
        {
            "we" => BackgroundSource.Engine,
            "custom" => BackgroundSource.Custom,
            _ => BackgroundSource.Launcher
        }
        : BackgroundSource.Launcher;

    private void ApplyBackgroundLabels()
    {
        LauncherSource.Text = _text("backgroundSourceLauncher");
        EngineSource.Text = _text("backgroundSourceEngine");
        CustomSource.Text = _text("backgroundSourceCustom");
        SetItemText(CompactBackgroundSources, ["backgroundSourceLauncher", "backgroundSourceEngine", "backgroundSourceCustom"]);
        AutomationProperties.SetName(BackgroundSources, _text("backgroundSourceLabel"));
        AutomationProperties.SetName(CompactBackgroundSources, _text("backgroundSourceLabel"));
    }

    private void BackgroundEntry_Click(object sender, RoutedEventArgs args)
    {
        if (_backgroundPageOpen || _isClosing || !_isOpen) return;
        EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        _personalizationOffset = PersonalizationScrollViewer.VerticalOffset;
        _backgroundPageOpen = true;
        PersonalizationScrollViewer.Visibility = Visibility.Collapsed;
        BackgroundScrollViewer.Visibility = Visibility.Visible;
        CategoryHeading.Text = _text("backgroundPageTitle");
        ShowBackgroundSource(ActiveBackgroundSource);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_backgroundPageOpen || _isClosing) return;
            FocusBackgroundSource();
        });
    }

    private void FocusBackgroundSource()
    {
        if (BackgroundSources.Visibility == Visibility.Visible)
            BackgroundSources.SelectedItem?.Focus(FocusState.Keyboard);
        else
            CompactBackgroundSources.Focus(FocusState.Keyboard);
    }

    private bool CloseBackgroundPage(bool restoreFocus)
    {
        if (!_backgroundPageOpen) return false;
        _backgroundPageOpen = false;
        _previewKey = null;
        ++_previewVersion;
        CurrentWallpaperPreview.Source = null;
        CurrentWallpaperPreview.Visibility = Visibility.Collapsed;
        LeaveWallpaperGallery();
        BackgroundScrollViewer.Visibility = Visibility.Collapsed;
        PersonalizationScrollViewer.Visibility = Visibility.Visible;
        if (_selectedIndex == Array.IndexOf(_categories, PersonalizationButton))
            CategoryHeading.Text = _text("personalization");
        if (restoreFocus)
        {
            AnimateAppearanceCards();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || !_isOpen || _backgroundPageOpen || PersonalizationScrollViewer.Visibility != Visibility.Visible) return;
                PersonalizationScrollViewer.ChangeView(null, _personalizationOffset, null, true);
                BackgroundEntry.Focus(FocusState.Keyboard);
            });
        }
        return true;
    }

    private void WallpaperContent_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool compact = args.NewSize.Width < 430;
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        bool moveFocus = compact ? IsWithin(focused, BackgroundSources) : ReferenceEquals(focused, CompactBackgroundSources);
        BackgroundSources.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactBackgroundSources.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (moveFocus && _backgroundPageOpen) FocusBackgroundSource();
    }

    private void BackgroundSources_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_backgroundPageOpen || _syncingSources || sender.SelectedItem is null) return;
        var source = sender.SelectedItem == EngineSource ? BackgroundSource.Engine
            : sender.SelectedItem == CustomSource ? BackgroundSource.Custom : BackgroundSource.Launcher;
        if (source != _backgroundSource) ShowBackgroundSource(source);
    }

    private void CompactBackgroundSources_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_backgroundPageOpen || _syncingSources || CompactBackgroundSources.SelectedIndex < 0) return;
        var source = (BackgroundSource)CompactBackgroundSources.SelectedIndex;
        if (source != _backgroundSource) ShowBackgroundSource(source);
    }

    // Browsing a source never changes the active wallpaper or removes an import.
    private void ShowBackgroundSource(BackgroundSource source)
    {
        _backgroundSource = source;
        _syncingSources = true;
        try
        {
            BackgroundSources.SelectedItem = source switch
            {
                BackgroundSource.Engine => EngineSource,
                BackgroundSource.Custom => CustomSource,
                _ => LauncherSource
            };
            CompactBackgroundSources.SelectedIndex = (int)source;
        }
        finally { _syncingSources = false; }
        SetWallpaperStatus(string.Empty);
        RefreshWallpaperGalleryVisibility();
        BackgroundScrollViewer.ChangeView(null, 0, null, true);
        if (!_reduceMotion)
        {
            var translation = new TranslateTransform { Y = 5 };
            WallpaperContent.RenderTransform = translation;
            CreateContentEntrance(WallpaperContent, translation, 140, 180).Begin();
        }
    }

    private void UpdateBackgroundPage()
    {
        string material = _text(_appearance.EffectiveMaterial switch
        {
            AppearanceMaterial.Mica => "appearanceMica",
            AppearanceMaterial.MicaAlt => "appearanceMicaAlt",
            AppearanceMaterial.AcrylicThin => "appearanceAcrylicThin",
            AppearanceMaterial.AcrylicBase => "appearanceAcrylicBase",
            _ => "appearanceSolid"
        });
        var active = ActiveBackgroundSource;
        string label = active == BackgroundSource.Launcher ? material
            : !string.IsNullOrWhiteSpace(_appearance.WallpaperTitle) ? _appearance.WallpaperTitle
            : System.IO.Path.GetFileName(_appearance.WallpaperSource) ?? string.Empty;
        string summary = string.Format(_text(active switch
        {
            BackgroundSource.Engine => "backgroundEngineSummary",
            BackgroundSource.Custom => "backgroundCustomSummary",
            _ => "backgroundLauncherSummary"
        }), label);
        BackgroundSummary.Text = summary;
        AutomationProperties.SetName(BackgroundEntry, $"{_text("wallpaperHeading")} · {summary}");
        if (!_backgroundPageOpen) return;
        CategoryHeading.Text = _text("backgroundPageTitle");
        string? key = _appearance.HasWallpaper ? $"{_appearance.WallpaperMode}|{_appearance.WallpaperSource}" : null;
        if (_previewKey != key)
        {
            _previewKey = key;
            int version = ++_previewVersion;
            CurrentWallpaperPreview.Source = null;
            CurrentWallpaperPreview.Visibility = Visibility.Collapsed;
            if (key is not null) _ = LoadCurrentWallpaperPreviewAsync(_appearance, version);
        }
        CurrentBackgroundText.Text = $"{_text("backgroundCurrentLabel")} · {summary}";
        WallpaperDescription.Text = _text(_backgroundSource switch
        {
            BackgroundSource.Engine => "backgroundEngineDescription",
            BackgroundSource.Custom => "backgroundCustomDescription",
            _ => "backgroundLauncherDescription"
        });
        LauncherWallpaperPanel.Visibility = _backgroundSource == BackgroundSource.Launcher ? Visibility.Visible : Visibility.Collapsed;
        WallpaperImportButton.Visibility = _backgroundSource == BackgroundSource.Custom ? Visibility.Visible : Visibility.Collapsed;
        WallpaperScanButton.Visibility = IsWallpaperGalleryOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_backgroundSource == BackgroundSource.Launcher) UpdateLauncherWallpaperTiles();
    }

    // Only decode the selected project's static thumbnail. Never start a second wallpaper player.
    private async Task LoadCurrentWallpaperPreviewAsync(LauncherAppearanceSettings settings, int version)
    {
        try
        {
            string? path = await Task.Run(() => LauncherWallpaperStore.ResolveActive(settings)?.PreviewPath);
            if (version != _previewVersion || string.IsNullOrEmpty(path)) return;
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 32L * 1024 * 1024) return;
            using var stream = file.AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = 640, AutoPlay = false };
            await image.SetSourceAsync(stream);
            if (version != _previewVersion || !_backgroundPageOpen) return;
            CurrentWallpaperPreview.Source = image;
            CurrentWallpaperPreview.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            // Missing or unsupported thumbnails leave just the title and source.
        }
    }

    private void ApplyLauncherWallpaper(AppearanceMaterial material)
    {
        Commit(_appearance with
        {
            Material = material, WallpaperMode = "none", WallpaperSource = null,
            WallpaperKind = null, WallpaperTitle = null
        });
        UpdateWallpaperControls();
    }

    private Control[] AppearancePageFocusStops()
    {
        bool Visible(Control control)
        {
            if (!control.IsEnabled) return false;
            for (DependencyObject? node = control; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
                if (node == PersonalizationContent || node == WallpaperContent) break;
            }
            return true;
        }
        if (!_backgroundPageOpen)
            return _appearanceFields.Where(field => IsWithin(field, PersonalizationContent) && Visible(field)).ToArray();
        var fields = new List<Control> { BackgroundSources, CompactBackgroundSources };
        if (_backgroundSource == BackgroundSource.Launcher) fields.AddRange(LauncherWallpaperFocusStops());
        fields.AddRange([WallpaperClearButton, WallpaperImportButton, WallpaperScanButton]);
        if (WallpaperAdjustPanel.Visibility == Visibility.Visible)
            fields.AddRange([WallpaperDimSlider, WallpaperAccentComboBox, WallpaperFitComboBox, WallpaperFpsComboBox]);
        fields.AddRange(WallpaperGalleryFocusStops());
        return fields.Where(Visible).ToArray();
    }
}
