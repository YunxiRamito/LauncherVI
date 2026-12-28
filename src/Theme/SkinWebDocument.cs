using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

/// <summary>A single disposable origin. Request URLs are keys, never file paths.</summary>
internal sealed class SkinWebDocument
{
    internal const int HtmlLimit = 4 * 1024 * 1024;
    private const int RangeChunk = 2 * 1024 * 1024;
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly string _entry;
    private readonly string _page;
    private readonly bool _dark;
    private readonly string _origin = "https://skin-" + Guid.NewGuid().ToString("N") + ".invalid";
    internal string Url { get; }
    internal bool IsHtml => Mime(_entry) == "text/html";

    internal SkinWebDocument(string entry, IEnumerable<string> assets, string page, bool dark)
    {
        _entry = entry;
        _page = page;
        _dark = dark;
        Url = IsHtml ? Address(entry) : _origin + "/__launcher_background__";
        // No directory mapping. In particular, the manifest, layout, other HTML pages, and their
        // containing folder never become visible to a theme script.
        if (IsHtml)
        {
            foreach (var path in assets)
                if (Mime(path) is not (null or "text/html"))
                    _paths.TryAdd(Address(path), path);
        }
        else if (IsMovie(entry) || IsImage(entry))
            _paths.Add(Address(entry), entry);
        else throw new InvalidDataException("Unknown skin background type.");
    }

    internal static string? StillImage(IReadOnlyDictionary<string, string> paths, string page, bool dark = false,
        bool playGif = true)
    {
        for (var key = page; key.Length > 0;)
        {
            if (paths.TryGetValue(key, out var path) && IsImage(path)) return path;
            int dot = key.LastIndexOf('.');
            if (dot < 0) break;
            key = key[..dot];
        }
        // An active default GIF is itself the native playback surface. A mode-specific still
        // must not replace it except during reduced motion or as the fallback for web content.
        if (playGif && !paths.ContainsKey(page) && !paths.ContainsKey(page.Split('.')[0]) &&
            paths.TryGetValue("default", out var gif) && Mime(gif) == "image/gif") return gif;
        if (paths.TryGetValue(dark ? "default.dark" : "default.light", out var poster)) return poster;
        return paths.TryGetValue("default", out var fallback) && IsImage(fallback) ? fallback : null;
    }

    internal static bool IsMovie(string path) => Mime(path) is "video/mp4" or "video/webm";
    internal static bool IsImage(string path) => Mime(path)?.StartsWith("image/", StringComparison.Ordinal) == true;

    internal static string? Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html",
        ".js" => "text/javascript",
        ".css" => "text/css",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".webm" => "video/webm",
        ".mp4" => "video/mp4",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        _ => null
    };

    private string Address(string relative) =>
        _origin + "/" + string.Join("/", relative.Split('/').Select(Uri.EscapeDataString));

    internal bool TryResource(string method, string uri, out string path)
    {
        if (method == "GET" && _paths.TryGetValue(uri, out var found))
        {
            path = found;
            return true;
        }
        path = string.Empty;
        return false;
    }

    internal const string CommonHeaders = "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
        "X-DNS-Prefetch-Control: off\r\nX-Content-Type-Options: nosniff\r\n";

    // HTTP-level sandboxing is intentional. A meta tag cannot enforce sandbox or frame-ancestors.
    // The opaque document can fetch only exact, declared resources at its own one-use host.
    internal string DocumentHeaders =>
        CommonHeaders + "Content-Type: text/html; charset=utf-8\r\n" +
        "Permissions-Policy: camera=(), microphone=(), geolocation=(), display-capture=(), payment=(), midi=(), " +
        "serial=(), usb=(), bluetooth=(), gamepad=(), clipboard-read=(), clipboard-write=(), fullscreen=()\r\n" +
        "Content-Security-Policy: sandbox allow-scripts; default-src 'none'; base-uri 'none'; form-action 'none'; " +
        "frame-ancestors 'none'; frame-src 'none'; child-src 'none'; worker-src 'none'; object-src 'none'; " +
        "manifest-src 'none'; " +
        $"script-src 'unsafe-inline' {_origin}; style-src 'unsafe-inline' {_origin}; img-src {_origin}; " +
        $"media-src {_origin}; font-src {_origin}; connect-src {_origin}";

    internal static bool TryRange(string header, long length, out long start, out int count)
    {
        start = 0;
        count = 0;
        if (length is <= 0 or > 64L * 1024 * 1024 || header.Length is < 8 or > 64 ||
            !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        ReadOnlySpan<char> span = header.AsSpan(6);
        int dash = span.IndexOf('-');
        if (dash < 0) return false;
        long end = length - 1;
        if (dash == 0)
        {
            if (!long.TryParse(span[1..], NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, length - suffix);
        }
        else
        {
            if (!long.TryParse(span[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out start) || start >= length)
                return false;
            if (dash + 1 < span.Length && !long.TryParse(span[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out end))
                return false;
        }
        if (end < start) return false;
        count = (int)Math.Min(Math.Min(end, length - 1) - start + 1, RangeChunk);
        return true;
    }

    // A rendering budget only. Do not expose the reason for suspension (game, battery, focus, etc.).
    private static int FpsHint(string page, bool paused) => paused ? 0 : page == "home" ? 30 : 12;

    internal static string ContextMessage(string page, bool dark, bool paused = false) =>
        JsonSerializer.Serialize(new { type = "launcher-skin-context", page, dark, fpsHint = FpsHint(page, paused) });

    internal byte[] BuildPage(byte[]? entryBytes)
    {
        string markup;
        if (IsHtml)
        {
            if (entryBytes is not { Length: > 0 and <= HtmlLimit }) throw new InvalidDataException("Invalid skin HTML size.");
            markup = new UTF8Encoding(false, true).GetString(entryBytes).TrimStart('\uFEFF');
        }
        else
        {
            var url = Address(_entry);
            var media = IsMovie(_entry) ? $"<video muted loop autoplay playsinline src=\"{url}\"></video>"
                : $"<img alt=\"\" src=\"{url}\">";
            markup = "<style>html,body{margin:0;overflow:hidden}img,video{display:block;width:100vw;height:100vh;object-fit:cover}</style>" + media;
        }

        // Inject no author markup before the checks pass. JSON's default HTML escaping prevents a literal
        // script closing tag, including one inside a comment, from escaping the bootstrap. Parser-time write
        // preserves normal relative URLs, HTML script order, DOM, Canvas and module execution.
        string page = $$"""
            <!doctype html><meta charset="utf-8">
            <script>
            (() => {
              'use strict';
              const post = window.chrome.webview.postMessage.bind(window.chrome.webview);
              const fail = () => post('failed');
              if (self !== top || self.origin !== 'null' || navigator.onLine !== false) return fail();
              try {
                for (const api of ['RTCPeerConnection','webkitRTCPeerConnection','RTCIceTransport','RTCDataChannel',
                                   'WebSocket','WebSocketStream','WebTransport','EventSource','Worker','SharedWorker',
                                   'BroadcastChannel','open','showOpenFilePicker','showSaveFilePicker','showDirectoryPicker']) {
                  Object.defineProperty(self, api, { value:undefined, configurable:false, writable:false });
                  if (self[api] !== undefined) return fail();
                }
                let page = {{JsonSerializer.Serialize(_page)}};
                let dark = {{(_dark ? "true" : "false")}};
                let fpsHint = {{FpsHint(_page, false)}};
                const targets = new Set(['home','database','workshop','settings']);
                let last = -Infinity;
                function navigate(next) {
                  const now = performance.now();
                  if (!targets.has(next) || now - last < 3000) return;
                  last = now;
                  post('navigate:' + next);
                }
                Object.defineProperty(self,'launcherSkin',{value:Object.freeze({
                  get page() { return page; }, get dark() { return dark; }, get fpsHint() { return fpsHint; }, navigate
                })});
                document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
                window.chrome.webview.addEventListener('message', ({data}) => {
                  if (data?.type !== 'launcher-skin-context' || typeof data.page !== 'string' ||
                      typeof data.dark !== 'boolean' || ![0,12,30].includes(data.fpsHint) ||
                      (page === data.page && dark === data.dark && fpsHint === data.fpsHint)) return;
                  page = data.page;
                  dark = data.dark;
                  fpsHint = data.fpsHint;
                  document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
                  dispatchEvent(new CustomEvent('launchercontextchange', {detail:Object.freeze({page,dark,fpsHint})}));
                });
                addEventListener('online',fail,{once:true});
                addEventListener('DOMContentLoaded',() => {
                  const ready = () => requestAnimationFrame(() => requestAnimationFrame(() => post('ready')));
                  if ({{(IsHtml ? "true" : "false")}}) return ready();
                  const media = document.querySelector('video,img');
                  if (!media || media.error) return fail();
                  media.addEventListener('error',fail,{once:true});
                  if (media.tagName === 'IMG') {
                    if (media.complete) return media.naturalWidth ? ready() : fail();
                    media.addEventListener('load',ready,{once:true});
                  } else {
                    media.muted = true;
                    if (media.readyState >= 2) ready();
                    else media.addEventListener('loadeddata',ready,{once:true});
                    media.play().catch(fail);
                  }
                },{once:true});
                document.write({{JsonSerializer.Serialize(markup)}});
              } catch { fail(); }
            })();
            </script>
            """;
        return Encoding.UTF8.GetBytes(page);
    }
}

/// <summary>The only author-to-host operation is a request for a known primary page.</summary>
internal sealed class SkinWebBridge
{
    private long? _lastNavigation;
    internal string? Accept(string documentUrl, string source, string json, long nowMilliseconds, bool ready)
    {
        if (source != documentUrl || json.Length is < 3 or > 64) return null;
        // Fixed wire strings avoid arbitrary JSON object graphs, URLs, command names and arguments.
        if (json == "\"failed\"") return "failed";
        if (json == "\"ready\"") return ready ? null : "ready";
        if (!ready || (_lastNavigation is { } last && nowMilliseconds - last < 3000)) return null;
        var page = json switch
        {
            "\"navigate:home\"" => "home",
            "\"navigate:database\"" => "database",
            "\"navigate:workshop\"" => "workshop",
            "\"navigate:settings\"" => "settings",
            _ => null
        };
        if (page is not null) _lastNavigation = nowMilliseconds;
        return page;
    }
}
