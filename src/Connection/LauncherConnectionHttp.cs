using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LauncherVI;

internal static class LauncherConnectionHttp
{
    internal const string DirectEdgeIpHost = RepositoryDownloadRoutes.EdgeHost;
    // SHA-256 of SubjectPublicKeyInfo (SPKI) for the dedicated CN=156.233.227.16 IP-direct TLS certificate.
    private static readonly byte[] DirectEdgeIpSpkiSha256 =
        Convert.FromHexString("2BC23E5A19C5024620534C0727986E3807CAD54C21E803572720FD9112B31FE2");

    private sealed record CachedClient(LauncherProxyMode Mode, string Address, HttpClient Client);

    private static readonly Lazy<HttpClient> SharedDirectGuarded = new(() => CreatePooledClient(null, guarded: true));
    private static readonly Lazy<HttpClient> SharedDirectUnguarded = new(() => CreatePooledClient(null, guarded: false));
    private static readonly ConcurrentDictionary<(LauncherNetworkScope Scope, bool Guarded, bool Catalog), CachedClient> SharedScoped = new();

    private static HttpClient CreatePooledClient((LauncherProxyMode Mode, Uri? Address)? proxy, bool guarded)
    {
        var handler = CreateDirectHandler();
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        handler.PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1);
        if (proxy is { Mode: not LauncherProxyMode.Disabled } p)
        {
            handler.Proxy = new AnonymousProxy(p.Mode == LauncherProxyMode.System
                ? WebRequest.GetSystemWebProxy()
                : new WebProxy(p.Address!));
            handler.UseProxy = true;
        }
        HttpMessageHandler pipeline = guarded ? OnlineOperation.Guard(handler) : handler;
        return new HttpClient(pipeline, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static HttpClient GetSharedDirectClient(bool guarded = true) =>
        guarded ? SharedDirectGuarded.Value : SharedDirectUnguarded.Value;

    /// <summary>
    /// Returns a pooled <see cref="HttpClient"/> scoped to proxy settings. Callers must NOT dispose it
    /// and should enforce per-request deadlines using a linked <see cref="CancellationToken"/>.
    /// </summary>
    internal static HttpClient GetSharedClient(LauncherConnectionSettings settings, LauncherNetworkScope scope, bool guarded = true)
    {
        var (mode, address) = settings.ProxyFor(scope);
        if (mode == LauncherProxyMode.Disabled)
            return GetSharedDirectClient(guarded);

        string addressKey = address?.AbsoluteUri ?? string.Empty;
        var slot = (scope, guarded, Catalog: false);
        if (SharedScoped.TryGetValue(slot, out var existing) &&
            existing.Mode == mode &&
            string.Equals(existing.Address, addressKey, StringComparison.Ordinal))
        {
            return existing.Client;
        }

        var next = new CachedClient(mode, addressKey, CreatePooledClient((mode, address), guarded));
        SharedScoped[slot] = next;
        return next.Client;
    }

    // Catalog compression and its size cap must not affect package ranges or account requests.
    internal static HttpClient GetWorkshopCatalogClient(LauncherConnectionSettings settings)
    {
        var slot = (Scope: LauncherNetworkScope.PublicWebsite, Guarded: true, Catalog: true);
        var (mode, address) = settings.ProxyFor(slot.Scope);
        string key = address?.AbsoluteUri ?? "";
        lock (SharedScoped)
        {
            if (SharedScoped.TryGetValue(slot, out var cached) && cached.Mode == mode && cached.Address == key)
                return cached.Client;
            var handler = CreateHandler((mode, address));
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate;
            handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
            var client = new CatalogHttpClient(OnlineOperation.Guard(handler))
                { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 8 * 1024 * 1024 };
            SharedScoped[slot] = new CachedClient(mode, key, client);
            return client;
        }
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken cancellation)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
            throw new HttpRequestException($"Response body exceeds limit ({declared} > {maxBytes}).");
        await using var stream = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var buffer = new MemoryStream(content.Headers.ContentLength is > 0 and <= 1024 * 1024
            ? (int)content.Headers.ContentLength.Value
            : 4096);
        var chunk = new byte[Math.Min(16384, maxBytes)];
        long total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellation).ConfigureAwait(false);
            if (read <= 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new HttpRequestException($"Response body exceeds limit ({maxBytes} bytes).");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken cancellation)
    {
        byte[] bytes = await ReadBoundedBytesAsync(content, maxBytes, cancellation).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static SocketsHttpHandler CreateDirectHandler()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            // 长连 SSE / API 通道保持 HTTP/2 活跃心跳，减少 NAT / 代理 / CDN 静默断链。
            KeepAlivePingDelay = TimeSpan.FromSeconds(25),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        };
        ConfigurePinnedEdgeTls(handler);
        return handler;
    }

    internal static void ConfigurePinnedEdgeTls(SocketsHttpHandler handler)
    {
        handler.SslOptions.RemoteCertificateValidationCallback = ValidatePinnedEdgeCertificate;
    }

    internal static bool ValidatePinnedEdgeCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None)
            return true;
        if (sender is SslStream ssl &&
            string.Equals(ssl.TargetHostName, DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase) &&
            certificate is not null)
        {
            byte[] spki;
            if (certificate is X509Certificate2 cert2)
            {
                spki = cert2.PublicKey.ExportSubjectPublicKeyInfo();
            }
            else
            {
                using var temp = new X509Certificate2(certificate);
                spki = temp.PublicKey.ExportSubjectPublicKeyInfo();
            }
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(spki), DirectEdgeIpSpkiSha256);
        }
        return false;
    }

    internal static SocketsHttpHandler CreateHandler(LauncherConnectionSettings settings, LauncherNetworkScope scope)
        => CreateHandler(settings.ProxyFor(scope));

    internal static SocketsHttpHandler CreateHandler((LauncherProxyMode Mode, Uri? Address) proxy)
    {
        var handler = CreateDirectHandler();
        var (mode, address) = proxy;
        if (mode == LauncherProxyMode.Disabled)
            return handler;
        handler.Proxy = new AnonymousProxy(mode == LauncherProxyMode.System
            ? WebRequest.GetSystemWebProxy()
            : new WebProxy(address!));
        handler.UseProxy = true;
        return handler;
    }

    // This is opt-in for known anonymous site calls, never the default for account traffic.
    internal static bool IsPublicWebsiteRequest(HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment) || request.Headers.Host is not null ||
            request.Headers.Contains("Authorization") || request.Headers.Contains("Proxy-Authorization") ||
            request.Headers.Contains("Cookie"))
            return false;

        bool allowedOrigin = uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or DirectEdgeIpHost or "launcher.vi.ramirinko.top";
        bool localFixture = uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && !uri.IsDefaultPort;
        if (!(allowedOrigin || localFixture))
            return false;

        // Bearer-token exchanges, sessions and account/console endpoints may not opt into this transport.
        string path = uri.AbsolutePath;
        if (path.StartsWith("/api/launcher/auth", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/account", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/console", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/launcher/personal", StringComparison.OrdinalIgnoreCase))
            return false;

        if (request.Content is not null)
            return false;
        if (request.Method == HttpMethod.Post)
            return uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or DirectEdgeIpHost && path == "/api/traffic" && string.IsNullOrEmpty(uri.Query);
        if (request.Method != HttpMethod.Get)
            return false;
        return (uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or DirectEdgeIpHost && path == "/api/content" && uri.Query.Length <= 64) ||
            (uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or DirectEdgeIpHost && path == "/api/traffic" && uri.Query == "?scope=combined") ||
            (uri.Host == "launcher.vi.ramirinko.top" && path == "/api/launcher/config" && string.IsNullOrEmpty(uri.Query));
    }

    private sealed class AnonymousProxy(IWebProxy inner) : IWebProxy
    {
        // In particular, never forward ambient Windows/domain credentials to a mirror or proxy.
        public ICredentials? Credentials
        {
            get => null;
            set { if (value is not null) throw new NotSupportedException("Proxy credentials are not supported."); }
        }

        public Uri? GetProxy(Uri destination) => destination.IsLoopback ? destination : inner.GetProxy(destination);
        public bool IsBypassed(Uri host) => host.IsLoopback || inner.IsBypassed(host);
    }
}
