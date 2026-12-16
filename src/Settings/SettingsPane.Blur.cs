using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private LauncherOverlayBlur? _homeBlur;

    private void EnsureHomeBlur()
    {
        _homeBlur ??= new LauncherOverlayBlur(HomeBlur, Backdrop, "Settings", PaneSurface);
        _homeBlur.Update(Visibility == Visibility.Visible && HomeBlur.IsLoaded
            && _appearance.MotionEffects == AppearanceMotionEffects.Full && !_highContrast,
            BackdropAcrylic.TintColor);
    }

    private void ReleaseHomeBlur() => _homeBlur?.Release();
}
