using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LauncherVI;

internal static class LauncherConnectionHttp
{
    internal const string DirectEdgeIpHost = RepositoryDownloadRoutes.EdgeHost;
    // SHA-256 of SubjectPublicKeyInfo (SPKI) for the dedicated CN=156.233.227.16 IP-direct TLS certificate.
    private static readonly byte[] DirectEdgeIpSpkiSha256 =
        Convert.FromHexString("2BC23E5A19C5024620534C0727986E3807CAD54C21E803572720FD9112B31FE2");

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
    {
        var handler = CreateDirectHandler();
        var (mode, address) = settings.ProxyFor(scope);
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
