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
    private LauncherDialogTheme _appearanceDialogTheme;
    private ContentDialog? _appearanceDialog;
    private Action? _afterAppearanceDialog;
    private bool BackgroundDialogOpen => _appearanceDialog is not null && WallpaperContent.Parent != AppearanceDialogParts;
    private bool _syncingSources;
    private BackgroundSource _backgroundSource;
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

    private async void BackgroundEntry_Click(object sender, RoutedEventArgs args) =>
        await ShowAppearanceDialogAsync(BackgroundEntry, WallpaperContent, WallpaperHeading.Text);

    private async void ThemePacksEntry_Click(object sender, RoutedEventArgs args) =>
        await ShowAppearanceDialogAsync(ThemePacksEntry, ThemePacksContent, ThemePacksHeading.Text);

    private async Task ShowAppearanceDialogAsync(Button entry, StackPanel panel, string title)
    {
        if (_appearanceDialog is not null || _isClosing || !_isOpen || XamlRoot is not { } root) return;
        bool background = panel == WallpaperContent;
        var host = new Border();
        var dialog = LauncherDialog.Create(root, _appearanceDialogTheme, title, host,
            closeButtonText: _text("close"), defaultButton: ContentDialogButton.None, useNativeTitle: true);
        // Keep the gallery wide even when the selection, filters or final page contain very little text.
        double maxWidth = background ? 880 : 760;
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        void SizeForm(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            double width = Math.Clamp(sender.Size.Width - 116, 180, maxWidth - 68);
            if (host.Width != width) host.Width = width;
        }
        SizeForm(root, null);
        root.Changed += SizeForm;
        AutomationProperties.SetAutomationId(dialog, background ? "BackgroundDialog" : "ThemePacksDialog");
        _appearanceDialog = dialog;
        Action? next = null;
        try
        {
            // Keep one instance of the settings controls. The dialog owns scrolling and keyboard navigation.
            AppearanceDialogParts.Children.Remove(panel);
            host.Child = panel;
            if (background) ShowBackgroundSource(ActiveBackgroundSource);
            else UpdateThemePackControls();
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "settings") is not null)
                next = _afterAppearanceDialog;
        }
        finally
        {
            root.Changed -= SizeForm;
            _appearanceDialog = null;
            _afterAppearanceDialog = null;
            if (background)
            {
                _previewKey = null;
                ++_previewVersion;
                CurrentWallpaperPreview.Source = null;
                CurrentWallpaperPreview.Visibility = Visibility.Collapsed;
                LeaveWallpaperGallery();
            }
            host.Child = null;
            AppearanceDialogParts.Children.Add(panel);
        }
        if (!_isOpen || _isClosing || PersonalizationScrollViewer.Visibility != Visibility.Visible) return;
        if (next is not null) next();
        else entry.Focus(FocusState.Programmatic);
    }

    // Release the shared dialog gate before a full-window preview or navigation.
    private void AfterAppearanceDialog(Action action)
    {
        if (_appearanceDialog is null) { action(); return; }
        if (_afterAppearanceDialog is not null) return;
        _afterAppearanceDialog = action;
        _appearanceDialog.Hide();
    }

    private void FocusBackgroundSource()
    {
        if (BackgroundSources.Visibility == Visibility.Visible)
            BackgroundSources.SelectedItem?.Focus(FocusState.Keyboard);
        else
            CompactBackgroundSources.Focus(FocusState.Keyboard);
    }

    private void WallpaperContent_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool compact = args.NewSize.Width < 430;
        bool stackPager = args.NewSize.Width < 630;
        Grid.SetColumnSpan(WallpaperFilters, stackPager ? 2 : 1);
        Grid.SetRow(WallpaperPager, stackPager ? 1 : 0);
        Grid.SetColumn(WallpaperPager, stackPager ? 0 : 1);
        Grid.SetColumnSpan(WallpaperPager, stackPager ? 2 : 1);
        WallpaperPager.Margin = new Thickness(0, stackPager ? 6 : 0, 0, 0);
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        bool moveFocus = compact ? IsWithin(focused, BackgroundSources) : ReferenceEquals(focused, CompactBackgroundSources);
        BackgroundSources.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactBackgroundSources.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (moveFocus && BackgroundDialogOpen) FocusBackgroundSource();
    }

    private void BackgroundSources_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!BackgroundDialogOpen || _syncingSources || sender.SelectedItem is null) return;
        var source = sender.SelectedItem == EngineSource ? BackgroundSource.Engine
            : sender.SelectedItem == CustomSource ? BackgroundSource.Custom : BackgroundSource.Launcher;
        if (source != _backgroundSource) ShowBackgroundSource(source);
    }

    private void CompactBackgroundSources_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!BackgroundDialogOpen || _syncingSources || CompactBackgroundSources.SelectedIndex < 0) return;
        var source = (BackgroundSource)CompactBackgroundSources.SelectedIndex;
        if (source != _backgroundSource) ShowBackgroundSource(source);
    }

    // Browsing a source never changes the active wallpaper or removes an import.
    private void ShowBackgroundSource(BackgroundSource source)
    {
        _backgroundSource = source;
        ActiveWallpaperRow.IsExpanded = source == BackgroundSource.Custom;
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
        if (!_reduceMotion)
        {
            var translation = new TranslateTransform { Y = 5 };
            WallpaperContent.RenderTransform = translation;
            CreateContentEntrance(WallpaperContent, translation, 140, 180).Begin();
        }
    }

    private void UpdateBackgroundSection()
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
        if (!BackgroundDialogOpen) return;
        string? key = _appearance.HasWallpaper && active == BackgroundSource.Custom && active == _backgroundSource ? $"{_appearance.WallpaperMode}|{_appearance.WallpaperSource}" : null;
        if (_previewKey != key)
        {
            _previewKey = key;
            int version = ++_previewVersion;
            CurrentWallpaperPreview.Source = null;
            CurrentWallpaperPreview.Visibility = Visibility.Collapsed;
            if (key is not null) _ = LoadCurrentWallpaperPreviewAsync(_appearance, version);
        }
        bool launcher = _backgroundSource == BackgroundSource.Launcher;
        WallpaperDescription.Visibility = _backgroundSource == BackgroundSource.Custom ? Visibility.Visible : Visibility.Collapsed;
        WallpaperDescription.Text = _text("backgroundCustomDescription");
        LauncherWallpaperTiles.Visibility = launcher ? Visibility.Visible : Visibility.Collapsed;
        WallpaperImportButton.Visibility = _backgroundSource == BackgroundSource.Custom ? Visibility.Visible : Visibility.Collapsed;
        WallpaperSearchRow.Visibility = IsWallpaperGalleryOpen ? Visibility.Visible : Visibility.Collapsed;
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
            if (version != _previewVersion || !BackgroundDialogOpen) return;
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

    private Control[] AppearancePageFocusStops() => _appearanceFields
        .Where(field => field.IsEnabled && field.Visibility == Visibility.Visible && IsWithin(field, PersonalizationContent))
        .ToArray();
}
