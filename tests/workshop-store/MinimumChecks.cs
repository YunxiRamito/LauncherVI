using LauncherVI;

internal static class MinimumChecks
{
    internal static void Run()
    {
        static void Expect(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        var current = new Version(0, 3, 4, 5);
        foreach (var allowed in new[] { "", "0.3", "0.3.4", "0.3.4.5", "0.2.99.99" })
            Expect(LauncherVersionRequirement.Allows(allowed, current), $"Expected compatibility with '{allowed}'");
        foreach (var blocked in new[] { "0.3.4.6", "0.3.10", "1", "0..4", "1.2.3.4.5", "v0.1", "-1.0", "1.+1", "0.3-beta" })
            Expect(!LauncherVersionRequirement.Allows(blocked, current), $"Unexpected compatibility with '{blocked}'");
        Expect(LauncherVersionRequirement.Allows("1.0.0.0", new Version(1, 0)), "Missing components should be zero");

        const string catalog = """
            {"items":[
              {"id":"legacy","kind":"plugin"},
              {"id":"bad","kind":"plugin","minLauncherVersion":1},
              {"id":"plugin","kind":"plugin","minLauncherVersion":"999.0"},
              {"id":"mod","kind":"mod","minLauncherVersion":"999.0"},
              {"id":"prefixed","kind":"plugin","minLauncherVersion":"v0.3.4.5"}
            ]}
            """;
        var items = LauncherWorkshopCatalogParser.ParseExtensionsJson(catalog).Items;
        Expect(items[0].MinLauncherVersion == "", "A legacy entry has no declared minimum");
        Expect(items[4].MinLauncherVersion == "0.3.4.5", "Normalize version prefixes at the catalog boundary");
        Expect(!LauncherVersionRequirement.Allows(items[1].MinLauncherVersion), "Wrong JSON type must not bypass the gate");
        var plugin = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(items[2], null, null, default)
            .GetAwaiter().GetResult();
        Expect(!plugin.Ok && plugin.Message.Contains("999.0"), "Plugin gate must precede package lookup");
        var mod = LauncherWorkshopStore.SyncModAcrossReposAsync(items[3],
            [new ModTargetBuild("demo/mod", "1", "build", "unused")], [], null, default).GetAwaiter().GetResult();
        Expect(!mod.Ok && mod.Summary.Contains("999.0") && mod.FailedCount == 1, "Mod gate must precede package lookup");

        const string themes = """
            {"schemaVersion":1,"packs":[{
              "id":"vice-sunset","displayName":"Vice Sunset","gameVariant":"vi","version":"1.0.0",
              "sizeBytes":1024,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "url":"theme-packs/vice-sunset/1.0.0/vice-sunset.vitheme","minLauncherVersion":"999.0"
            }]}
            """;
        var origin = new Uri("https://dl.ramirinko.top/theme-packs/themes.json");
        var themesCatalog = LauncherThemeCatalog.Parse(themes, origin);
        var theme = LauncherWorkshopCatalogParser.MergeWithThemes([], new Dictionary<string, int>(), themesCatalog).Single();
        Expect(theme.MinLauncherVersion == "999.0", "The workshop must preserve the theme minimum");
        using var http = new HttpClient(new NoNetworkHandler());
        var client = new LauncherThemeCatalogClient(http, origin.AbsoluteUri);
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            client.DownloadAsync(theme.ThemeEntry!, directory, null, default).GetAwaiter().GetResult();
            throw new InvalidOperationException("Incompatible theme download was not rejected");
        }
        catch (LauncherThemeDownloadException error) when (error.Failure == LauncherThemeDownloadFailure.IncompatibleLauncher)
        {
            Expect(!Directory.Exists(directory), "The gate must run before staging a theme");
        }
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No network access expected");
    }
}
