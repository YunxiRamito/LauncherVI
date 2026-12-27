using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // A reduced native shell, not a second running theme. No account or machine information
    // is copied from the real window, and opening the picker never executes package code.
    private LauncherPalette _previewPalette;
    private Action? _resizeThemeDialog;
    private (LauncherThemePack Pack, LauncherPalette Palette, LauncherSkinPolicy Policy,
        string? Language, bool Active, bool HighContrast, bool ReduceMotion)? _installedPreview;
    private readonly Image _previewArtwork = new() { Stretch = Stretch.UniformToFill };
    private SkinImageViewport? _previewViewport;
    private SkinLayoutScope? _previewStyles;
    private Storyboard? _previewEntrance;
    private int _artworkRequest;
    internal Func<LauncherThemePack, Task<SkinArtworkPreview?>>? ThemeArtworkRequested { get; set; }
    internal Func<LauncherThemePack, ImageSource?>? ThemeIconRequested { get; set; }

    private void ShowInstalledThemePreview(LauncherThemePack? pack)
    {
        if (pack?.Skin is { } skin)
        {
            try
            {
                // Match the home renderer, including a page-only backdrop and mode-specific stills.
                var policy = LauncherSkinPolicy.Resolve(_appearance with { WallpaperMode = "none" }, skin,
                    _backdropIsDark, _highContrast, false);
                if (LauncherSkinPolicy.FindBackground(skin, "home", policy.Dark) is not null || policy.Colors?.Background is not null)
                {
                    RenderInstalledThemePreview(pack, skin, policy);
                    return;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Keep native wallpaper choices reachable if an installed asset has become unavailable.
                Engine.LauncherLog.Write("theme", $"Thumbnail unavailable ({error.GetType().Name})");
            }
        }
        if (_installedPreview is null) return;
        _installedPreview = null;
        ++_artworkRequest;
        ResetPreviewShell();
        InstalledThemePreview.Visibility = Visibility.Collapsed;
        _resizeThemeDialog?.Invoke();
    }

    private void RenderInstalledThemePreview(LauncherThemePack pack, LauncherSkin skin, LauncherSkinPolicy policy)
    {
        var active = ReferenceEquals(SelectedThemePack, pack);
        var key = (pack, _previewPalette, policy, _launcherText?.Language, active, _highContrast, _reduceMotion);
        if (_installedPreview == key) return;
        ResetPreviewShell();
        _installedPreview = key;
        var palette = _previewPalette;
        if (!active && policy.Colors is { } colors)
            palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), policy.Dark, _highContrast,
                colors.Accent, "custom", null, colors.Background, colors.Text);

        BuildPreviewShell(pack, skin, palette, policy);
        AutomationProperties.SetName(InstalledThemePreview, string.Format(_text("skinInstalledPreview"), pack.DisplayName));
        InstalledThemePreview.Visibility = Visibility.Visible;
        _resizeThemeDialog?.Invoke();
        if (!_reduceMotion && !_highContrast && InstalledThemePreview.IsLoaded)
        {
            var offset = new TranslateTransform { Y = 6 };
            InstalledThemePreview.RenderTransform = offset;
            InstalledThemePreview.Opacity = 0;
            _previewEntrance = CreateContentEntrance(InstalledThemePreview, offset, 130, 180);
            _previewEntrance.Begin();
        }
        RefreshInstalledThemeArtwork();
    }

    private void ResetPreviewShell()
    {
        _previewEntrance?.Stop();
        _previewEntrance = null;
        InstalledThemePreview.Opacity = 1;
        InstalledThemePreview.RenderTransform = null;
        _previewStyles?.Dispose();
        _previewStyles = null;
        PreviewNavigation.Children.Clear();
        PreviewCommands.Children.Clear();
        PreviewBrandIcon.Source = null;
        PreviewBrandIcon.Visibility = Visibility.Collapsed;
        _previewArtwork.Source = null;
    }

    private void BuildPreviewShell(LauncherThemePack pack, LauncherSkin skin, LauncherPalette palette, LauncherSkinPolicy policy)
    {
        bool rounded = policy.WindowStyle != AppearanceWindowStyle.Windows10;
        var text = new SolidColorBrush(palette.Text);
        var accent = new SolidColorBrush(palette.Accent);
        var line = new SolidColorBrush(palette.Line);
        var surface = new SolidColorBrush(palette.Surface);
        LauncherCornerStyle.Exclude(PreviewWindow);
        LauncherCornerStyle.Exclude(PreviewTitleBar);
        LauncherCornerStyle.Exclude(PreviewNavigationStrip);
        LauncherCornerStyle.Exclude(PreviewAssistant);
        LauncherCornerStyle.Exclude(PreviewConsole);
        LauncherCornerStyle.Exclude(PreviewCaption);
        PreviewWindow.Background = new SolidColorBrush(palette.Background);
        PreviewWindow.BorderBrush = line;
        PreviewWindow.CornerRadius = new CornerRadius(rounded ? policy.Radius ?? 10 : 0);
        PreviewBrand.Foreground = PreviewTitle.Foreground = PreviewCaptionIcons.Foreground = PreviewConsoleIcon.Foreground = text;
        PreviewBrandNumber.Foreground = PreviewAssistantIcon.Foreground = accent;

        string layout = _highContrast ? "native" : skin.Appearance.HomeLayout;
        bool centered = layout == "centered";
        PreviewShade.Background = layout is "centered" or "left" ? MainWindow.HomeShade(layout, palette.Background) : null;
        PreviewDock.HorizontalAlignment = PreviewCommands.HorizontalAlignment = PreviewTitleFit.HorizontalAlignment =
            centered ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        PreviewDock.VerticalAlignment = centered ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        PreviewDock.Margin = centered ? default : new Thickness(42, 0, 42, 42);
        PreviewDock.MaxWidth = PreviewTitleFit.MaxWidth = layout switch { "centered" => 346, "left" => 320, _ => 520 };
        PreviewCommands.Width = layout switch { "centered" => 326, "left" => 308, _ => 228 };

        var slots = new Dictionary<string, SkinLayoutSlot>(StringComparer.Ordinal)
        {
            ["titlebar.surface"] = new(PreviewTitleBar, PreviewTitleBar),
            ["titlebar.assistant"] = new(PreviewAssistant, PreviewAssistant, false, PreviewAssistantIcon),
            ["titlebar.console"] = new(PreviewConsole, PreviewConsole, false, PreviewConsoleIcon),
            ["titlebar.caption"] = new(PreviewCaption, PreviewCaption, false, PreviewCaptionIcons),
            ["home.title"] = new(PreviewTitle, PreviewTitle)
        };
        var bevels = new List<Grid>();
        var home = SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, "home") ?? [];
        var bar = _highContrast ? null : SkinLayoutXml.ResolveLayout(skin.NavigationBars, "navigation.home");
        bool bottom = bar?.Bottom == true;
        Grid.SetRow(PreviewNavigationStrip, bottom ? 2 : 0);
        PreviewNavigationStrip.Background = bottom
            ? bar?.Background is { } fill ? SkinLayoutStyles.BrushFor(fill) : surface
            : null;
        PreviewNavigationFit.HorizontalAlignment = bottom ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        PreviewNavigationFit.Margin = new Thickness(bottom ? 18 : 180, 0, bottom ? 18 : 180, 0);
        var nav = SkinLayoutXml.ResolveLayout(skin.ParsedLayouts, "navigation.home") ?? [];
        var titles = new[] { ("navigation.home", "shellHome"), ("navigation.database", "shellLaunch"),
                             ("navigation.workshop", "workshopSection"), ("navigation.settings", "settings") };
        foreach (var (id, label) in SkinLayoutBounds.Order(titles, item => _highContrast ? null :
            nav.FirstOrDefault(node => node.Id == item.Item1 && node.Matches(PreviewWindow.Width))?.Order))
        {
            var tab = new StackPanel { Spacing = 1, Height = 42 };
            tab.Children.Add(Face(id, label, 16, 38));
            if (id == "navigation.home")
            {
                var mark = new Border { Width = 26, Height = 3, Background = accent,
                    CornerRadius = new CornerRadius(rounded ? 1.5 : 0) };
                LauncherCornerStyle.Exclude(mark);
                tab.Children.Add(mark);
            }
            PreviewNavigation.Children.Add(tab);
        }
        PreviewCommands.Children.Add(Face("home.repository", "repository", 15, 36));
        PreviewCommands.Children.Add(Face("home.launch", "launch", 18, 50));
        if (_highContrast) return;

        // These faces are inert grids, borders and text. Reuse the shell's normal/selected cascade
        // and validated font resolver without creating focusable commands or input subscriptions.
        var styles = _previewStyles = new SkinLayoutScope();
        try
        {
            SkinLayoutStyles.Apply(pack, palette.IsDark, slots, styles, "home");
            styles.Set(PreviewTitleBar, Border.BorderThicknessProperty, new Thickness(0, 0, 0, PreviewTitleBar.BorderThickness.Bottom));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A missing or changed package font must not prevent closing the theme picker.
            styles.Dispose();
            _previewStyles = null;
        }
        foreach (var face in bevels)
        {
            AddEdge(face, "#78FFFFFF", new Thickness(2, 2, 0, 0), .72);
            AddEdge(face, "#60000000", new Thickness(0, 0, 2, 3), 1);
        }

        // A nested slot inherits all ancestor width constraints. The same slot may be
        // present in two mutually exclusive groups with different button templates.
        string? HomeTemplate(SkinLayoutNode[] nodes, string id)
        {
            foreach (var node in nodes)
            {
                if (!node.Matches(PreviewWindow.Width)) continue;
                if (node.Id == id) return node.Template;
                if (node.Children.Length > 0 && HomeTemplate(node.Children, id) is { } nested) return nested;
            }
            return null;
        }

        Grid Face(string id, string label, double fontSize, double height)
        {
            bool navigation = id.StartsWith("navigation.", StringComparison.Ordinal);
            string? template = _highContrast ? null : navigation
                ? SkinLayoutXml.MatchingStyles(skin.ParsedStyles, id, palette.IsDark).LastOrDefault(rule => rule.Template != null)?.Template
                : HomeTemplate(home, id);
            bool native = template is null or "native";
            bool solid = template is "solid" or "bevel" || (id == "home.launch" && native);
            var face = new Grid
            {
                MinHeight = height,
                Background = solid ? accent : id == "home.repository" && native ? surface : null,
                BorderBrush = solid ? line : accent,
                BorderThickness = new Thickness(template is "solid" or "bevel" or "outline" ? 1 : 0),
                CornerRadius = new CornerRadius(rounded ? policy.Radius ?? 8 : 0)
            };
            LauncherCornerStyle.Exclude(face);
            var caption = new TextBlock
            {
                Text = _text(label), FontSize = fontSize, VerticalAlignment = VerticalAlignment.Center,
                Foreground = solid ? new SolidColorBrush(palette.AccentText) : id == "navigation.home" ? accent : text
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(13, 0, 13, 0) };
            FontIcon? icon = null;
            if (!navigation)
            {
                icon = new FontIcon { Glyph = id == "home.launch" ? "\uE768" : "\uE81E", FontSize = fontSize - 1,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Foreground = caption.Foreground };
                content.Children.Add(icon);
            }
            content.Children.Add(caption);
            face.Children.Add(new Viewbox { Child = content, Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly, MaxHeight = height - 6 });
            slots.Add(id, new(face, face, false, caption, icon is null ? null :
                (scope, ink) => scope.Set(icon, IconElement.ForegroundProperty, ink)));
            if (template == "bevel") bevels.Add(face);
            return face;
        }

        static void AddEdge(Grid face, string color, Thickness thickness, double opacity)
        {
            var edge = new Border { BorderBrush = SkinLayoutStyles.BrushFor(color), BorderThickness = thickness,
                CornerRadius = face.CornerRadius, Opacity = opacity, IsHitTestVisible = false };
            LauncherCornerStyle.Exclude(edge);
            face.Children.Add(edge);
        }
    }

    internal void RefreshInstalledThemeArtwork()
    {
        int request = ++_artworkRequest;
        if (_installedPreview is not { Active: true, HighContrast: false } preview || !BackgroundDialogOpen) return;
        try { PreviewBrandIcon.Source = ThemeIconRequested?.Invoke(preview.Pack); }
        catch (Exception error) when (error is not OutOfMemoryException) { PreviewBrandIcon.Source = null; }
        PreviewBrandIcon.Visibility = PreviewBrandIcon.Source is null ? Visibility.Collapsed : Visibility.Visible;
        if (ThemeArtworkRequested is not { } capture) return;
        _ = LoadThumbnailAsync();

        async Task LoadThumbnailAsync()
        {
            try
            {
                var artwork = await capture(preview.Pack);
                if (artwork is null || request != _artworkRequest || !BackgroundDialogOpen) return;
                if (_previewViewport is null)
                    PreviewArtworkHost.Children.Add(_previewViewport = new SkinImageViewport(_previewArtwork));
                _previewViewport.SetAspectRatio(artwork.AspectRatio);
                if (ReferenceEquals(_previewArtwork.Source, artwork.Image)) return;
                bool first = _previewArtwork.Source is null;
                _previewArtwork.Source = artwork.Image;
                if (first && !_reduceMotion && !_highContrast) SkinMotionEffects.FadeInArtwork(_previewArtwork);
            }
            catch (Exception) { /* The native color and control sample is always available. */ }
        }
    }
}
