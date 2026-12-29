using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Renders user-selected dynamic wallpapers (images/GIFs, videos, and Wallpaper Engine
/// .pkg scenes / web wallpapers via WebWallGL inside WebView2) behind the launcher shell.
/// </summary>
public sealed partial class LauncherWallpaperLayer : UserControl
{
    private const string Origin = "https://launcher-wallpaper.local";
    private const string AssetsRootId = "we-assets";
    private const long MaxStaticFileBytes = 512L * 1024 * 1024;
    private const int VideoRangeChunkBytes = 4 * 1024 * 1024;

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".pkg"] = "application/octet-stream",
        [".tex"] = "application/octet-stream",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".svg"] = "image/svg+xml",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ogg"] = "audio/ogg",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
    };

    private ActiveWallpaper? _active;
    private string _activeSignature = string.Empty;
    private string _projectToken = string.Empty;
    private string _mediaToken = string.Empty;
    private string _weAssetsDir = string.Empty;
    private string _staticRoot = string.Empty;

    private WebView2? _webView;
    private CoreWebView2? _core;
    private TypedEventHandler<CoreWebView2, CoreWebView2WebResourceRequestedEventArgs>? _resourceRequest;
    private bool _webReady;
    private bool _webFailed;
    private bool _paused;
    private bool _reduceMotion;
    private bool _frosted;
    private bool _surfaceCollapsed;
    private bool _coveredBySettings;
    private bool _suspendRenderer;
    private bool _webSuspended;
    private bool _disposed;
    private int _loadGeneration;
    private CancellationTokenSource? _suspendCts;
    private static readonly TimeSpan WebSuspendDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WebTeardownDelay = TimeSpan.FromSeconds(30);

    private bool WantsWebWallpaper(ActiveWallpaper wallpaper) =>
        wallpaper.Kind is WallpaperMediaKind.Video or WallpaperMediaKind.Scene or WallpaperMediaKind.Web
        && !_reduceMotion && LauncherThemeSupport.IsSupported;
    private readonly SemaphoreSlim _resourceSlots = new(4);
    private Uri? _rendererUri;
    private ulong? _navigationId;
    private ActiveWallpaper? _navigatingWallpaper;

    internal bool HasActiveWallpaper => _active is not null && Visibility == Visibility.Visible;
    internal bool HasWebWallpaper => HasActiveWallpaper && !_webFailed && !_reduceMotion && LauncherThemeSupport.IsSupported &&
        _active is { Kind: WallpaperMediaKind.Scene or WallpaperMediaKind.Web or WallpaperMediaKind.Video };
    // A poster is provisional while the web renderer is still starting.
    internal bool HasStartupFrame => !HasActiveWallpaper || (HasWebWallpaper ? _webReady : _fallbackBitmap is not null || _webFailed);
    internal event Action<string>? WallpaperColorExtracted;
    private bool _followWallpaper;
    private int _sampledGeneration = -1;
    internal event Action<ActiveWallpaper>? CustomWallpaperFailed;

    public LauncherWallpaperLayer()
    {
        InitializeComponent();
        _staticRoot = Path.Combine(AppContext.BaseDirectory, "assets", "wallpaper-scene");
    }

    private void WallpaperRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
            WallpaperRoot.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }

    internal void SetDimColor(bool isDark, int dimPercent)
    {
        double clamped = Math.Clamp(dimPercent, 0, 80) / 100d;
        DimScrim.Background = new SolidColorBrush(
            isDark ? Color.FromArgb(255, 10, 10, 16) : Color.FromArgb(255, 248, 245, 248));
        DimScrim.Opacity = clamped;
    }

    private BitmapImage? _fallbackBitmap;

    private void ClearFallback()
    {
        if (_fallbackBitmap is { IsAnimatedBitmap: true } image) image.Stop();
        _fallbackBitmap = null;
        FallbackHost.Background = null;
        FallbackHost.Visibility = Visibility.Collapsed;
    }

    private void ApplyFallbackFit()
    {
        if (_fallbackBitmap is null || _active is null)
            return;
        Stretch stretch = _active.FallbackFit switch
        {
            "cover" => Stretch.UniformToFill,
            "contain" => Stretch.Uniform,
            _ => Stretch.Fill,
        };
        FallbackHost.Background = new ImageBrush
        {
            ImageSource = _fallbackBitmap,
            Stretch = stretch,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center,
        };
    }

    internal void ApplyWallpaper(ActiveWallpaper? wallpaper, bool isDark, bool highContrast, bool reduceMotion, bool followWallpaper)
    {
        if (_disposed)
            return;

        if (wallpaper is null || highContrast)
        {
            ClearWallpaper();
            return;
        }

        _followWallpaper = followWallpaper;
        SetDimColor(isDark, wallpaper.DimPercent);
        string signature = $"{wallpaper.Mode}|{wallpaper.Kind}|{wallpaper.MainPath}|{wallpaper.ProjectDir}|{wallpaper.CustomWriteTimeUtc.Ticks}";
        bool sameSource = string.Equals(_activeSignature, signature, StringComparison.OrdinalIgnoreCase);

        if (sameSource && _active is not null && _reduceMotion == reduceMotion)
        {
            bool fpsChanged = _active.Fps != wallpaper.Fps;
            bool fitChanged = !string.Equals(_active.Fit, wallpaper.Fit, StringComparison.OrdinalIgnoreCase);
            _active = wallpaper;
            SampleRenderedWallpaper();
            if (fitChanged) ApplyFallbackFit();
            Visibility = Visibility.Visible;
            if (fpsChanged && _core is not null && _webReady && !_webSuspended)
                _ = ExecuteScriptSafeAsync($"window.__scene?.setFps?.({wallpaper.Fps});");
            if (fitChanged && _core is not null && _webReady && !_webSuspended)
            {
                string fitJs = JsonSerializer.Serialize(wallpaper.Fit);
                _ = ExecuteScriptSafeAsync($"window.__scene?.setFit?.({fitJs}); window.__video?.setFit?.({fitJs});");
            }
            return;
        }

        // A pending navigation or decode must not publish a frame for the next source.
        CancelPendingSuspend();
        int generation = ++_loadGeneration;
        _rendererUri = null;
        _navigationId = null;
        _navigatingWallpaper = null;
        ClearFallback();
        _reduceMotion = reduceMotion;
        _active = wallpaper;
        _activeSignature = signature;
        _webReady = false;
        _webFailed = false;
        Visibility = Visibility.Visible;

        bool wantsWeb = WantsWebWallpaper(wallpaper);

        // Show static image or preview immediately while WebView2 boots; hidden once web first frame renders.
        string initialImage = wallpaper.Kind == WallpaperMediaKind.Image
            ? wallpaper.MainPath
            : wallpaper.PreviewPath;
        _ = ShowFallbackImageAsync(initialImage, generation);

        if (!wantsWeb)
        {
            TeardownWebView();
            return;
        }

        _projectToken = wallpaper.ProjectDir.Length > 0 ? ComputeToken(wallpaper.ProjectDir) : string.Empty;
        _mediaToken = wallpaper.MainPath.Length > 0 ? ComputeToken(wallpaper.MainPath) : string.Empty;
        if (_surfaceCollapsed)
        {
            TeardownWebView();
            return;
        }
        _ = StartWebWallpaperAsync(wallpaper, generation);
    }

    internal void ClearWallpaper()
    {
        CancelPendingSuspend();
        _webSuspended = false;
        _loadGeneration++;
        _active = null;
        _activeSignature = string.Empty;
        _webReady = false;
        _webFailed = false;
        _rendererUri = null;
        _navigationId = null;
        _navigatingWallpaper = null;
        ClearFallback();
        TeardownWebView();
        Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Pauses/resumes animation (e.g. while a game is running or window is minimized).
    /// Settings hides the entire layer, including fallback images. Keep a loading WebView
    /// arranged until its first frame so a wallpaper selected in Settings can initialize.
    /// </summary>
    internal void SetPlaybackState(bool visible, bool collapseSurface, bool covered, bool suspendRenderer)
    {
        if (_disposed)
            return;
        bool paused = !visible || suspendRenderer;
        if (_paused != paused && !_reduceMotion && _fallbackBitmap is { IsAnimatedBitmap: true } image)
        {
            if (paused) image.Stop();
            else image.Play();
        }
        _paused = paused;
        _surfaceCollapsed = collapseSurface;
        _coveredBySettings = covered;
        _suspendRenderer = suspendRenderer;
        bool needsRenderer = HiddenVisualPolicy.NeedsRenderer(visible, suspendRenderer, _fallbackBitmap is not null);
        Opacity = covered ? 0 : 1;
        if (!collapseSurface) SampleRenderedWallpaper();

        CancelPendingSuspend();
        if (_webView is not null)
        {
            bool hideWeb = collapseSurface || _webFailed || ((_coveredBySettings || (suspendRenderer && _fallbackBitmap is not null)) && _webReady);
            if (_fallbackBitmap is not null)
                FallbackHost.Visibility = (collapseSurface || _webFailed || !_webReady || (suspendRenderer && paused)) && !_coveredBySettings
                    ? Visibility.Visible : Visibility.Collapsed;
            WebHost.Visibility = hideWeb
                ? Visibility.Collapsed
                : Visibility.Visible;
            if (_core is not null && _webReady)
            {
                // The shell can return after TrySuspendAsync and before the idle trim.
                // Restore the surface for a posterless video, keeping playback paused.
                if (needsRenderer) ResumeWebRendererIfSuspended();
                if (!paused)
                {
                    _ = ExecuteScriptSafeAsync("window.__scene?.resume?.(); window.__video?.resume?.();");
                    if (_frosted)
                        ApplyFrostScript();
                }
                else
                {
                    if (!_webSuspended)
                        _ = ExecuteScriptSafeAsync("window.__scene?.pause?.(); window.__video?.pause?.();");
                    if (hideWeb)
                        ScheduleWebSuspend(_core, _loadGeneration);
                }
            }
            else if (needsRenderer && _core is not null && !_webReady)
            {
                ResumeWebRendererIfSuspended();
                if (_rendererUri is null && _active is not null && !_webFailed && WantsWebWallpaper(_active))
                    _ = StartWebWallpaperAsync(_active, ++_loadGeneration);
            }
        }
        else if (needsRenderer && _active is not null && !_webFailed && WantsWebWallpaper(_active))
        {
            if (_projectToken.Length == 0 && _active.ProjectDir.Length > 0)
                _projectToken = ComputeToken(_active.ProjectDir);
            if (_mediaToken.Length == 0 && _active.MainPath.Length > 0)
                _mediaToken = ComputeToken(_active.MainPath);
            int generation = ++_loadGeneration;
            _webReady = false;
            _ = StartWebWallpaperAsync(_active, generation);
        }
    }

    internal void ReleaseWebRendererForIdle()
    {
        if (_disposed || _webView is null || !_paused)
            return;
        // A late EnsureCoreWebView2Async failure from the closing view must not mark
        // the wallpaper as broken or prevent a fresh renderer on restore.
        ++_loadGeneration;
        CancelPendingSuspend();
        _webSuspended = false;
        _webReady = false;
        _rendererUri = null;
        _navigationId = null;
        _navigatingWallpaper = null;
        TeardownWebView();
        if (_fallbackBitmap is not null)
            FallbackHost.Visibility = _coveredBySettings ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CancelPendingSuspend()
    {
        var cts = _suspendCts;
        _suspendCts = null;
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void ResumeWebRendererIfSuspended()
    {
        if (!_webSuspended || _core is null)
            return;
        _webSuspended = false;
        try { _core.Resume(); }
        catch (Exception error) when (error is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private async void ScheduleWebSuspend(CoreWebView2 core, int generation)
    {
        var cts = new CancellationTokenSource();
        _suspendCts = cts;
        try
        {
            await Task.Delay(WebSuspendDelay, cts.Token);
            if (_disposed || cts.IsCancellationRequested || !_paused || !_webReady || _webFailed || _webSuspended ||
                generation != _loadGeneration || !ReferenceEquals(_core, core) || WebHost.Visibility != Visibility.Collapsed)
                return;

            bool ok = await core.TrySuspendAsync();
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(_core, core))
                return;
            if (!_paused || WebHost.Visibility == Visibility.Visible)
            {
                try { core.Resume(); }
                catch (Exception error) when (error is COMException or InvalidOperationException or ObjectDisposedException) { }
                _webSuspended = false;
                return;
            }
            if (ok)
                _webSuspended = true;

            await Task.Delay(WebTeardownDelay, cts.Token);
            if (_disposed || cts.IsCancellationRequested || !_paused ||
                generation != _loadGeneration || !ReferenceEquals(_core, core) ||
                WebHost.Visibility != Visibility.Collapsed ||
                !(_surfaceCollapsed || _coveredBySettings || _suspendRenderer))
                return;

            ReleaseWebRendererForIdle();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is COMException or InvalidOperationException or ObjectDisposedException or NotImplementedException) { }
        finally
        {
            if (ReferenceEquals(_suspendCts, cts))
                _suspendCts = null;
            cts.Dispose();
        }
    }

    internal void SetFrosted(bool frosted)
    {
        if (_disposed || _frosted == frosted)
            return;
        _frosted = frosted;
        if (_core is not null && _webReady && !_webSuspended)
            ApplyFrostScript();
    }

    private void ApplyFrostScript()
    {
        string flag = _frosted ? "true" : "false";
        _ = ExecuteScriptSafeAsync($"window.__scene?.setFrosted?.({flag}); window.__video?.setFrosted?.({flag});");
    }

    internal void DisposeWallpaper()
    {
        if (_disposed)
            return;
        _disposed = true;
        ClearWallpaper();
    }

    private async Task ShowFallbackImageAsync(string? path, int generation)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            byte[] bytes = await Task.Run(() =>
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > 32L * 1024 * 1024)
                    return Array.Empty<byte>();
                return File.ReadAllBytes(path);
            });
            if (_disposed || generation != _loadGeneration) return;
            if (bytes.Length == 0) throw new InvalidDataException("Wallpaper image is empty or too large.");

            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var bitmap = new BitmapImage { AutoPlay = false };
            // Do not clamp DecodePixelWidth for animated GIFs so animation stays intact.
            if (!path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                bitmap.DecodePixelWidth = 1920;
            await bitmap.SetSourceAsync(stream);
            if (_disposed || generation != _loadGeneration)
                return;

            _fallbackBitmap = bitmap;
            if (!_reduceMotion && !_paused && bitmap.IsAnimatedBitmap) bitmap.Play();
            ApplyFallbackFit();
            // Only keep fallback visible if web renderer hasn't already completed its first frame.
            FallbackHost.Visibility = !_surfaceCollapsed && _webReady && !_webFailed ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (_disposed || generation != _loadGeneration) return;
            LauncherLog.Write("wallpaper", $"预览图加载失败：{error.Message}");
            if (_active is { Mode: "custom", Kind: WallpaperMediaKind.Image } image)
                CustomWallpaperFailed?.Invoke(image);
        }
    }

    private async Task StartWebWallpaperAsync(ActiveWallpaper wallpaper, int generation)
    {
        try
        {
            if (wallpaper.Mode == "we" && wallpaper.Kind is (WallpaperMediaKind.Scene or WallpaperMediaKind.Web)
                && _weAssetsDir.Length == 0)
            {
                string assetsDir = await Task.Run(LauncherWallpaperEngine.FindAssetsDirectory);
                if (_disposed || generation != _loadGeneration)
                    return;
                _weAssetsDir = assetsDir;
            }
            if (_disposed || generation != _loadGeneration || _surfaceCollapsed)
                return;

            // Only a fully initialized renderer can be reused across sources.
            if (_webView is not null && _core is null)
                TeardownWebView();
            WebHost.Visibility = _surfaceCollapsed ? Visibility.Collapsed : Visibility.Visible;
            WebHost.Opacity = 1;

            if (_webView is null)
            {
                var view = new WebView2
                {
                    DefaultBackgroundColor = Color.FromArgb(255, 0, 0, 0),
                    IsHitTestVisible = false,
                    IsTabStop = false,
                };
                WebHost.Children.Clear();
                WebHost.Children.Add(view);
                _webView = view;

                await view.EnsureCoreWebView2Async();
                if (_disposed || generation != _loadGeneration || !ReferenceEquals(_webView, view))
                    return;

                CoreWebView2 core = view.CoreWebView2 ?? throw new InvalidOperationException("CoreWebView2 unavailable.");
                core.Settings.IsScriptEnabled = true;
                core.Settings.IsWebMessageEnabled = true;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsBuiltInErrorPageEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.IsPinchZoomEnabled = false;
                core.Settings.IsSwipeNavigationEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.IsMuted = true;
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
                core.DownloadStarting += (_, e) => e.Cancel = true;
                // The WinRT event sender can be a different managed wrapper for the same browser.
                // Capture the instance used by the lifetime checks across asynchronous file reads.
                _resourceRequest = (_, args) => Core_WebResourceRequested(core, args);
                core.WebResourceRequested += _resourceRequest;
                view.WebMessageReceived += WebView_WebMessageReceived;
                view.NavigationStarting += WebView_NavigationStarting;
                view.NavigationCompleted += WebView_NavigationCompleted;
                view.CoreProcessFailed += WebView_CoreProcessFailed;
                AddResourceFilter(core);
                _core = core;
            }

            if (_disposed || generation != _loadGeneration || _core is null)
                return;

            if (_surfaceCollapsed)
            {
                TeardownWebView();
                return;
            }

            _navigatingWallpaper = _active ?? wallpaper;
            string targetUrl = BuildRendererUrl(_navigatingWallpaper);
            _rendererUri = new Uri(targetUrl);
            WebHost.Visibility = Visibility.Visible;
            ResumeWebRendererIfSuspended();
            LauncherLog.Write("wallpaper", $"启动动态壁纸渲染：kind={wallpaper.Kind} fit={wallpaper.Fit} size={WallpaperRoot.ActualWidth:0}x{WallpaperRoot.ActualHeight:0} title={wallpaper.Title}");
            _core.Navigate(targetUrl);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or NotSupportedException)
        {
            if (_disposed || generation != _loadGeneration) return;
            LauncherLog.Write("wallpaper", $"动态壁纸初始化失败，回退静态预览：{error.Message}");
            ShowWebFallback();
        }
    }

    private string BuildRendererUrl(ActiveWallpaper wallpaper)
    {
        string fit = string.IsNullOrWhiteSpace(wallpaper.Fit) ? "stretch" : wallpaper.Fit;
        if (wallpaper.Kind == WallpaperMediaKind.Video)
        {
            string mediaUrl = $"{Origin}/media/{_mediaToken}?v={_loadGeneration}";
            return $"{Origin}/video.html?src={Uri.EscapeDataString(mediaUrl)}&fit={Uri.EscapeDataString(fit)}";
        }

        string baseProject = $"{Origin}/project/{_projectToken}";
        string type = wallpaper.Kind == WallpaperMediaKind.Web ? "web" : "scene";
        string localAssets = _weAssetsDir.Length > 0 ? "1" : "0";
        var sb = new StringBuilder();
        sb.Append(Origin).Append("/scene.html?base=").Append(Uri.EscapeDataString(baseProject));
        sb.Append("&type=").Append(Uri.EscapeDataString(type));
        sb.Append("&fit=").Append(Uri.EscapeDataString(fit));
        sb.Append("&fps=").Append(wallpaper.Fps.ToString(CultureInfo.InvariantCulture));
        // resources=native forces full 100% texture resolution (prevents webwallgl's default 0.6x downscale on 100-125% DPI).
        sb.Append("&resources=native&dpr=0&localAssets=").Append(localAssets);
        sb.Append("&v=").Append(_loadGeneration.ToString(CultureInfo.InvariantCulture));
        if (wallpaper.Kind == WallpaperMediaKind.Web && wallpaper.MainPath.Length > 0 && wallpaper.ProjectDir.Length > 0)
        {
            string rel = Path.GetRelativePath(wallpaper.ProjectDir, wallpaper.MainPath).Replace('\\', '/');
            if (!rel.StartsWith("..", StringComparison.Ordinal))
                sb.Append("&entry=").Append(Uri.EscapeDataString($"{baseProject}/{rel}"));
        }
        return sb.ToString();
    }

    private void WebView_NavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "launcher-wallpaper.local", StringComparison.OrdinalIgnoreCase))
        {
            LauncherLog.Write("wallpaper", "已拦截壁纸外部导航");
            args.Cancel = true;
        }
        else if (ReferenceEquals(sender, _webView) && uri.Equals(_rendererUri))
            _navigationId = args.NavigationId;
    }

    private void WebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_disposed || !ReferenceEquals(sender, _webView) || _navigationId != args.NavigationId)
            return;
        LauncherLog.Write("wallpaper", $"动态壁纸导航完成：ok={args.IsSuccess} status={args.WebErrorStatus}");
        if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            ShowWebFallback();
        }
    }

    private void WebView_CoreProcessFailed(WebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (_disposed || !ReferenceEquals(sender, _webView))
            return;
        LauncherLog.Write("wallpaper", $"动态壁纸渲染进程异常：{args.ProcessFailedKind}");
        TeardownWebView();
        ShowWebFallback();
    }

    private void ShowWebFallback()
    {
        _webFailed = true;
        WebHost.Visibility = Visibility.Collapsed;
        if (_fallbackBitmap is not null)
            FallbackHost.Visibility = Visibility.Visible;
        else if (_active is { Mode: "custom" } custom)
            CustomWallpaperFailed?.Invoke(custom);
    }

    private void WebView_WebMessageReceived(WebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || !ReferenceEquals(sender, _webView))
            return;

        try
        {
            // A late ready/error/color message from a reused WebView must not change the new preview.
            if (_rendererUri is null || !Uri.TryCreate(args.Source, UriKind.Absolute, out var source) ||
                !_rendererUri.Equals(source))
                return;
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
                return;

            string msgType = typeProp.GetString() ?? string.Empty;
            if (msgType == "wallpaper-ready")
            {
                _webReady = true;
                if (_navigatingWallpaper is { } initial && _active is { } current &&
                    (initial.Fit != current.Fit || initial.Fps != current.Fps))
                {
                    string fit = JsonSerializer.Serialize(current.Fit);
                    _ = ExecuteScriptSafeAsync($"window.__scene?.setFps?.({current.Fps}); window.__scene?.setFit?.({fit}); window.__video?.setFit?.({fit});");
                }
                _navigatingWallpaper = null;
                _webFailed = false;
                bool hideWeb = _surfaceCollapsed || _coveredBySettings || (_suspendRenderer && _fallbackBitmap is not null);
                WebHost.Opacity = 1;
                WebHost.Visibility = hideWeb ? Visibility.Collapsed : Visibility.Visible;
                if (!_surfaceCollapsed && (!(_suspendRenderer && _paused) || _fallbackBitmap is null))
                    FallbackHost.Visibility = Visibility.Collapsed;
                LauncherLog.Write("wallpaper", $"动态壁纸首帧就绪：title={_active?.Title ?? ""}");
                SampleRenderedWallpaper();
                if (_paused)
                {
                    _ = ExecuteScriptSafeAsync("window.__scene?.pause?.(); window.__video?.pause?.();");
                    if (hideWeb && _core is not null)
                        ScheduleWebSuspend(_core, _loadGeneration);
                }
                if (_frosted && !_webSuspended)
                    ApplyFrostScript();
            }
            else if (msgType == "wallpaper-error")
            {
                string message = doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? string.Empty : "unknown";
                LauncherLog.Write("wallpaper", $"动态壁纸渲染回退预览：{message}");
                ShowWebFallback();
            }
            else if (msgType == "wallpaper-color")
            {
                string hex = doc.RootElement.TryGetProperty("hex", out var h) && h.ValueKind == JsonValueKind.String
                    ? h.GetString() ?? string.Empty : string.Empty;
                if (_active?.Kind == WallpaperMediaKind.Video && LauncherPalette.TryParseColor(hex, out _))
                    PublishWallpaperColor(hex);
            }
            else if (msgType == "wallpaper-diag")
            {
                string message = doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? string.Empty : string.Empty;
                if (message.Length > 0)
                    LauncherLog.Write("wallpaper", $"scene: {message}");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
    }

    private void PublishWallpaperColor(string hex)
    {
        var current = _active;
        _ = Task.Run(() => LauncherWallpaperColorExtractor.RememberColor(current, hex));
        WallpaperColorExtracted?.Invoke(hex);
    }

    private void SampleRenderedWallpaper()
    {
        // Scene and web previews can differ from the rendered wallpaper. Sample the
        // wallpaper's own WebView once, never the window, title, dimmer or panels.
        if (!_followWallpaper || _disposed || !_webReady || _webFailed || _surfaceCollapsed ||
            _active?.Kind is not (WallpaperMediaKind.Scene or WallpaperMediaKind.Web) ||
            _core is null || _sampledGeneration == _loadGeneration) return;
        _sampledGeneration = _loadGeneration;
        _ = SampleRenderedWallpaperAsync(_core, _loadGeneration);
    }

    private async Task SampleRenderedWallpaperAsync(CoreWebView2 core, int generation)
    {
        bool Current() => !_disposed && _followWallpaper && _webReady && !_webFailed &&
            generation == _loadGeneration && ReferenceEquals(_core, core);
        try
        {
            await Task.Delay(450);
            if (!Current()) return;
            using var frame = new InMemoryRandomAccessStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, frame);
            if (!Current()) return;
            frame.Seek(0);
            var hex = await LauncherWallpaperColorExtractor.ExtractFrameAsync(frame);
            if (Current() && hex is not null) PublishWallpaperColor(hex);
        }
        catch (Exception error) when (error is IOException or COMException or InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            if (Current()) LauncherLog.Write("wallpaper", $"动态画面取色失败，保留预览配色：{error.Message}");
        }
    }

    private void Core_WebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (_disposed || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
            !string.Equals(uri.Host, "launcher-wallpaper.local", StringComparison.OrdinalIgnoreCase))
        {
            args.Response = CreateTextResponse(sender, 403, "Forbidden", "text/plain", "Local wallpaper only");
            return;
        }

        string path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path is "/" or "/scene.html" or "/video.html" or "/scene.js")
            LauncherLog.Write("wallpaper", $"资源请求：{path}");
        if (path is "/" or "/scene.html")
        {
            ServeStaticAsset(sender, args, "index.html");
            return;
        }
        if (path == "/video.html")
        {
            ServeStaticAsset(sender, args, "video.html");
            return;
        }
        if (path == "/scene.js" || path.StartsWith("/engine/", StringComparison.OrdinalIgnoreCase))
        {
            ServeStaticAsset(sender, args, path.TrimStart('/'));
            return;
        }
        if (path is "/api/local-assets" or "/api/local-assets/")
        {
            string payload = _weAssetsDir.Length > 0
                ? "{\"ok\":true,\"roots\":[{\"id\":\"" + AssetsRootId + "\"}]}"
                : "{\"ok\":false,\"roots\":[]}";
            args.Response = CreateTextResponse(sender, 200, "OK", "application/json; charset=utf-8", payload);
            return;
        }
        if (path.StartsWith("/api/local-assets/", StringComparison.OrdinalIgnoreCase))
        {
            ServeWeLocalAsset(sender, args, path["/api/local-assets/".Length..]);
            return;
        }
        if (path.StartsWith("/project/", StringComparison.OrdinalIgnoreCase))
        {
            ServeProjectFile(sender, args, path["/project/".Length..]);
            return;
        }
        if (path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
        {
            string token = path["/media/".Length..].Trim('/');
            if (_active is { MainPath.Length: > 0 } active &&
                string.Equals(token, _mediaToken, StringComparison.OrdinalIgnoreCase))
            {
                ServeLocalFile(sender, args, active.MainPath);
            }
            else
            {
                args.Response = CreateTextResponse(sender, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            }
            return;
        }

        ServeStaticAsset(sender, args, path.TrimStart('/'));
    }

    private void ServeStaticAsset(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains("..", StringComparison.Ordinal))
        {
            args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            return;
        }
        string full = Path.Combine(_staticRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        ServeLocalFile(core, args, full, _staticRoot);
    }

    private void ServeWeLocalAsset(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args, string rest)
    {
        if (_weAssetsDir.Length == 0)
        {
            args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            return;
        }
        int slash = rest.IndexOf('/');
        string rootId = slash >= 0 ? rest[..slash] : rest;
        if (!string.Equals(rootId, AssetsRootId, StringComparison.OrdinalIgnoreCase))
        {
            args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            return;
        }
        string tail = slash >= 0 ? rest[(slash + 1)..] : string.Empty;
        if (tail.Length == 0)
        {
            args.Response = CreateTextResponse(core, 200, "OK", "application/json; charset=utf-8",
                "{\"ok\":true,\"roots\":[{\"id\":\"" + AssetsRootId + "\"}]}");
            return;
        }
        if (string.Equals(tail, "materials/index.json", StringComparison.OrdinalIgnoreCase))
        {
            string assetsDir = _weAssetsDir;
            _ = ServeResourceAsync(core, args, () =>
            {
                var names = LauncherWallpaperEngine.GetLocalAssetMaterialNames(assetsDir);
                byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { names });
                return new ResourceData(data, "application/json; charset=utf-8");
            });
            return;
        }
        string full = Path.Combine(_weAssetsDir, tail.Replace('/', Path.DirectorySeparatorChar));
        ServeLocalFile(core, args, full, _weAssetsDir);
    }

    private void ServeProjectFile(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args, string rest)
    {
        int slash = rest.IndexOf('/');
        if (slash <= 0 || _active is not { ProjectDir.Length: > 0 } active)
        {
            args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            return;
        }
        string token = rest[..slash];
        string rel = rest[(slash + 1)..];
        if (!string.Equals(token, _projectToken, StringComparison.OrdinalIgnoreCase) || rel.Length == 0)
        {
            args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
            return;
        }
        string full = Path.Combine(active.ProjectDir, rel.Replace('/', Path.DirectorySeparatorChar));
        ServeLocalFile(core, args, full, active.ProjectDir);
    }

    private sealed record ResourceData(byte[] Bytes, string Mime, string? Range = null);

    private void ServeLocalFile(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args, string filePath, string? root = null)
    {
        string? rangeHeader = null;
        try
        {
            if (args.Request.Headers.Contains("Range"))
                rangeHeader = args.Request.Headers.GetHeader("Range");
        }
        catch (COMException) { }

        _ = ServeResourceAsync(core, args, () => ReadLocalResource(filePath, rangeHeader, root));
    }

    private static ResourceData? ReadLocalResource(string filePath, string? rangeHeader, string? root)
    {
        if ((root is not null && !LauncherWallpaperEngine.IsInsideDirectory(root, filePath)) || !File.Exists(filePath))
            return null;
        using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long total = file.Length;
        if (total > MaxStaticFileBytes)
            return null;

        string mime = MimeTypes.TryGetValue(Path.GetExtension(filePath), out var type) ? type : "application/octet-stream";
        string? range = null;
        long count = total;
        if (!string.IsNullOrWhiteSpace(rangeHeader) && TryParseRange(rangeHeader, total, out long start, out long end))
        {
            count = Math.Min(end - start + 1, VideoRangeChunkBytes);
            file.Position = start;
            range = $"bytes {start}-{start + count - 1}/{total}";
        }
        var bytes = new byte[count];
        file.ReadExactly(bytes);
        return new ResourceData(bytes, mime, range);
    }

    // Access WebView2 only on the UI thread. Even small WE assets can live on slow or sleeping disks.
    private async Task ServeResourceAsync(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args,
        Func<ResourceData?> read)
    {
        int generation = _loadGeneration;
        var deferral = args.GetDeferral();
        await _resourceSlots.WaitAsync();
        try
        {
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(core, _core))
                return;
            ResourceData? resource = await Task.Run(read);
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(core, _core))
                return;
            if (resource is null)
            {
                args.Response = CreateTextResponse(core, 404, "Not Found", "text/plain; charset=utf-8", "Not found");
                return;
            }

            string headers = $"Content-Type: {resource.Mime}\r\nAccept-Ranges: bytes\r\nContent-Length: {resource.Bytes.Length}\r\nCache-Control: no-cache";
            bool partial = resource.Range is not null;
            if (partial)
                headers += $"\r\nContent-Range: {resource.Range}";
            args.Response = core.Environment.CreateWebResourceResponse(ToStream(resource.Bytes),
                partial ? 206 : 200, partial ? "Partial Content" : "OK", headers);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
            InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (_disposed || generation != _loadGeneration || !ReferenceEquals(core, _core))
                return;
            try { args.Response = CreateTextResponse(core, 500, "Internal Server Error", "text/plain; charset=utf-8", "Read failed"); }
            catch (Exception) { }
        }
        finally
        {
            _resourceSlots.Release();
            try { deferral.Complete(); } catch (Exception) { }
        }
    }

    private static bool TryParseRange(string header, long total, out long start, out long end)
    {
        start = 0;
        end = total - 1;
        if (total <= 0 || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;
        string spec = header["bytes=".Length..].Trim();
        int comma = spec.IndexOf(',');
        if (comma >= 0) spec = spec[..comma].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0) return false;
        string left = spec[..dash].Trim();
        string right = spec[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, total - suffix);
            end = total - 1;
            return true;
        }
        if (!long.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0 || start >= total)
            return false;
        if (right.Length == 0)
        {
            end = total - 1;
            return true;
        }
        if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out end) || end < start)
            return false;
        end = Math.Min(end, total - 1);
        return true;
    }

    private static CoreWebView2WebResourceResponse CreateTextResponse(
        CoreWebView2 core, int status, string reason, string contentType, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string headers = $"Content-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-cache";
        return core.Environment.CreateWebResourceResponse(ToStream(bytes), status, reason, headers);
    }

    private static IRandomAccessStream ToStream(byte[] bytes) =>
        new MemoryStream(bytes, writable: false).AsRandomAccessStream();

    private static void AddResourceFilter(CoreWebView2 core)
    {
        try
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
        }
        catch (Exception error) when (error is InvalidCastException or NotImplementedException or COMException)
        {
#pragma warning disable CS0618
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
#pragma warning restore CS0618
        }
    }

    private async Task ExecuteScriptSafeAsync(string script)
    {
        if (_disposed || _core is null)
            return;
        try
        {
            await _core.ExecuteScriptAsync(script);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void TeardownWebView()
    {
        CancelPendingSuspend();
        _webSuspended = false;
        if (_core is not null)
        {
            try
            {
                if (_resourceRequest is not null)
                    _core.WebResourceRequested -= _resourceRequest;
            }
            catch (Exception error) when (error is COMException or ObjectDisposedException) { }
            _resourceRequest = null;
            _core = null;
        }
        if (_webView is not null)
        {
            try
            {
                _webView.WebMessageReceived -= WebView_WebMessageReceived;
                _webView.NavigationStarting -= WebView_NavigationStarting;
                _webView.NavigationCompleted -= WebView_NavigationCompleted;
                _webView.CoreProcessFailed -= WebView_CoreProcessFailed;
                _webView.Close();
            }
            catch (Exception error) when (error is COMException or ObjectDisposedException) { }
            _webView = null;
        }
        WebHost.Children.Clear();
        WebHost.Opacity = 1;
        WebHost.Visibility = Visibility.Collapsed;
    }

    private static string ComputeToken(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }
}
