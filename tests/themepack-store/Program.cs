using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal static class Program
{
    private static async Task<int> Main()
    {
        var testRoot = Path.Combine(AppContext.BaseDirectory, "theme-store-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);

        try
        {
            LauncherThemePackStore.EnsureRequiredSpace(100, 100, testRoot);
            AssertThrows<LauncherThemePackSpaceException>(
                () => LauncherThemePackStore.EnsureRequiredSpace(101, 100, testRoot),
                "insufficient capacity is rejected");

            Assert(LauncherThemePackStore.IsDiskFull(new IOException("disk full", unchecked((int)0x80070070))),
                "ERROR_DISK_FULL is recognized");
            Assert(LauncherThemePackStore.IsDiskFull(new IOException("handle disk full", unchecked((int)0x80070027))),
                "ERROR_HANDLE_DISK_FULL is recognized");
            Assert(!LauncherThemePackStore.IsDiskFull(new IOException("out of paper", unchecked((int)0x80070028))),
                "ERROR_OUT_OF_PAPER is not disk full");
            Assert(!LauncherThemePackStore.IsDiskFull(new IOException("generic I/O", unchecked((int)0x80070005))),
                "access denied is not disk full");
            Assert(LauncherThemePackStore.IsTransientMoveFailure(new IOException("sharing violation", unchecked((int)0x80070020))),
                "sharing violation is retryable");
            Assert(!LauncherThemePackStore.IsTransientMoveFailure(new IOException("disk full", unchecked((int)0x80070070))),
                "disk-full move failure is not retryable");

            var package = Path.Combine(testRoot, "small.vitheme");
            CreateSmallPackage(package);
            var storePath = Path.Combine(testRoot, "store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", storePath);
            var store = new LauncherThemePackStore();
            var installed = await store.InstallArchiveAsync(package);
            Assert(installed.Id == "store-space-test", "small package installs on the test volume");
            Assert(store.LoadInstalled().Single().Id == installed.Id, "installed package reloads");

            await AssertThrowsAsync<LauncherThemePackAlreadyInstalledException>(
                () => store.InstallArchiveAsync(package),
                "new install never overwrites an existing theme");

            var upgrade = Path.Combine(testRoot, "upgrade.vitheme");
            CreatePackage(upgrade, "store-space-test", "Store Space Test v2", "intro2.webp", "loop2.webp");
            var upgraded = await store.UpgradeArchiveAsync(upgrade, "store-space-test");
            Assert(upgraded.DisplayName == "Store Space Test v2", "upgrade returns the new theme");
            var storeTheme = Path.Combine(storePath, "store-space-test");
            Assert(!File.Exists(Path.Combine(storeTheme, "intro.webp")) &&
                   File.Exists(Path.Combine(storeTheme, "intro2.webp")),
                "upgrade replaces the old theme directory");
            AssertNoStagingDirectories(storePath, "successful upgrade removes its backups");

            // A directory can change between loading the store and finishing a download.
            var note = Path.Combine(storeTheme, "notes.txt");
            File.WriteAllText(note, "user notes");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(package, "store-space-test"),
                "upgrade refuses to discard untracked files added to the installed directory");
            Assert(File.ReadAllText(note) == "user notes" && File.Exists(Path.Combine(storeTheme, "intro2.webp")),
                "the existing pack and user file are untouched");
            File.Delete(note);
            AssertNoStagingDirectories(storePath, "failed destination validation cleans the staged package");

            var mismatch = Path.Combine(testRoot, "mismatch.vitheme");
            CreatePackage(mismatch, "other-theme", "Other Theme", "intro.webp", "loop.webp");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(mismatch, "store-space-test"),
                "upgrade rejects a manifest ID that differs from the catalogue entry");
            Assert(File.Exists(Path.Combine(storeTheme, "intro2.webp")) &&
                   !Directory.Exists(Path.Combine(storePath, "other-theme")),
                "ID mismatch leaves the original theme and the other ID untouched");
            AssertNoStagingDirectories(storePath, "ID mismatch cleans its staging directory");

            var otherPackage = Path.Combine(testRoot, "other.vitheme");
            CreatePackage(otherPackage, "another-theme", "Another Theme", "intro-a.webp", "loop-a.webp");
            await store.InstallArchiveAsync(otherPackage, "another-theme");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(otherPackage, "store-space-test"),
                "upgrade cannot replace an unrelated installed theme");
            Assert(File.Exists(Path.Combine(storeTheme, "intro2.webp")) &&
                   File.Exists(Path.Combine(storePath, "another-theme", "intro-a.webp")),
                "another installed theme stays intact after a rejected replacement");

            var otherTheme = Path.Combine(storePath, "another-theme");
            var movedTheme = Path.Combine(testRoot, "moved-theme");
            Directory.Move(storeTheme, movedTheme);
            Directory.Move(otherTheme, storeTheme);
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(upgrade, "store-space-test"),
                "the destination manifest must still match the requested ID");
            Assert(File.Exists(Path.Combine(storeTheme, "intro-a.webp")), "an unrelated directory is preserved");
            Directory.Move(storeTheme, otherTheme);
            Directory.Move(movedTheme, storeTheme);

            var broken = Path.Combine(testRoot, "broken-resource.vitheme");
            CreateBrokenPackage(broken, "store-space-test", "Broken Update");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(broken, "store-space-test"),
                "upgrade validates referenced resources before swapping");
            Assert(File.Exists(Path.Combine(storeTheme, "intro2.webp")),
                "a failed resource validation keeps the original theme");
            AssertNoStagingDirectories(storePath, "failed validation cleans its staging directory");

            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await AssertThrowsAsync<OperationCanceledException>(
                    () => store.UpgradeArchiveAsync(upgrade, "store-space-test", cancelled.Token),
                    "cancelled upgrade leaves the original theme in place");
            }
            Assert(File.Exists(Path.Combine(storeTheme, "intro2.webp")),
                "cancellation keeps the installed theme");

            var fresh = Path.Combine(testRoot, "fresh.vitheme");
            CreatePackage(fresh, "fresh-upgrade", "Fresh Upgrade", "intro-f.webp", "loop-f.webp");
            var freshPack = await store.UpgradeArchiveAsync(fresh, "fresh-upgrade");
            Assert(freshPack.Id == "fresh-upgrade" &&
                   File.Exists(Path.Combine(storePath, "fresh-upgrade", "intro-f.webp")),
                "upgrade installs when the expected ID is not installed yet");

            // Simulate a swap failure after the old directory was moved to its backup.
            var swapRoot = Path.Combine(testRoot, "swap");
            var swapDest = Path.Combine(swapRoot, "theme");
            var swapStaging = Path.Combine(swapRoot, "staging");
            var swapBackup = Path.Combine(swapRoot, "backup");
            Directory.CreateDirectory(swapDest);
            Directory.CreateDirectory(swapStaging);
            File.WriteAllText(Path.Combine(swapDest, "old.txt"), "old");
            File.WriteAllText(Path.Combine(swapStaging, "new.txt"), "new");
            using (var midSwap = new CancellationTokenSource())
            {
                void CancelAfterBackup(string source, string destination)
                {
                    Directory.Move(source, destination);
                    if (destination == swapBackup)
                        midSwap.Cancel();
                }
                AssertThrows<OperationCanceledException>(
                    () => LauncherThemePackStore.ReplaceDirectoryWithStaging(
                        swapStaging, swapDest, swapBackup, CancelAfterBackup, midSwap.Token),
                    "cancellation after the backup move aborts publication");
                Assert(File.Exists(Path.Combine(swapDest, "old.txt")) && !Directory.Exists(swapBackup),
                    "rollback is not cancelled along with the upgrade");
            }

            var moves = 0;
            void FailingMove(string source, string destination)
            {
                if (++moves == 2)
                    throw new IOException("simulated permanent swap failure");
                Directory.Move(source, destination);
            }
            AssertThrows<IOException>(
                () => LauncherThemePackStore.ReplaceDirectoryWithStaging(swapStaging, swapDest, swapBackup, FailingMove),
                "swap failure is surfaced");
            Assert(File.Exists(Path.Combine(swapDest, "old.txt")) && !Directory.Exists(swapBackup),
                "swap failure restores the previous theme directory");

            // Retry sharing violations only while publication is still requested.
            using (var duringRetry = new CancellationTokenSource())
            {
                var publishAttempts = 0;
                void CancelOnSharingViolation(string source, string destination)
                {
                    if (source == swapStaging && ++publishAttempts == 1)
                    {
                        duringRetry.Cancel();
                        throw new IOException("sharing violation", unchecked((int)0x80070020));
                    }
                    Directory.Move(source, destination);
                }
                AssertThrows<OperationCanceledException>(
                    () => LauncherThemePackStore.ReplaceDirectoryWithStaging(
                        swapStaging, swapDest, swapBackup, CancelOnSharingViolation, duringRetry.Token),
                    "a cancelled publication does not retry a sharing violation");
                Assert(publishAttempts == 1 && File.Exists(Path.Combine(swapDest, "old.txt")),
                    "cancelling a retry rolls back the old theme without publishing");
            }

            // When restoring also fails, the backup must be preserved and reported.
            moves = 0;
            void FailingRestore(string source, string destination)
            {
                if (++moves >= 2)
                    throw new IOException("simulated permanent move failure");
                Directory.Move(source, destination);
            }
            var failure = AssertThrows<LauncherThemePackRestoreException>(
                () => LauncherThemePackStore.ReplaceDirectoryWithStaging(swapStaging, swapDest, swapBackup, FailingRestore),
                "failed restore reports the preserved backup");
            Assert(failure.SourcePath == swapBackup && failure.Message.Contains(swapBackup, StringComparison.Ordinal),
                "the actionable recovery path reaches both the store and workshop");
            Assert(Directory.Exists(swapBackup) && File.Exists(Path.Combine(swapBackup, "old.txt")),
                "failed restore keeps the old theme in the backup directory");

            Assert(store.Uninstall(installed.Id), "installed package uninstalls");
            Console.WriteLine("PASS exact HRESULT classification and transient move policy");
            Console.WriteLine("PASS capacity boundary and small-package install/reload/uninstall");
            Console.WriteLine("PASS transactional theme upgrade, ID/resource validation and swap recovery");
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", null);
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private static void CreateSmallPackage(string path)
    {
        CreatePackage(path, "store-space-test", "Store Space Test", "intro.webp", "loop.webp");
    }

    private static void CreatePackage(string path, string id, string displayName, string introFrame, string loopFrame)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        var manifest = new
        {
            schemaVersion = 1,
            id,
            displayName,
            gameVariant = "vi",
            loadingTextLayout = "VI",
            frameDurationMilliseconds = 100,
            buttonSounds = Array.Empty<object>(),
            launcherIntroFrames = new[] { introFrame },
            gameLaunchLoopFrames = new[] { loopFrame }
        };
        var entry = archive.CreateEntry("theme.json");
        using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            writer.Write(JsonSerializer.Serialize(manifest));
        using (var intro = archive.CreateEntry(introFrame).Open())
            intro.WriteByte(0x00);
        using (var loop = archive.CreateEntry(loopFrame).Open())
            loop.WriteByte(0x00);
    }

    private static void CreateBrokenPackage(string path, string id, string displayName)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        var manifest = new
        {
            schemaVersion = 1,
            id,
            displayName,
            gameVariant = "vi",
            loadingTextLayout = "VI",
            frameDurationMilliseconds = 100,
            buttonSounds = Array.Empty<object>(),
            launcherIntroFrames = new[] { "missing.webp" },
            gameLaunchLoopFrames = new[] { "loop.webp" }
        };
        var entry = archive.CreateEntry("theme.json");
        using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            writer.Write(JsonSerializer.Serialize(manifest));
        using (var loop = archive.CreateEntry("loop.webp").Open())
            loop.WriteByte(0x00);
    }

    private static void AssertNoStagingDirectories(string storePath, string name)
    {
        var leftovers = Directory.EnumerateFileSystemEntries(storePath)
            .Where(path => Path.GetFileName(path).StartsWith(".staging-", StringComparison.Ordinal))
            .ToArray();
        if (leftovers.Length == 0)
            return;
        throw new InvalidOperationException($"FAIL {name}: {string.Join(", ", leftovers.Select(Path.GetFileName))}");
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException($"FAIL {name}");
    }

    private static TException AssertThrows<TException>(Action action, string name) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException error)
        {
            Console.WriteLine($"PASS {name}");
            return error;
        }

        throw new InvalidOperationException($"FAIL {name}: expected {typeof(TException).Name}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string name) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            Console.WriteLine($"PASS {name}");
            return;
        }

        throw new InvalidOperationException($"FAIL {name}: expected {typeof(TException).Name}");
    }
}
