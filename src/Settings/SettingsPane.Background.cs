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
    private LauncherDialogTheme _personalizationTheme;
    private ContentDialog? _personalizationDialog;
    private Action? _afterAppearanceDialog;
    private bool BackgroundDialogOpen => _personalizationDialog is not null && WallpaperContent.Parent != AppearanceDialogParts;
    private bool _syncingSources;
    private BackgroundSource _backgroundSource;
    private string? _previewKey;
    private int _previewVersion;

    private AppearanceMaterial? ActiveLauncherMaterial =>
        _appearance.WallpaperMode == "material" ? _appearance.Material : null;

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
        // This SelectorBar moves into a ContentDialog popup. Keep the native
        // selection animation, but resolve its fill locally from the live palette.
        var themes = BackgroundSources.Resources.ThemeDictionaries;
        if (!themes.ContainsKey("Default"))
        {
            themes["Default"] = new ResourceDictionary { ["SelectorBarItemPillFill"] = Resources["AccentStrongBrush"] };
            // LauncherPalette maps Accent to the system highlight in contrast themes.
            themes["HighContrast"] = new ResourceDictionary { ["SelectorBarItemPillFill"] = Resources["AccentBrush"] };
        }

        LauncherSource.Text = _text("skinSourceLauncher");
        EngineSource.Text = _text("skinSourceEngine");
        CustomSource.Text = _text("backgroundSourceCustom");
        SetItemText(CompactBackgroundSources, ["skinSourceLauncher", "skinSourceEngine", "backgroundSourceCustom"]);
        AutomationProperties.SetName(BackgroundSources, _text("skinSourceLabel"));
        AutomationProperties.SetName(CompactBackgroundSources, _text("skinSourceLabel"));
    }

    private async void BackgroundSummaryButton_Click(object sender, RoutedEventArgs args) =>
        await ShowAppearanceDialogAsync(BackgroundSummaryButton, WallpaperContent, BackgroundSummaryLabel.Text);

    private async void AnimationSummaryButton_Click(object sender, RoutedEventArgs args) =>
        await ShowAppearanceDialogAsync(AnimationSummaryButton, AnimationContent, AnimationSummaryLabel.Text);

    private async Task ShowAppearanceDialogAsync(Button entry, StackPanel panel, string title,
        BackgroundSource? source = null, FrameworkElement? target = null, string? tileKey = null)
    {
        if (_personalizationDialog is not null || _isClosing || !_isOpen || XamlRoot is not { } root) return;
        bool background = panel == WallpaperContent;
        var host = new Border();
        host.Background = (Brush)Resources["TransparentBrush"];
        var dialog = LauncherDialog.Create(root, _personalizationTheme, title, host,
            closeButtonText: _text("close"), defaultButton: ContentDialogButton.None, useNativeTitle: true);
        // Fit the whole dialog, including its title and footer. Keep native text and pointer targets
        // at the user's scale and let the ContentDialog scroll its body as the available height changes.
        const double aspect = 16d / 10;
        double maxWidth = background ? 880 : 760;
        double maxGridWidth = LauncherWallpaperTiles.MaxWidth;
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        FrameworkElement? frame = null;
        ScrollViewer? bodyScroll = null;

        bool ScrollBody(int delta)
        {
            if (bodyScroll is not { ScrollableHeight: > 0 } scroll || delta == 0) return false;
            double offset = Math.Clamp(scroll.VerticalOffset - delta * (48d / 120),
                0, scroll.ScrollableHeight);
            return offset != scroll.VerticalOffset && scroll.ChangeView(null, offset, null, disableAnimation: true);
        }

        void ScrollBackground(object sender, PointerRoutedEventArgs args)
        {
            // Handle the wheel before the native dialog scroller, including gaps between tiles.
            // Leave keyboard, touch and horizontal scrolling to WinUI.
            var pointer = args.GetCurrentPoint(host).Properties;
            if (!pointer.IsHorizontalMouseWheel && ScrollBody(pointer.MouseWheelDelta))
                args.Handled = true;
        }

        void SizeForm(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            var size = sender.Size;
            if (size.Width <= 0 || size.Height <= 0) return;
            bool thumbnail = background && InstalledThemePreview.Visibility == Visibility.Visible;
            double width = thumbnail
                ? Math.Clamp(Math.Min(size.Width - 48, Math.Max(416, (size.Height - 316) * 16 / 9 + 52)), 320, 600)
                : Math.Clamp(Math.Min(size.Width - 48, (size.Height - 48) * aspect), 320, maxWidth);
            if (frame is null)
            {
                // Width-only fallback for a different native template.
                host.Width = width - 68;
                return;
            }
            if (frame.Width != width) frame.Width = width;
            double height = thumbnail ? double.NaN : width / aspect;
            if (!frame.Height.Equals(height)) frame.Height = height;
            if (background && !thumbnail)
            {
                // Split lost height across two rows of 16:9 previews. At the three-column
                // minimum let the native dialog scroll instead of shrinking text or controls.
                double lostPerRow = (maxWidth / aspect - height) / 2;
                LauncherWallpaperTiles.MaxWidth = Math.Max(ThreeColumnWallpaperWidth,
                    maxGridWidth - 3 * lostPerRow * 16 / 9);
            }
        }

        void AttachFrame(object sender, RoutedEventArgs args)
        {
            // ContentDialog itself spans the smoke layer. Only constrain its visible frame.
            for (var node = VisualTreeHelper.GetParent(host); node is not null; node = VisualTreeHelper.GetParent(node))
            {
                // WinUI leaves this presenter disabled when the fixed frame is below its normal max height.
                if (node is ScrollViewer scroll && bodyScroll is null)
                {
                    bodyScroll = scroll;
                    scroll.VerticalScrollMode = ScrollMode.Enabled;
                    scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }
                if (node is not Border { Name: "BackgroundElement" } border) continue;
                frame = border;
                host.ClearValue(FrameworkElement.WidthProperty);
                SizeForm(root, null);
                break;
            }
        }

        SizeForm(root, null);
        host.Loaded += AttachFrame;
        host.PointerWheelChanged += ScrollBackground;
        root.Changed += SizeForm;
        if (background) _resizeThemeDialog = () => SizeForm(root, null);
        AutomationProperties.SetAutomationId(dialog, background ? "BackgroundDialog" : "AnimationDialog");
        _personalizationDialog = dialog;
        Action? next = null;
        try
        {
            // Keep one instance of the settings controls. The dialog owns scrolling and keyboard navigation.
            AppearanceDialogParts.Children.Remove(panel);
            host.Child = panel;
            if (background)
            {
                ShowBackgroundSource(source ?? ActiveBackgroundSource);
                if (target is not null && SettingElements(ActiveWallpaperRow).Contains(target))
                    ActiveWallpaperRow.IsExpanded = true;
            }
            else UpdateThemePackControls();
            dialog.Opened += (_, _) =>
            {
                panel.UpdateLayout();
                // The recycled SelectorBar can retain its previous ItemsView selection while
                // detached. Reapply it once after attachment, without reloading the gallery.
                if (background) SyncBackgroundSourceSelection(_backgroundSource, reattached: true);
                if (tileKey is not null)
                    target = _launcherWallpaperTiles.FirstOrDefault(t => (t.Material?.ToString() ?? "City") == tileKey)?.Button;
                if (target is Control { IsEnabled: true, IsTabStop: true } field && IsAppearanceStop(field) &&
                    IsWithin(field, panel))
                    FocusControl(field);
                else if (background)
                    FocusBackgroundSource();
                else if (IntroMotionComboBox.IsEnabled)
                    FocusControl(IntroMotionComboBox);
            };
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "settings") is not null)
                next = _afterAppearanceDialog;
        }
        finally
        {
            root.Changed -= SizeForm;
            host.Loaded -= AttachFrame;
            if (background) _closeAccentEditor();
            host.PointerWheelChanged -= ScrollBackground;
            _personalizationDialog = null;
            _afterAppearanceDialog = null;
            if (background)
            {
                _resizeThemeDialog = null;
                ShowInstalledThemePreview(null);
                LauncherWallpaperTiles.MaxWidth = maxGridWidth;
                WallpaperImportGeneration++;
                _previewKey = null;
                ++_previewVersion;
                CurrentWallpaperPreview.Source = null;
                CurrentWallpaperPreview.Visibility = Visibility.Collapsed;
                LeaveWallpaperGallery();
            }
            host.Child = null;
            AppearanceDialogParts.Children.Add(panel);
            if (background) FlushPendingAppearance();
        }
        if (!_isOpen || _isClosing || PersonalizationScrollViewer.Visibility != Visibility.Visible) return;
        if (next is not null) next();
        else FocusControl(entry);
    }

    // Release the shared dialog gate before a full-window preview or navigation.
    private void AfterPersonalizationDialog(Action action)
    {
        if (_personalizationDialog is null) { action(); return; }
        if (_afterAppearanceDialog is not null) return;
        _afterAppearanceDialog = action;
        _personalizationDialog.Hide();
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
        bool compact = args.NewSize.Width < 456;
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

    private void SyncBackgroundSourceSelection(BackgroundSource source, bool reattached = false)
    {
        _syncingSources = true;
        try
        {
            if (reattached) BackgroundSources.SelectedItem = null;
            BackgroundSources.SelectedItem = source switch
            {
                BackgroundSource.Engine => EngineSource,
                BackgroundSource.Custom => CustomSource,
                _ => LauncherSource
            };
            CompactBackgroundSources.SelectedIndex = (int)source;
        }
        finally { _syncingSources = false; }
    }

    // Browsing a source never changes the active wallpaper or removes an import.
    private void ShowBackgroundSource(BackgroundSource source)
    {
        if (_backgroundSource != source) WallpaperImportGeneration++;
        _backgroundSource = source;
        ActiveWallpaperRow.IsExpanded = source == BackgroundSource.Custom;
        SyncBackgroundSourceSelection(source);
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
        string material = LauncherMaterialName(_appearance.MotionEffects == AppearanceMotionEffects.Speed
            ? AppearanceMaterial.Solid : ActiveLauncherMaterial);
        var active = ActiveBackgroundSource;
        string label = active == BackgroundSource.Launcher ? SelectedThemePack?.DisplayName ?? material
            : !string.IsNullOrWhiteSpace(_appearance.WallpaperTitle) ? _appearance.WallpaperTitle
            : System.IO.Path.GetFileName(_appearance.WallpaperSource) ?? string.Empty;
        string summary = string.Format(_text(active switch
        {
            BackgroundSource.Engine => "skinEngineSummary",
            BackgroundSource.Custom => "backgroundCustomSummary",
            _ => "skinLauncherSummary"
        }), label);
        if (active == BackgroundSource.Launcher &&
            _incompatibleThemes.FirstOrDefault(pack => pack.Id == _appearance.ActiveThemePackId) is { } blocked)
            summary = string.Format(_text("skinIncompatibleInstalled"), blocked.DisplayName, blocked.MinLauncherVersion);
        BackgroundSummaryText.Text = summary;
        AutomationProperties.SetItemStatus(BackgroundSummaryButton, string.Empty);
        AutomationProperties.SetName(BackgroundSummaryButton, $"{_text("skinTheme")}\n{summary}");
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
        LauncherThemeOptions.Visibility = launcher ? Visibility.Visible : Visibility.Collapsed;
        var skin = RememberedTheme?.Skin;
        bool ownsBackdrop = skin?.Backgrounds.ContainsKey("default") == true ||
            (_backdropIsDark ? skin?.Appearance.Dark : skin?.Appearance.Light)?.Background is not null;
        LauncherWallpaperTiles.Visibility = launcher && !ownsBackdrop ? Visibility.Visible : Visibility.Collapsed;
        ShowInstalledThemePreview(launcher && ownsBackdrop ? RememberedTheme : null);
        WallpaperImportButton.Visibility = _backgroundSource == BackgroundSource.Custom ? Visibility.Visible : Visibility.Collapsed;
        WallpaperSearchRow.Visibility = IsWallpaperGalleryOpen ? Visibility.Visible : Visibility.Collapsed;
        if (LauncherWallpaperTiles.Visibility == Visibility.Visible) UpdateLauncherWallpaperTiles();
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

    private void ApplyLauncherWallpaper(AppearanceMaterial? material)
    {
        WallpaperImportGeneration++;
        Commit(_appearance with
        {
            Material = material ?? _appearance.Material, WallpaperMode = material is null ? "none" : "material",
            WallpaperSource = null,
            WallpaperKind = null, WallpaperTitle = null
        });
        UpdateWallpaperControls();
    }
}
