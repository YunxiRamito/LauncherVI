using Microsoft.UI.Xaml;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private LauncherOverlayBlur? _homeBlur;
    private Color _backdropBlurBase = Color.FromArgb(255, 18, 14, 22);
    private bool _hasWebWallpaper;

    internal void SetHasWebWallpaper(bool hasWebWallpaper)
    {
        if (_hasWebWallpaper == hasWebWallpaper)
            return;
        _hasWebWallpaper = hasWebWallpaper;
        UpdateBackdropGlassTint();
        if (_isOpen && !_isClosing)
            EnsureHomeBlur();
    }

    private void EnsureHomeBlur()
    {
        // DirectComposition CompositionBackdropBrush cannot sample cross-process WebView2 visuals
        // and replaces those pixels with the backdrop brush output, which would hide a live dynamic
        // wallpaper behind a solid slab. When a WebView2 dynamic wallpaper is active, WallpaperLayer
        // applies GPU frosted CSS blur directly and Backdrop paints a translucent frosted glass tint
        // so both the blurred dynamic wallpaper and the home page cards show cleanly through the right side.
        if (_hasWebWallpaper)
        {
            ReleaseHomeBlur();
            return;
        }

        _homeBlur ??= new LauncherOverlayBlur(HomeBlur, Backdrop, "Settings", PaneSurface, blurAmount: 10f);
        _homeBlur.Update(Visibility == Visibility.Visible && HomeBlur.IsLoaded
            && _appearance.MotionEffects == AppearanceMotionEffects.Full && !_highContrast,
            _backdropBlurBase);
    }

    private void ReleaseHomeBlur() => _homeBlur?.Release();
}
