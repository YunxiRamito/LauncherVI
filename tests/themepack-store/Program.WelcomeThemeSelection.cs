using System.Text.Json;

namespace LauncherVI;

internal static partial class Program
{
    private static async Task CheckWelcomeThemeSelectionAsync(string root)
    {
        const string classic = LauncherThemeCatalog.DefaultUrl, modern = LauncherCatalogRoutes.ThemeV2Url;
        static LauncherThemeCatalog Feed(string origin, int schema = 2, string version = "1", char hash = 'a',
            string min = "", string file = "demo") =>
            LauncherThemeCatalog.Parse(JsonSerializer.Serialize(new { packs = new[] { new
            {
                id = "demo", displayName = "Demo", gameVariant = "vi", themeSchema = schema, version,
                sizeBytes = 10, sha256 = new string(hash, 64), minLauncherVersion = min,
                url = $"theme-packs/demo/{version}/{file}.vitheme"
            } } }), new Uri(origin));

        var selection = new WelcomeThemeSelection();
        var partial = LauncherThemeCatalog.Merge(null, Feed(modern));
        var skin = partial.Packs.Single();
        void SelectSkin()
        {
            selection.Refresh(partial, []);
            selection.SetApply(skin, true);
            var plan = selection.Confirm([], classic);
            Assert(plan.Downloads.Single() == skin && plan.ApplyId == "demo", "select v2 on a partial result");
        }

        SelectSkin();
        var unchanged = LauncherThemeCatalog.Merge(LauncherThemeCatalog.Parse("""{"packs":[]}""", new Uri(classic)), Feed(modern));
        selection.Refresh(unchanged, []);
        var kept = selection.Confirm([], classic);
        Assert(kept.Downloads.Single() == unchanged.Packs.Single() && kept.ApplyId == "demo",
            "retry keeps the same package and uses fresh metadata");
        Assert(selection.Confirm([], "https://other.invalid/themes.json") is { Downloads.Count: 0, ApplyId: null } &&
            !selection.Selected("demo") && selection.Apply is null,
            "a new configured source cannot reuse a previous selection");
        SelectSkin();
        Assert(selection.Confirm([SoundSource("demo")], classic) is { Downloads.Count: 0, ApplyId: null },
            "a concurrent local import is never applied by remote consent");
        SelectSkin();
        LauncherThemePackIncompatibility[] incompatible = [new("demo", "Old", "", UnsupportedFormat: true)];
        Assert(selection.Confirm([], classic, incompatible) is { Downloads.Count: 0, ApplyId: null },
            "a recently discovered unsupported pack owns its ID");
        SelectSkin();
        selection.Refresh(partial, [], incompatible);
        selection.SetApply(skin, true);
        selection.SetDownload(skin, true);
        Assert(selection.Choices.Single() == skin && !selection.Downloadable(skin) &&
            selection.Blocked("demo")?.UnsupportedFormat == true && selection.Apply == null && !selection.Selected("demo"),
            "an unsupported installed package cannot become an onboarding download");

        foreach (var (reason, retry) in new[]
        {
            ("classic wins", LauncherThemeCatalog.Merge(Feed(classic, 1), Feed(modern))),
            ("same schema from another directory", LauncherThemeCatalog.Merge(Feed(classic), Feed(modern))),
            ("version", Feed(modern, version: "2")), ("hash", Feed(modern, hash: 'b')),
            ("object", Feed(modern, file: "replacement")), ("minimum version", Feed(modern, min: "99999.0")),
            ("unsupported format", Feed(modern, 3)), ("removed", LauncherThemeCatalog.Parse("""{"packs":[]}""", new Uri(modern)))
        })
        {
            SelectSkin();
            selection.Refresh(retry, []);
            selection.SetApply(skin, true); // A detached card cannot select a replacement.
            selection.SetDownload(skin, true);
            Assert(!selection.Selected("demo") && selection.Apply is null &&
                selection.Confirm([], classic) is { Downloads.Count: 0, ApplyId: null }, "retry clears " + reason);
        }

        SelectSkin();
        selection.Refresh(null, []);
        Assert(selection.Choices.Count == 0 && !selection.Selected("demo") && selection.Apply is null,
            "a failed retry removes all remote cards and selections");
        var local = SoundSource("local");
        selection.Refresh(partial, [local]);
        selection.SetApply(selection.Choices.Single(entry => entry.Id == "local"), true);
        selection.SetDownload(skin, true);
        selection.Refresh(null, [local]);
        Assert(selection.Choices.Single().Id == "local" && !selection.Selected("demo") &&
            selection.Confirm([local], classic) is { Downloads.Count: 0, ApplyId: "local" },
            "both directories offline keeps the installed choice only");
        selection.Refresh(partial, [local]);
        Assert(!selection.Selected("demo"), "recovery does not resurrect remote consent");
        selection.SetApply(skin, true);
        selection.SetDownload(skin, false);
        Assert(selection.Apply is null && !selection.Selected("demo"), "unchecking download clears apply");

        // Exercise the actual install race with two different archives under the same ID.
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", Path.Combine(root, "welcome-race"));
        var store = new LauncherThemePackStore();
        var archive = Path.Combine(root, "welcome-race.vitheme");
        CreatePackage(archive, "demo", "Remote", "intro.webp", "loop.webp");
        using var http = new HttpClient(new ThemeServer(File.ReadAllBytes(archive)) { Id = "demo" });
        const string custom = "https://example.invalid/theme-packs/themes.json";
        var client = new LauncherThemeCatalogClient(http, custom);
        var remote = await client.FetchCombinedAsync(default);
        selection.Refresh(remote, []);
        selection.SetApply(remote.Packs.Single(), true);
        var (downloads, applyId) = selection.Confirm([], custom);
        Assert(downloads.Count == 1 && applyId == "demo", "a custom source can download its own entry");
        var cache = Path.Combine(root, "welcome-race-cache");
        int checks = 0;
        await AssertThrowsAsync<LauncherThemePackChangedException>(() =>
            ThemePackageInstall.RunAsync(client, store, downloads.Single(), cache, null, default, () => ++checks == 1),
            "an inventory failure during download stops installation");
        Assert(checks == 2 && store.LoadInstalled().Count == 0 && !Directory.EnumerateFileSystemEntries(cache).Any(),
            "failed recheck leaves no archive, directory or installation record");
        await AssertThrowsAsync<LauncherThemePackChangedException>(() =>
            ThemePackageInstall.RunAsync(client, store, skin, cache, null, default),
            "a custom client cannot install another source's selection");
        var batch = new WelcomeThemeBatch(client, store, cache, downloads);
        CreatePackage(archive, "demo", "Local", "intro.webp", "loop.webp");
        await store.InstallArchiveAsync(archive);
        Exception? failure = null;
        var applied = await batch.RunAsync(applyId,
            () => batch.DownloadAsync(new ByteLog(), (_, _) => { }, (_, error) => failure = error, default),
            () => Task.FromResult(true), _ => Task.FromResult(false),
            id => store.LoadInstalled().Any(pack => pack.Id == id), () => true);
        Assert(failure is LauncherThemePackAlreadyInstalledException && applied is null &&
            store.LoadInstalled().Single().DisplayName == "Local",
            "declining a failed download never applies or replaces a concurrent import");
        Console.WriteLine("PASS welcome theme retry, source, compatibility, local fallback and stale clicks");

        var confirmed = store.LoadInstalled().Single();
        CreatePackage(archive, "demo", "Update", "intro.webp", "loop.webp");
        var updated = await store.UpgradeArchiveAsync(archive, "demo", expectedInstalledDigest: confirmed.ManifestDigest);
        Assert(updated.ManifestDigest != confirmed.ManifestDigest && store.LoadInstalled().Single().DisplayName == "Update",
            "a confirmed update can replace the matching installation");

        CreatePackage(archive, "demo", "Concurrent replacement", "intro.webp", "loop.webp");
        var replacement = await store.UpgradeArchiveAsync(archive, "demo");
        CreatePackage(archive, "demo", "Late update", "intro.webp", "loop.webp");
        await AssertThrowsAsync<LauncherThemePackChangedException>(
            () => store.UpgradeArchiveAsync(archive, "demo", expectedInstalledDigest: updated.ManifestDigest),
            "a late update rejects a different installed manifest with the same ID");
        Assert(store.LoadInstalled().Single().ManifestDigest == replacement.ManifestDigest,
            "the replacement survives the stale update");
        Assert(store.Uninstall("demo", confirmed: replacement), "remove the confirmed installation before commit");
        await AssertThrowsAsync<LauncherThemePackChangedException>(
            () => store.UpgradeArchiveAsync(archive, "demo", expectedInstalledDigest: replacement.ManifestDigest),
            "a late update cannot recreate a removed installation");
        Assert(!Directory.Exists(replacement.RootPath) && store.LoadInstalled().Count == 0, "removed theme stays absent");
        Assert((await store.UpgradeArchiveAsync(archive, "demo")).DisplayName == "Late update",
            "without a digest the original install-if-missing behavior is retained");
        var selected = store.LoadInstalled().Single();
        var fromWorkshop = await ThemePackageInstall.RunAsync(client, store, remote.Packs.Single(), cache,
            null, default, () => true, selected.ManifestDigest);
        Assert(fromWorkshop.DisplayName == "Remote" && store.LoadInstalled().Single().ManifestDigest == fromWorkshop.ManifestDigest &&
            new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json")).Version("demo") == "test",
            "a confirmed workshop upgrade installs the selected archive and records its version");
        await AssertThrowsAsync<LauncherThemePackChangedException>(() =>
            ThemePackageInstall.RunAsync(client, store, remote.Packs.Single(), cache, null, default, () => true, selected.ManifestDigest),
            "the same approval cannot replace a newer install");
        Console.WriteLine("PASS theme updates verify the installed manifest at commit");
        string history = Path.Combine(cache, "installed.json");
        await Task.WhenAll(Enumerable.Range(1, 8).Select(index => Task.Run(() =>
            new LauncherThemeInstallRecords(history).Record($"pack-{index}", "1", DateTimeOffset.UtcNow))));
        Assert(new LauncherThemeInstallRecords(history).ReadAll().Count == 9,
            "concurrent installs do not lose a different package's version");
    }
}
