namespace LauncherVI;

internal static class LauncherSingleInstance
{
    internal static bool NotificationProbe => false;
}

internal static class LauncherAccountClient
{
    internal static string? CurrentAccessToken { get; set; }
    internal static TimeSpan TokenRemaining => TimeSpan.FromHours(1);
}

internal static class LauncherSiteRoutes
{
    internal static IReadOnlyList<Uri> OrderedWorkshopOrigins(Uri primary) =>
        [new("https://vi.ramirinko.cc"), new("https://vix.ramirinko.top"), primary];
}

internal static class LauncherData
{
    internal static Func<HttpRequestMessage, byte[]> Respond { get; set; } = _ => throw new InvalidOperationException();
    internal static Task<byte[]> RequestAsync(HttpRequestMessage request, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Respond(request));
    }
}
