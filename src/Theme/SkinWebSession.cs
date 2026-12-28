using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace LauncherVI;

/// <summary>Owns one untrusted background. Never share the profile or bindings of the built-in player.</summary>
internal sealed class SkinWebSession : IDisposable
{
    private readonly Grid _host;
    private readonly string _root;
    private readonly string _entry;
    private readonly SkinWebDocument _document;
    private readonly SkinWebBridge _bridge;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _resources = new(2);
    private readonly TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SkinBrowserProfile? _profile;
    private WebView2? _view;
    private bool _disposed, _served, _paused, _ready, _failed;
    private string? _pendingContext;
    private Task<BitmapImage?>? _capture;
    private long _messageWindow;
    private int _messages, _outstanding;
    internal event Action<string>? NavigationRequested;
    internal event Action? Failed;

    internal SkinWebSession(Grid host, string root, string entry, IEnumerable<string> assets, string page, bool dark, SkinWebBridge bridge)
    {
        _host = host;
        _root = root;
        _entry = entry;
        _document = new SkinWebDocument(entry, assets, page, dark);
        _bridge = bridge;
    }

    internal async Task StartAsync()
    {
        var token = _lifetime.Token;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
            throw new InvalidOperationException("A shared WebView2 environment override is active.");

        var profile = _profile = new SkinBrowserProfile(Path.Combine(LauncherPaths.DataDir, "skin-browser"));
        var options = new CoreWebView2EnvironmentOptions
        {
            ExclusiveUserDataFolderAccess = true,
            AreBrowserExtensionsEnabled = false,
            AdditionalBrowserArguments = "--disable-background-networking --disable-quic --disable-sync " +
                "--host-resolver-rules=\"MAP * ~NOTFOUND\" --force-webrtc-ip-handling-policy=disable_non_proxied_udp"
        };
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(string.Empty, profile.Folder, options);
        if (_disposed) return;
        if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.UserDataFolder))
                .Equals(profile.Folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The runtime redirected the skin profile.");
        var controller = environment.CreateCoreWebView2ControllerOptions();
        controller.IsInPrivateModeEnabled = true;

        var view = _view = new WebView2
        {
            IsTabStop = false, IsHitTestVisible = false, Opacity = 0,
            DefaultBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0)
        };
        _host.Children.Add(view);
        await view.EnsureCoreWebView2Async(environment, controller);
        token.ThrowIfCancellationRequested();
        var core = view.CoreWebView2 ?? throw new InvalidOperationException("WebView unavailable.");
        if (!core.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException("Private mode unavailable.");

        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
        core.IsMuted = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        core.ClientCertificateRequested += (_, e) => { e.Cancel = true; e.Handled = true; };
        ulong? navigationId = null;
        core.NavigationStarting += (_, e) =>
        {
            if (_disposed || navigationId is not null || e.Uri != _document.Url || e.IsRedirected) e.Cancel = true;
            else navigationId = e.NavigationId;
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (navigationId == e.NavigationId && !e.IsSuccess && !_ready) Fail();
        };
        core.ProcessFailed += (_, _) => Fail();
        core.WebMessageReceived += (_, e) => Receive(e);
        // Older runtimes without all-source interception fail closed instead of weakening this filter.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += Request;

        // Only intercepted replies can load. The bootstrap checks the resulting offline state and
        // opaque origin before it writes any theme HTML. No author-controlled subframes are allowed.
        await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
        token.ThrowIfCancellationRequested();
        await core.CallDevToolsProtocolMethodAsync("Network.emulateNetworkConditions",
            """{"offline":true,"latency":0,"downloadThroughput":-1,"uploadThroughput":-1}""");
        token.ThrowIfCancellationRequested();
        core.Navigate(_document.Url);
        if (!await _firstFrame.Task.WaitAsync(token))
            throw new InvalidOperationException("The isolated renderer did not start.");
        SendContext();
    }

    internal void Reveal(bool animate)
    {
        if (_disposed || _view is null) return;
        _view.Opacity = 1;
        if (animate) SkinMotionEffects.FadeInArtwork(_view);
    }

    internal void UpdateContext(string page, bool dark, bool paused)
    {
        if (_disposed || _failed || !_document.IsHtml) return;
        _pendingContext = SkinWebDocument.ContextMessage(page, dark, paused);
        SendContext();
    }

    private void SendContext()
    {
        if (!_ready || _paused || _failed || _pendingContext is null || _view?.CoreWebView2 is not { } core) return;
        try
        {
            core.PostWebMessageAsJson(_pendingContext);
            _pendingContext = null;
        }
        catch (Exception) { Fail(); }
    }

    // Only capture the untrusted artwork, never the shell, account data, or desktop.
    internal async Task<BitmapImage?> CaptureFrameAsync()
    {
        if (_disposed || !_ready || _paused || _failed || _view?.CoreWebView2 is not { } core) return null;
        var pending = _capture ??= CaptureAsync(core);
        try { return await pending; }
        finally { if (ReferenceEquals(pending, _capture)) _capture = null; }
    }

    private async Task<BitmapImage?> CaptureAsync(CoreWebView2 core)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
            if (_disposed || stream.Size is 0 or > 16 * 1024 * 1024) return null;
            stream.Seek(0);
            var image = new BitmapImage { AutoPlay = false, DecodePixelWidth = 1440 };
            await image.SetSourceAsync(stream);
            return _disposed ? null : image;
        }
        catch (Exception) { return null; }
    }

    private void Receive(CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || _paused || _failed) return;
        try
        {
            long now = Environment.TickCount64;
            if (now - _messageWindow >= 1000) { _messageWindow = now; _messages = 0; }
            if (++_messages > 32) { Fail(); return; }
            string? result = _bridge.Accept(_document.Url, args.Source, args.WebMessageAsJson, now, _ready);
            switch (result)
            {
                case null: return;
                case "failed": Fail(); return;
                case "ready": _ready = true; _firstFrame.TrySetResult(true); return;
                default: NavigationRequested?.Invoke(result); return;
            }
        }
        catch (Exception) { Fail(); }
    }

    private void Fail()
    {
        if (_disposed || _failed) return;
        _failed = true;
        _firstFrame.TrySetResult(false);
        // Closing WebView2 from inside a browser callback can re-enter its window procedure.
        if (_ready) _host.DispatcherQueue.TryEnqueue(() => { if (!_disposed) Failed?.Invoke(); });
    }

    private void Request(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args)
    {
        try
        {
            // Default-deny even when the view is disposed during an asynchronous disk read.
            args.Response = Reply(core, 403, "Forbidden", SkinWebDocument.CommonHeaders, []);
            if (_disposed || _paused || _failed || _outstanding >= 128) return;
            var request = args.Request;
            bool document = args.ResourceContext == CoreWebView2WebResourceContext.Document;
            string path;
            if (document)
            {
                if (_served || request.Method != "GET" || request.Uri != _document.Url) return;
                _served = true;
                path = _entry;
            }
            else if (!_document.TryResource(request.Method, request.Uri, out path)) return;
            var range = !document && request.Headers.Contains("Range") ? request.Headers.GetHeader("Range") : null;
            _ = SupplyAsync(core, args, args.GetDeferral(), path, document, range);
        }
        catch (Exception) { Fail(); }
    }

    private static CoreWebView2WebResourceResponse Reply(CoreWebView2 core, int status, string reason, string headers, byte[] bytes) =>
        core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false).AsRandomAccessStream(),
            status, reason, headers + (headers.EndsWith("\r\n", StringComparison.Ordinal) ? "" : "\r\n") +
            $"Content-Length: {bytes.Length}");

    private async Task SupplyAsync(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args,
        Windows.Foundation.Deferral deferral, string path, bool document, string? range)
    {
        var token = _lifetime.Token;
        _outstanding++;
        try
        {
            await _resources.WaitAsync(token);
            try
            {
                var resource = await Task.Run(() => Read(path, document, range), token);
                if (_disposed || _paused || _failed) return;
                args.Response = Reply(core, resource.Partial ? 206 : 200, resource.Partial ? "Partial Content" : "OK",
                    resource.Headers, resource.Bytes);
            }
            finally { _resources.Release(); }
        }
        catch (Exception) { if (document) Fail(); }
        finally
        {
            _outstanding--;
            try { deferral.Complete(); }
            catch (Exception) { Fail(); }
        }
    }

    private (byte[] Bytes, string Headers, bool Partial) Read(string path, bool document, string? range)
    {
        if (document && !_document.IsHtml) return (_document.BuildPage(null), _document.DocumentHeaders, false);
        using var stream = LauncherSkinValidation.OpenResource(_root, path);
        long size = stream.Length;
        if (document && size > SkinWebDocument.HtmlLimit) throw new InvalidDataException("Skin HTML too large.");
        int count = checked((int)size);
        string headers = SkinWebDocument.CommonHeaders +
            $"Content-Type: {SkinWebDocument.Mime(path)}\r\nAccess-Control-Allow-Origin: *\r\nAccept-Ranges: bytes";
        if (range is not null)
        {
            if (!SkinWebDocument.TryRange(range, size, out long start, out count))
                throw new InvalidDataException("Invalid range.");
            stream.Position = start;
            headers += $"\r\nContent-Range: bytes {start}-{start + count - 1}/{size}";
        }
        var bytes = new byte[count];
        stream.ReadExactly(bytes);
        if (document) return (_document.BuildPage(bytes), _document.DocumentHeaders, false);
        return (bytes, headers, range is not null);
    }

    internal async Task SetPausedAsync(bool pause)
    {
        if (_disposed || _paused == pause) return;
        _paused = pause;
        if (!_ready || _view?.CoreWebView2 is not { } core) throw new InvalidOperationException("Renderer not ready.");
        if (pause)
        {
            _view.Visibility = Visibility.Collapsed;
            bool suspended = await core.TrySuspendAsync();
            if (_disposed) return;
            if (!_paused) core.Resume();
            else if (!suspended) throw new InvalidOperationException("Cannot suspend the renderer.");
        }
        else
        {
            core.Resume();
            _view.Visibility = Visibility.Visible;
            SendContext();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _firstFrame.TrySetCanceled();
        if (_view is { } view)
        {
            _view = null;
            _host.Children.Remove(view);
            try { view.Close(); }
            catch (Exception) { /* Browser process may have already stopped. */ }
        }
        _profile?.Dispose();
        _profile = null;
    }
}
