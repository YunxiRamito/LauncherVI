using System.Net.Http;

namespace LauncherVI.Engine;

/// <summary>
/// Shared HTTP client for every engine (cloud archive, GitHub, release downloads).
/// The 连接 page owns the proxy configuration, so engines must not build their own
/// handlers — they reuse <see cref="LauncherConnectionHttp"/> and the Download scope,
/// which keeps the "no ambient credentials to a mirror" rule in one place.
/// </summary>
internal static class LauncherHttpAccess
{
    private static readonly object Gate = new();
    private static HttpClient? _client;
    private static string _signature = string.Empty;
    private static HttpClient? _packageClient;
    private static string _packageSignature = string.Empty;

    /// <summary>
    /// 代理是在 连接 页改的，但 HttpClient/Handler 建一次就吃定了当时的代理。
    /// 这里按"当前代理设置"留签名，设置变了就换一个新 client（旧的不 Dispose，
    /// 可能还有请求挂在上面；每次改设置漏一个 client 可接受）。
    /// </summary>
    internal static HttpClient Client => GetClient(ref _client, ref _signature, allowRedirects: true);

    // Only workshop and theme package bodies are pinned to the original origin.
    internal static HttpClient PackageClient => GetClient(ref _packageClient, ref _packageSignature, allowRedirects: false);

    private static HttpClient GetClient(ref HttpClient? client, ref string signature, bool allowRedirects)
    {
        string current = Signature();
        lock (Gate)
        {
            if (client is null || !string.Equals(signature, current, StringComparison.Ordinal))
            {
                client = Build(allowRedirects);
                signature = current;
            }
            return client;
        }
    }

    private static string Signature()
    {
        try
        {
            var (downloadMode, downloadAddress) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
            return $"{downloadMode}|{downloadAddress}";
        }
        catch (Exception error) when (error is InvalidOperationException or NullReferenceException)
        {
            return "unavailable";
        }
    }

    private static HttpClient Build(bool allowRedirects)
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download);
        handler.AllowAutoRedirect = allowRedirects;
        handler.MaxAutomaticRedirections = 6;
        handler.AutomaticDecompression = System.Net.DecompressionMethods.GZip
            | System.Net.DecompressionMethods.Deflate
            | System.Net.DecompressionMethods.Brotli;
        handler.ConnectTimeout = TimeSpan.FromSeconds(15);
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);

        var guarded = OnlineOperation.Guard(handler);
        HttpClient client = allowRedirects ? new HttpClient(guarded) : new CatalogHttpClient(guarded);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
        return client;
    }
}
