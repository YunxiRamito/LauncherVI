using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace LauncherVI;

// A live WebView2 owns a separate UIA fragment. Its last child can cut off the next
// XAML siblings during tree traversal. A purely decorative layer has no interactive
// descendants to expose. Leave the real launcher controls in the native tree.
internal sealed partial class SkinArtworkHost : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ArtworkPeer(this);

    private sealed partial class ArtworkPeer(SkinArtworkHost owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override IList<AutomationPeer> GetChildrenCore() => Array.Empty<AutomationPeer>();
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }
}

/// <summary>UI-thread owner of the decorative layer beneath the native shell and its protected dialogs.</summary>
internal sealed class SkinBackgroundLayer : IDisposable
{
    private readonly Grid _host;
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private readonly SkinImageViewport _imageViewport;
    private readonly SkinArtworkHost _browser = new() { IsHitTestVisible = false };
    private readonly SkinWebBridge _bridge = new();
    private SkinWebSession? _session, _outgoing;
    private string? _loadedImage;
    private readonly Image _pausedFrame = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private LauncherThemePack? _pack;
    private string _page = string.Empty;
    private string? _entry;
    private bool _dark, _reduceMotion, _paused, _disposed, _needsBrowser, _ready;
    private int _generation, _imageVersion;
    private CancellationTokenSource? _idleRelease;

    internal event Action<string>? NavigationRequested;
    internal event Action? ArtworkReady;

    internal SkinBackgroundLayer(Grid host)
    {
        _host = host;
        _ = Task.Run(() => SkinBrowserProfile.Collect(Path.Combine(LauncherPaths.DataDir, "skin-browser")));
        _host.IsHitTestVisible = false;
        _imageViewport = new SkinImageViewport(_image);
        _host.Children.Add(_imageViewport);
        _host.Children.Add(_pausedFrame);
        _host.Children.Add(_browser);
        _host.Visibility = Visibility.Collapsed;
    }

    internal void Apply(LauncherThemePack? pack, string pageKey, bool dark, bool highContrast, bool reduceMotion)
    {
        if (_disposed) return;
        if (highContrast || pack?.Skin is null) pack = null;
        var entry = LauncherSkinPolicy.FindBackground(pack?.Skin, pageKey, dark);
        var previous = _pack;
        string? oldStill = previous?.Skin is { } prior ? SkinWebDocument.StillImage(prior.Backgrounds, _page, _dark, !_reduceMotion) : null;
        var still = pack?.Skin is { } skin ? SkinWebDocument.StillImage(skin.Backgrounds, pageKey, dark, !reduceMotion) : null;
        bool samePack = ReferenceEquals(pack, previous);
        bool keepSession = samePack && entry == _entry && _reduceMotion == reduceMotion;
        bool contextChanged = _page != pageKey || _dark != dark;
        _page = pageKey;
        _dark = dark;
        if (keepSession)
        {
            // Keep the document, animation clock and private browser alive. The latest context
            // is also queued while WebView2 starts or sleeps.
            if (contextChanged) _session?.UpdateContext(pageKey, dark, _paused);
            if (oldStill == still) return;
        }
        else
        {
            ++_generation;
            bool handoff = samePack && entry is not null && !reduceMotion && !_paused;
            ReleaseBrowser(keepVisible: handoff);
            if (!handoff) _pausedFrame.Source = null;
            _pack = pack;
            _imageViewport.SetAspectRatio(pack?.Skin?.ImageAspectRatio);
            _entry = entry;
            _reduceMotion = reduceMotion;
            _needsBrowser = entry is not null && !reduceMotion && LauncherThemeSupport.IsSupported &&
                (!SkinWebDocument.IsImage(entry) || pack?.Skin?.AnimatedWebP.Contains(entry) == true);
            _host.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        }

        int version = ++_imageVersion;
        if (!samePack || entry is null || (still is null && !_needsBrowser)) SetImage(null);
        if (entry is null || pack is null) return;
        if (still is not null && _loadedImage != still)
            _ = ShowImageAsync(pack.RootPath, still, version);
        else
        {
            if (!_needsBrowser) FinishHandoff();
            UpdatePlayback();
        }
        if (!_paused && _needsBrowser && !keepSession) _ = OpenBrowserAsync();
    }

    // The dialog uses only the artwork. Sharing an animated BitmapImage would make its
    // thumbnail play too, so decode its first frame independently on demand.
    internal async Task<SkinArtworkPreview?> PreviewAsync(LauncherThemePack pack)
    {
        if (_disposed || !ReferenceEquals(_pack, pack)) return null;
        int generation = _generation;
        try
        {
            if (_ready && !_paused && _session is { } active)
            {
                var frame = await active.CaptureFrameAsync();
                if (generation != _generation || !ReferenceEquals(active, _session)) return null;
                if (frame is not null) return new(frame);
            }
            if (_pausedFrame.Source is BitmapImage snapshot) return new(snapshot);
            if (_image.Source is BitmapImage { IsAnimatedBitmap: false } image) return new(image, pack.Skin?.ImageAspectRatio);
            if (_loadedImage is not { } path) return null;
            var first = await LoadImageAsync(pack.RootPath, path, _imageVersion, preview: true);
            return generation == _generation && first is not null ? new SkinArtworkPreview(first, pack.Skin?.ImageAspectRatio) : null;
        }
        catch (Exception) { return null; }
    }

    internal static async Task<SkinArtworkPreview?> PreviewHomeAsync(LauncherThemePack pack, bool dark)
    {
        if (pack.Skin is not { } skin || SkinWebDocument.StillImage(skin.Backgrounds, "home", dark, false) is not { } path)
            return null;
        try
        {
            var image = await DecodeAsync(pack.RootPath, path, true);
            return image is null ? null : new(image, skin.ImageAspectRatio);
        }
        catch (Exception) { return null; }
    }

    private Task<BitmapImage?> LoadImageAsync(string root, string path, int version, bool preview) =>
        DecodeAsync(root, path, preview, () => _disposed || version != _imageVersion);

    private static async Task<BitmapImage?> DecodeAsync(string root, string path, bool preview, Func<bool>? stale = null)
    {
        using var source = await Task.Run(() => LauncherSkinValidation.OpenResource(root, path));
        if (stale?.Invoke() == true) return null;
        using var stream = source.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (stale?.Invoke() == true) return null;
        if (decoder.PixelWidth > 8192 || decoder.PixelHeight > 8192 ||
            (long)decoder.PixelWidth * decoder.PixelHeight > 32L * 1024 * 1024)
            throw new InvalidDataException("Skin image exceeds the pixel budget.");
        stream.Seek(0);
        var bitmap = new BitmapImage { AutoPlay = false };
        int maxWidth = preview ? 900 : 2560;
        if ((preview || decoder.FrameCount == 1) && decoder.PixelWidth > maxWidth) bitmap.DecodePixelWidth = maxWidth;
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private async Task ShowImageAsync(string root, string path, int version)
    {
        try
        {
            var bitmap = await LoadImageAsync(root, path, version, preview: false);
            if (_disposed || version != _imageVersion || bitmap is null) return;
            bool first = _image.Source is null && _outgoing is null && _pausedFrame.Source is null;
            SetImage(bitmap, path);
            if (!_needsBrowser) FinishHandoff();
            if (first && !_reduceMotion && !_paused && !_ready) SkinMotionEffects.FadeInArtwork(_image);
            ArtworkReady?.Invoke();
        }
        catch (Exception error)
        {
            if (!_disposed && version == _imageVersion)
            {
                SetImage(null);
                if (!_needsBrowser) FinishHandoff();
                LauncherLog.Write("skin", $"Static background unavailable ({error.GetType().Name}).");
            }
        }
    }

    private void SetImage(BitmapImage? image, string? path = null)
    {
        _loadedImage = path;
        if (_image.Source is BitmapImage { IsAnimatedBitmap: true } old) old.Stop();
        _image.Source = image;
        UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        if (_image.Source is not BitmapImage { IsAnimatedBitmap: true } image) return;
        if (_paused || _reduceMotion || _ready) image.Stop();
        else image.Play();
    }

    private async Task OpenBrowserAsync()
    {
        if (_disposed || _paused || _session is not null || !_needsBrowser) return;
        int request = _generation;
        // Rapid page changes should not start a new browser process for every intermediate tab.
        if (_outgoing is not null) await Task.Delay(75);
        else await Task.Yield();
        if (_disposed || _paused || request != _generation || _session is not null || !_needsBrowser ||
            _entry is null || _pack?.Skin is not { } skin) return;
        SkinWebSession? session = null;
        try
        {
            session = _session = new SkinWebSession(_browser, _pack.RootPath, _entry, skin.Assets, _page, _dark, _bridge);
            session.NavigationRequested += page =>
            {
                if (!_disposed && !_paused && _ready && ReferenceEquals(_session, session))
                    NavigationRequested?.Invoke(page);
            };
            session.Failed += () =>
            {
                if (!ReferenceEquals(_session, session)) return;
                _needsBrowser = false;
                ReleaseBrowser();
            };
            await session.StartAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (_disposed || _paused || !ReferenceEquals(_session, session)) return;
            _ready = true;
            UpdatePlayback();
            session.Reveal(!_reduceMotion);
            ArtworkReady?.Invoke();
            if (_outgoing is not null || _pausedFrame.Source is not null)
            {
                await Task.Delay(190);
                if (_disposed || _paused || !ReferenceEquals(_session, session)) return;
            }
            FinishHandoff();
            if (_loadedImage is not null && SkinWebDocument.StillImage(skin.Backgrounds, _page, _dark) is null)
                SetImage(null);
        }
        catch (Exception error)
        {
            if (_disposed || !ReferenceEquals(_session, session)) return;
            _needsBrowser = false;
            ReleaseBrowser();
            LauncherLog.Write("skin", $"Isolated background unavailable ({error.GetType().Name}).");
        }
    }

    internal void SetPaused(bool paused)
    {
        if (_disposed || paused == _paused) return;
        _paused = paused;
        _idleRelease?.Cancel();
        UpdatePlayback();
        if (paused)
        {
            ReleaseOutgoing();
            if (!_ready) ReleaseBrowser();
        }
        if (_session is { } session)
        {
            // Notify before taking the still. On resume the newest message waits for CoreWebView2.Resume().
            session.UpdateContext(_page, _dark, paused);
            _ = ChangePlaybackAsync(session, paused);
        }
        else if (!paused) _ = OpenBrowserAsync();
    }

    private async Task ChangePlaybackAsync(SkinWebSession session, bool pause)
    {
        using var idle = pause ? _idleRelease = new CancellationTokenSource() : null;
        try
        {
            if (idle is not null)
            {
                // Keep a frame beneath the suspended browser when the window loses focus.
                BitmapImage? frame = null;
                try { frame = await session.CaptureFrameAsync().WaitAsync(TimeSpan.FromMilliseconds(400), idle.Token); }
                catch (TimeoutException) { }
                if (!_paused || idle.IsCancellationRequested || !ReferenceEquals(_session, session)) return;
                if (frame is not null) _pausedFrame.Source = frame;
            }
            await session.SetPausedAsync(pause);
            if (idle is null)
            {
                // Give the resumed compositor a frame to cover the cached still.
                if (_pausedFrame.Source is not null) await Task.Delay(100);
                if (!_paused && ReferenceEquals(_session, session)) _pausedFrame.Source = null;
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(30), idle.Token);
            if (_paused && ReferenceEquals(_session, session)) ReleaseBrowser();
        }
        catch (OperationCanceledException) when (idle?.IsCancellationRequested == true) { }
        catch (Exception)
        {
            if (!ReferenceEquals(_session, session)) return;
            ReleaseBrowser();
            if (!_paused) _ = OpenBrowserAsync();
        }
        finally
        {
            if (ReferenceEquals(_idleRelease, idle)) _idleRelease = null;
        }
    }

    private void FinishHandoff()
    {
        ReleaseOutgoing();
        _pausedFrame.Source = null;
    }

    private void ReleaseOutgoing()
    {
        _outgoing?.Dispose();
        _outgoing = null;
    }

    internal void ReleaseIdleBrowserNow()
    {
        if (_disposed || !_paused || _session is null) return;
        ReleaseBrowser();
    }

    private void ReleaseBrowser(bool keepVisible = false)
    {
        _idleRelease?.Cancel();
        var browser = _session;
        _session = null;
        if (keepVisible && _ready)
        {
            ReleaseOutgoing();
            _outgoing = browser;
        }
        else
        {
            browser?.Dispose();
            if (!keepVisible) ReleaseOutgoing();
        }
        _ready = false;
        UpdatePlayback();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _paused = true;
        _generation++;
        ReleaseBrowser();
        SetImage(null);
        _pack = null;
        _pausedFrame.Source = null;
        _host.Children.Remove(_pausedFrame);
        _host.Children.Remove(_imageViewport);
        _host.Children.Remove(_browser);
        _host.Visibility = Visibility.Collapsed;
    }
}
