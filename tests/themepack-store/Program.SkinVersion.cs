namespace LauncherVI;

internal static partial class Program
{
    private static async Task CheckMinimumVersionsAsync(string root, Func<object, string> package)
    {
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

            File.WriteAllText(manifest, """{"schemaVersion":2,"id":"future-theme","skin":{"appearance":{"sceneControl":true}}}""");
            Assert(current.TryLoadInstalled(out available, out blocked) && available.Single().Id == peer.Id &&
                blocked.Single() is { UnsupportedFormat: true, ManifestDigest.Length: 64 },
                "an unsupported installed skin does not hide its valid peer");
            AssertThrows<LauncherThemePackVersionException>(() => current.Uninstall(id),
                "unsupported skin requires exact removal confirmation");
            var unsupported = Path.Combine(root, "unsupported.vitheme");
            System.IO.Compression.ZipFile.CreateFromDirectory(raised.RootPath, unsupported);
            await AssertThrowsAsync<LauncherThemePackValidationException>(() => current.InstallArchiveAsync(unsupported),
                "unsupported skin is never accepted from an archive");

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
}
