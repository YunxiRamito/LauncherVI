using System.Net.Http;

namespace LauncherVI;

internal static class LauncherBenchmarkCollector
{
    public static string SanitizeErrorSummary(string text) => text;
}

internal static class LauncherConnectionHttp
{
    public static Func<HttpMessageHandler> Create { get; set; } = () => new CaptureHandler();
    public static HttpMessageHandler CreateHandler(object settings, LauncherNetworkScope scope) => Create();
    public static HttpClient GetSharedClient(object settings, LauncherNetworkScope scope, bool guarded = true) =>
        new(Create(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    public static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken cancellation)
    {
        byte[] bytes = await content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        if (bytes.Length > maxBytes)
            throw new HttpRequestException($"Response body exceeds limit ({bytes.Length} > {maxBytes}).");
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
}

internal static class LauncherConnectionRuntime
{
    public static object Settings => new();
}

internal enum LauncherNetworkScope { PublicWebsite }
internal static class LauncherBuildInfo
{
    public const string DisplayVersion = "1.2.3";
}
