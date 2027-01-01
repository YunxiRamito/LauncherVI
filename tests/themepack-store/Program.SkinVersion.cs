using System.Text.Json;

namespace LauncherVI;

internal static partial class Program
{
    private static async Task CheckMinimumVersionsAsync(string root, Func<object, string> package)
    {
        await CheckLocalThemeImportGuardAsync(root);
        var versionRoot = Path.Combine(root, "minimum-versions");
        var previous = Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR");
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", versionRoot);
        try
        {
            const string id = "future-theme";
            string Archive(object? minimum, string name = id) => package(new
            {
                schemaVersion = 2, id = name, displayName = "远山", minLauncherVersion = minimum,
                skin = new { appearance = new { mode = "light" } }
            });
            var current = new LauncherThemePackStore(new Version(2, 0));
            var newer = new LauncherThemePackStore(new Version(3, 0, 0, 0));
            object?[] invalid =
            [
                null, false, 2, new { version = "2.0" }, "1", ".2", "2.", "2..0", "2.1.2.3.4",
                "2.0.0-beta", "2.1+build", "2. 0", "2.-1", "2.+1", "２.0", "2.１", "vV2.0",
                "2.2147483648", "2147483648.0", new string('0', 31) + ".2"
            ];
            foreach (var minimum in invalid)
            {
                try { await current.InstallArchiveAsync(Archive(minimum)); }
                catch (LauncherThemePackValidationException) { continue; }
                throw new InvalidOperationException("An invalid minimum launcher version was accepted.");
            }
            var future = Archive(" v2.0.0.1 ");
            try
            {
                await current.InstallArchiveAsync(future);
                throw new InvalidOperationException("Local import accepted a future revision.");
            }
            catch (LauncherThemePackVersionException error)
            {
                Assert(error.Id == id && error.MinLauncherVersion == "2.0.0.1",
                    "local import reports the embedded minimum and ID");
            }
            var target = Archive("V2.0.0");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => current.InstallArchiveAsync(target, id, expectedMinLauncherVersion: "1.9.99"),
                "catalogue cannot lower a manifest minimum");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => current.InstallArchiveAsync(target, id, expectedMinLauncherVersion: "two"),
                "malformed catalogue minimum");
            await AssertThrowsAsync<LauncherThemePackVersionException>(
                () => current.InstallArchiveAsync(target, id, expectedMinLauncherVersion: "2.0.1"),
                "catalogue can require a newer launcher than the package");
            Assert(current.LoadInstalled().Count == 0, "failed version checks publish no package");

            var peer = await current.InstallArchiveAsync(Archive(" ", "peer-theme"));
            Assert(peer.MinLauncherVersion == "", "blank minimum has no requirement");
            var equal = await current.InstallArchiveAsync(target, id, expectedMinLauncherVersion: "2.0.0.0");
            Assert(equal.MinLauncherVersion == "2.0.0", "missing version components compare as zero");
            await AssertThrowsAsync<LauncherThemePackVersionException>(
                () => current.UpgradeArchiveAsync(future, id), "incompatible update cannot replace installed files");
            Assert(current.LoadInstalled().Single(p => p.Id == id).MinLauncherVersion == equal.MinLauncherVersion,
                "a failed update preserves the old package");

            var original = File.ReadAllBytes(target);
            var raised = await newer.UpgradeArchiveAsync(target, id, expectedSchema: 2,
                expectedMinLauncherVersion: " V3.0 ");
            string manifest = Path.Combine(raised.RootPath, "theme.json");
            byte[] saved = File.ReadAllBytes(manifest);
            Assert(raised.MinLauncherVersion == "3.0" && original.SequenceEqual(File.ReadAllBytes(target)) &&
                newer.LoadInstalled().Single(p => p.Id == id).MinLauncherVersion == "3.0",
                "the stricter catalogue requirement persists without changing the source archive");
            Assert(current.TryLoadInstalled(out var available, out var blocked) &&
                available.Single().Id == peer.Id &&
                blocked.Single() is { DisplayName: "远山", MinLauncherVersion: "3.0", ManifestDigest.Length: 64 } && blocked.Single().Id == id &&
                current.LoadInstalled().Single().Id == peer.Id, "downgrade keeps other themes selectable");
            await AssertThrowsAsync<LauncherThemePackVersionException>(
                () => current.UpgradeArchiveAsync(target, id), "a stale update cannot overwrite an unavailable theme");
            AssertThrows<LauncherThemePackVersionException>(() => current.Uninstall(id),
                "a stale uninstall cannot delete an unavailable theme");
            var snapshot = blocked.Single();
            AssertThrows<LauncherThemePackVersionException>(
                () => current.Uninstall(id, snapshot with { MinLauncherVersion = "3.1" }),
                "a confirmation for another version cannot remove this theme");
            AssertThrows<LauncherThemePackVersionException>(
                () => current.Uninstall(id, snapshot with { DisplayName = "Old title" }),
                "a confirmation for another display name cannot remove this theme");
            AssertThrows<LauncherThemePackStoreException>(() => newer.Uninstall(id, snapshot),
                "an incompatible confirmation cannot remove a now-compatible theme");
            Assert(saved.SequenceEqual(File.ReadAllBytes(manifest)), "the unavailable package is intact");
            var exported = Path.Combine(root, "re-exported-minimum.vitheme");
            System.IO.Compression.ZipFile.CreateFromDirectory(raised.RootPath, exported);
            await AssertThrowsAsync<LauncherThemePackVersionException>(() => current.InstallArchiveAsync(exported),
                "re-export retains the stricter catalogue minimum");

            var backup = Path.Combine(versionRoot, ".staging-backup-" + Guid.NewGuid().ToString("N"));
            CreateThemeDirectory(backup, id, "Previous", "previous.webp", "loop.webp");
            Assert(current.LoadInstalled().Single().Id == peer.Id && Directory.Exists(backup),
                "recovery never treats an unavailable live theme as proof its backup is redundant");

            await CheckUnsupportedInstalledSkinsAsync(current, id, peer.Id, manifest, package);

            // A future launcher may write fields the old deserializer cannot understand.
            File.WriteAllText(manifest, """{"id":"future-theme","minLauncherVersion":"3.0","futureFeature":true}""");
            Assert(current.TryLoadInstalled(out available, out blocked) && blocked.Single().Id == id &&
                available.Single().Id == peer.Id, "version check precedes future schema deserialization");
            File.WriteAllText(manifest, """{"id":"future-theme","minLauncherVersion":null}""");
            Assert(current.TryLoadInstalled(out available, out blocked) && blocked.Single().MinLauncherVersion == "?" &&
                available.Single().Id == peer.Id, "an invalid installed declaration fails closed for that theme only");
            File.WriteAllBytes(manifest, saved);
            Assert(newer.LoadInstalled().Count == 2 && !Directory.Exists(backup),
                "a supported launcher reuses the package without reinstalling and completes recovery");

            var boundary = "2147483647.2147483647.2147483647";
            var maximum = new LauncherThemePackStore(new Version(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue));
            var accepted = await maximum.UpgradeArchiveAsync(Archive(" v" + boundary + " "), id);
            Assert(accepted.MinLauncherVersion == boundary, "32 characters and Int32.MaxValue are inclusive");
            AssertThrows<LauncherThemePackVersionException>(() => current.Uninstall(id, snapshot),
                "a changed minimum invalidates the old confirmation");
            Assert(current.TryLoadInstalled(out _, out blocked) && current.Uninstall(id, blocked.Single()) &&
                !Directory.Exists(accepted.RootPath) && current.LoadInstalled().Single().Id == peer.Id,
                "an exact confirmation can remove only the named incompatible theme");
            AssertNoStagingDirectories(versionRoot, "version checks clean staging directories");
            Console.WriteLine($"PASS minimum launcher version boundaries, {invalid.Length} invalid values, offline restart and downgrade");
        }
        finally { Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", previous); }
    }

    private static async Task CheckLocalThemeImportGuardAsync(string root)
    {
        const string blockedId = "local-skin", importedId = "healthy-peer";
        var directory = Path.Combine(root, "local-import-" + Guid.NewGuid().ToString("N"));
        var manifest = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, blockedId)).FullName, "theme.json");
        var archive = directory + ".vitheme";
        CreatePackage(archive, importedId, "Healthy peer", "intro.webp", "loop.webp");
        var previous = Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR");
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", directory);
        try
        {
            var session = new ThemeCatalogSession();
            var forgotten = new List<string>();
            async Task<bool> Publish(Task<ThemeInventory> scan) => session.Publish(await scan, default);
            Task<LauncherThemePack?> Import() => session.InstallAsync(archive, forgotten.Add, Publish, default);

            const string broken = """{"schemaVersion":2,"id":"local-skin","skin":[]}""";
            File.WriteAllText(manifest, broken);
            var pending = session.ScanAsync(default);
            Assert(await Import() is null && forgotten.Count == 0 && !Directory.Exists(Path.Combine(directory, importedId)),
                "an import cannot supersede a pending inventory");
            Assert(await Publish(pending) && !session.Current.Available,
                "a malformed installed skin prevents a complete inventory");
            Assert(await Import() is null && forgotten.Count == 0 && !Directory.Exists(Path.Combine(directory, importedId))
                && File.ReadAllText(manifest) == broken, "a failed scan prevents writes even for a different valid ID");

            File.WriteAllText(manifest, """{"schemaVersion":2,"id":"local-skin","skin":{"future.feature":true}}""");
            var installed = await Import();
            Assert(installed?.Id == importedId && forgotten.SequenceEqual([importedId]) && session.Current.Available
                && session.Current.Incompatible.Single() is { Id: blockedId, UnsupportedFormat: true },
                "retry after recovery imports a valid peer alongside an identifiable unsupported skin");
            Assert(await session.RemovePluginThemeAsync(blockedId, _ => false, default) is null && File.Exists(manifest),
                "an ID alone cannot authorize plugin removal of an unsupported skin");
            var removal = await session.RemoveAsync([blockedId], () => true, _ => false, forgotten.Add,
                error => throw new InvalidOperationException("Failed to remove confirmed skin", error), default);
            Assert(removal is (ThemeRemoval.Status.Finished, 1) && !File.Exists(manifest)
                && await Publish(session.ScanAsync(default)) && session.Current.Packs.Single().Id == importedId
                && session.Current.Incompatible.Count == 0, "confirmed removal preserves the newly imported peer");
        }
        finally { Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", previous); }
    }

    private static async Task CheckUnsupportedInstalledSkinsAsync(LauncherThemePackStore store, string id,
        string peerId, string manifest, Func<object, string> package)
    {
        var unknown = new { appearance = new { sceneControl = true } };
        LauncherThemePackIncompatibility? previous = null;
        foreach (var skin in new object[]
        {
            unknown, new Dictionary<string, bool> { ["future.feature"] = true },
            new Dictionary<string, bool> { ["future feature"] = true }, new { layoutVersion = "future" }
        })
        {
            string json = JsonSerializer.Serialize(new { schemaVersion = 2, id, skin });
            File.WriteAllText(manifest, json);
            Assert(store.TryLoadInstalled(out var available, out var blocked) && available.Single().Id == peerId &&
                blocked.Single() is { UnsupportedFormat: true, ManifestDigest.Length: 64 } && blocked.Single().Id == id,
                "an unsupported installed skin does not hide its valid peer");
            AssertThrows<LauncherThemePackVersionException>(() => store.Uninstall(id),
                "unsupported skin requires exact removal confirmation");
            if (previous != null)
                AssertThrows<LauncherThemePackVersionException>(() => store.Uninstall(id, previous),
                    "a previous confirmation cannot remove a different skin with the same ID");
            previous = blocked.Single();
            await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(package(json)),
                "unsupported skin is never accepted from an archive");
            Assert(File.ReadAllText(manifest) == json, "failed import and removal preserve the original skin");
        }

        foreach (var invalid in new object[]
        {
            new { schemaVersion = 2, id, skin = Array.Empty<object>() },
            new { schemaVersion = 2, id, skin = new { }, skinOther = true },
            new { schemaVersion = 2, id, skin = unknown, displayName = false },
            new { schemaVersion = 1, id, skin = unknown },
            new { schemaVersion = 2, id = peerId, skin = unknown }
        })
        {
            File.WriteAllText(manifest, JsonSerializer.Serialize(invalid));
            Assert(!store.TryLoadInstalled(out _, out _), "invalid skin envelope or identity fails the inventory");
            AssertThrows<LauncherThemePackValidationException>(() => store.Uninstall(id, previous),
                "an invalid envelope cannot authorize removal");
        }
    }
}
