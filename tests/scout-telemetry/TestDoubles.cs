namespace LauncherVI;

internal static class LauncherBenchmarkCollector
{
    public static string SanitizeErrorSummary(string text) => text;
}

internal static class LauncherConnectionHttp
{
    public static Func<HttpMessageHandler> Create { get; set; } = () => new CaptureHandler();
    public static HttpMessageHandler CreateHandler(object settings, LauncherNetworkScope scope) => Create();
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
