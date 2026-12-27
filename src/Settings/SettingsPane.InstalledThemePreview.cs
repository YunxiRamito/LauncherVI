using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // A reduced native shell, not a second running theme. No account or machine information
    // is copied from the real window, and opening the picker never executes package code.
    private LauncherPalette _previewPalette;
    private Action? _resizeThemeDialog;
    private (LauncherThemePack Pack, LauncherPalette Palette, AppearanceWindowStyle Style,
        string? Language, bool Active, bool HighContrast)? _installedPreview;
    private int _artworkRequest;
    internal Func<LauncherThemePack, Task<BitmapImage?>>? ThemeArtworkRequested { get; set; }

    private void ShowInstalledThemePreview(LauncherThemePack? pack)
    {
        if (pack?.Skin is not { } skin)
        {
            if (_installedPreview is null) return;
            _installedPreview = null;
            ++_artworkRequest;
            PreviewArtwork.Source = null;
            InstalledThemePreview.Visibility = Visibility.Collapsed;
            _resizeThemeDialog?.Invoke();
            return;
        }

        var active = ReferenceEquals(SelectedThemePack, pack);
        var key = (pack, _previewPalette, _appearance.WindowStyle, _launcherText?.Language, active, _highContrast);
        if (_installedPreview == key) return;
        _installedPreview = key;
        var policy = LauncherSkinPolicy.Resolve(_appearance with { WallpaperMode = "none" }, skin,
            _backdropIsDark, _highContrast, false);
        var palette = _previewPalette;
        if (!active && policy.Colors is { } colors)
            palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), policy.Dark, _highContrast,
                colors.Accent, "custom", null, colors.Background, colors.Text);

        bool rounded = policy.WindowStyle != AppearanceWindowStyle.Windows10;
        var text = new SolidColorBrush(palette.Text);
        var accent = new SolidColorBrush(palette.Accent);
        LauncherCornerStyle.Exclude(PreviewWindow);
        LauncherCornerStyle.Exclude(PreviewLaunch);
        PreviewWindow.Background = new SolidColorBrush(palette.Background);
        PreviewWindow.CornerRadius = new CornerRadius(rounded ? policy.Radius ?? 10 : 0);
        PreviewBrand.Foreground = PreviewTitle.Foreground = text;
        PreviewBrandNumber.Foreground = accent;
        PreviewLaunchText.Text = _text("launch");

        Color background = palette.Accent, foreground = palette.AccentText;
        double radius = rounded ? policy.Radius ?? 8 : 0;
        foreach (var rule in skin.ParsedStyles.Where(rule => !_highContrast && rule.Target == "home.launch" &&
            rule.State == "normal" && (rule.Mode == "any" || rule.Mode == (palette.IsDark ? "dark" : "light"))))
        {
            if (LauncherPalette.TryParseColor(rule.Background, out var fill)) background = fill;
            if (LauncherPalette.TryParseColor(rule.Foreground, out var ink)) foreground = ink;
            radius = rule.CornerRadius ?? radius;
        }
        PreviewLaunch.Background = new SolidColorBrush(background);
        PreviewLaunchText.Foreground = PreviewPlay.Foreground = new SolidColorBrush(foreground);
        PreviewLaunch.CornerRadius = new CornerRadius(Math.Min(24, radius));

        var nav = SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, "navigation.home") ?? [];
        var titles = new[] { ("home", "shellHome"), ("database", "shellLaunch"),
                             ("workshop", "workshopSection"), ("settings", "settings") };
        PreviewNavigation.Children.Clear();
        foreach (var (page, label) in SkinLayoutBounds.Order(titles, item =>
            nav.FirstOrDefault(node => node.Id == "navigation." + item.Item1 && node.Matches(960))?.Order))
        {
            var tab = new StackPanel { Spacing = 8 };
            tab.Children.Add(new TextBlock { Text = _text(label), FontSize = 17, Foreground = page == "home" ? accent : text });
            if (page == "home")
            {
                var mark = new Border { Width = 26, Height = 3, Background = accent };
                LauncherCornerStyle.Apply(mark, Border.CornerRadiusProperty, new CornerRadius(1.5), rounded);
                tab.Children.Add(mark);
            }
            PreviewNavigation.Children.Add(tab);
        }

        AutomationProperties.SetName(InstalledThemePreview, string.Format(_text("skinInstalledPreview"), pack.DisplayName));
        PreviewArtwork.Source = null;
        InstalledThemePreview.Visibility = Visibility.Visible;
        _resizeThemeDialog?.Invoke();
        if (!_reduceMotion && !_highContrast && InstalledThemePreview.IsLoaded)
        {
            var offset = new TranslateTransform();
            InstalledThemePreview.RenderTransform = offset;
            CreateContentEntrance(InstalledThemePreview, offset, 130, 180).Begin();
        }
        RefreshInstalledThemeArtwork();
    }

    internal void RefreshInstalledThemeArtwork()
    {
        int request = ++_artworkRequest;
        if (_installedPreview is not { Active: true, HighContrast: false } preview || !BackgroundDialogOpen ||
            ThemeArtworkRequested is not { } capture) return;
        _ = LoadThumbnailAsync();

        async Task LoadThumbnailAsync()
        {
            try
            {
                var image = await capture(preview.Pack);
                if (image is null || request != _artworkRequest || !BackgroundDialogOpen) return;
                PreviewArtwork.Source = image;
                if (!_reduceMotion && !_highContrast) SkinMotionEffects.FadeInArtwork(PreviewArtwork);
            }
            catch (Exception) { /* The native color and control sample is always available. */ }
        }
    }
}
