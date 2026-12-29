using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherThemePack? _iconPack;
    private SkinWindowIcon? _windowIcon;
    private int _iconRequest;
    private Task _skinIconLoad = Task.CompletedTask;

    private void UpdateSkinIcon(LauncherThemePack? pack)
    {
        if (pack?.Skin?.LauncherIcon is null) pack = null;
        if (ReferenceEquals(pack, _iconPack)) return;
        int request = ++_iconRequest;
        _iconPack = pack;
        _tray?.SetThemeIcon(0);
        _windowIcon?.Dispose();
        _windowIcon = null;
        if (_closed) return;
        SkinBrandIcon.Visibility = Visibility.Collapsed;
        SkinBrandIcon.Source = null;
        ResizeShellBar(Root.ActualWidth);
        _skinIconLoad = pack?.Skin?.LauncherIcon is { } path
            ? LoadSkinIconAsync(pack, path, request) : Task.CompletedTask;
    }

    private async Task LoadSkinIconAsync(LauncherThemePack pack, string path, int request)
    {
        try
        {
            // Use the same verified in-memory PNG for the XAML image and both window icons.
            // Do not leave the installed pack open or write files into its directory.
            var bytes = await Task.Run(() =>
            {
                using var source = LauncherSkinValidation.OpenResource(pack.RootPath, path);
                LauncherSkinValidation.ValidateIconHeader(source, path);
                var data = new byte[checked((int)source.Length)];
                source.ReadExactly(data);
                return data;
            });
            if (_closed || request != _iconRequest) return;
            using var buffer = new MemoryStream(bytes, writable: false);
            using var stream = buffer.AsRandomAccessStream();
            var image = new BitmapImage { AutoPlay = false, DecodePixelWidth = 64 };
            await image.SetSourceAsync(stream);
            if (_closed || request != _iconRequest || !ReferenceEquals(pack, ActiveSkinPack)) return;
            if (image.PixelWidth == 0 || image.PixelHeight == 0) throw new InvalidDataException();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _windowIcon = new SkinWindowIcon(hwnd, bytes);
            _tray?.SetThemeIcon(_windowIcon.Large);
            SkinBrandIcon.Source = image;
            SkinBrandIcon.Visibility = Visibility.Visible;
            ResizeShellBar(Root.ActualWidth);
            if (ShellMotion) SkinMotionEffects.FadeInArtwork(SkinBrandIcon);
            PreferencesPane.RefreshInstalledThemeArtwork();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_closed || request != _iconRequest) return;
            LauncherLog.Write("theme", $"Using the original launcher icon ({error.GetType().Name}).");
            _tray?.SetThemeIcon(0);
            _windowIcon?.Dispose();
            _windowIcon = null;
            SkinBrandIcon.Visibility = Visibility.Collapsed;
            SkinBrandIcon.Source = null;
            ResizeShellBar(Root.ActualWidth);
        }
    }
}
