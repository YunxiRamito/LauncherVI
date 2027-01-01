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
        if (_hasWebWallpaper == hasWebWallpaper) return;
        _hasWebWallpaper = hasWebWallpaper;
        if (DialOpen) UpdateDialFeather();
        UpdateBackdropGlassTint();
        if (_isOpen && !_isClosing) EnsureHomeBlur();
    }

    private void EnsureHomeBlur()
    {
        if (_usesShellBackground) return;
        // The WebView surface supplies its own blur. A composition backdrop
        // cannot sample that surface and would obscure it with a solid layer.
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
