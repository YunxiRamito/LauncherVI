using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal sealed partial class OnlineOperation
{
    internal static CancellationToken CatalogSession;
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<bool> CatalogResults = new();
    static partial void CaptureSession(ref CancellationToken token) => token = CatalogSession;
    static partial void Publish(OnlineFeature feature, bool success, CancellationToken token)
    {
        if (feature == OnlineFeature.Themes && token == CatalogSession) CatalogResults.Enqueue(success);
    }
}

internal static partial class RepositoryDownloadRoutes
{
    internal static Func<HttpMessageHandler>? TestMirror;
    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler)
    {
        automatic = TestMirror != null;
        handler = TestMirror;
    }
}

internal static partial class Program
{
    private static async Task CheckWelcomePreviewsAsync()
    {
        int calls = 0, shown = 0;
        using var client = new HttpClient(new RouteHandler(request =>
        {
            calls++;
            var path = request.RequestUri!.AbsolutePath;
            return new()
            {
                RequestMessage = path == "/redirect" ? new(HttpMethod.Get, "https://other.invalid/art") : request,
                Content = new ByteArrayContent(new byte[path == "/large" ? 2097153 : 12])
            };
        }));
        var previews = new WelcomeThemePreviews(() => client);
        Task Show(Stream stream)
        {
            Assert(stream.Length == 12, "preview size");
            shown++;
            return Task.CompletedTask;
        }
        Task Load(string path, CancellationToken token = default) =>
            previews.ShowAsync("test-art", "1", "https://example.invalid/" + path, Show, token);
        await Load("redirect");
        await Load("large");
        await Load("cover");
        await Load("cover");
        Assert(calls == 3 && shown == 2, "preview origin, bounds and cache");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = Enumerable.Range(0, 3).Select(_ => previews.ShowAsync("test-art", "1",
            "https://example.invalid/cover", _ => gate.Task, default)).ToArray();
        using var stop = new CancellationTokenSource();
        var waiting = Load("pending", stop.Token);
        Assert(!waiting.IsCompleted && calls == 3, "three concurrent decodes");
        stop.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => waiting, "cancel queued preview");
        gate.SetResult();
        await Task.WhenAll(busy);
        await Load("pending");
        Assert(calls == 4 && shown == 3, "preview slots recovered");
        Console.WriteLine("PASS welcome preview origin, limits, cache and cancellation");
    }

    private static void CheckWelcomeCovers()
    {
        const string prefix = "LauncherVI.ThemePreview.";
        var names = typeof(LauncherThemePreview).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        Assert(LauncherThemePreview.Open("no-such-pack", "v1") is null, "missing covers use catalog artwork");
        foreach (string name in names)
        {
            string[] fields = name[prefix.Length..].Split('.');
            Assert(fields is [_, _, "jpg"], "cover has a pack ID and version");
            using var exact = LauncherThemePreview.Open(fields[0], fields[1]);
            Assert(exact is { Length: > 8000 and <= 524288 } && exact.ReadByte() == 0xff && exact.ReadByte() == 0xd8,
                "versioned welcome cover is a bounded JPEG");
            Assert(LauncherThemePreview.Open(fields[0], "missing-version") is null,
                "a newer catalog version never inherits the old cover");
        }
        Console.WriteLine($"PASS: {names.Length} local theme covers and missing-cover fallback");
    }

    private static void CheckWelcomePlan()
    {
        var seen = new HashSet<string>();
        WelcomePlan Plan(bool first = false, bool used = false, string consent = "unset", bool available = true)
            => WelcomePlan.Create(seen, first, available, used, consent, themeSupported: true);

        foreach (var invalid in new[] { null, "", "unavailable", "150.0", "88.0.9999.99", "89.0.774.43" })
            Assert(!LauncherThemeSupport.SupportsVersion(invalid), "reject missing, malformed and old WebView2");
        Assert(LauncherThemeSupport.SupportsVersion("89.0.774.44") &&
               LauncherThemeSupport.SupportsVersion("125.0.2535.12 beta"), "WebView2 minimum and channel suffix");
        var unsupported = WelcomePlan.Create(seen, true, true, false, "unset", themeSupported: false);
        Assert(unsupported == new WelcomePlan(false, true, true), "first run skips only unsupported themes");
        unsupported.Complete(seen);
        Assert(!seen.Contains("theme") && !WelcomePlan.Create(seen, false, true, false, "unset", false).Any,
            "unavailable themes are neither shown again nor marked as seen");
        Assert(Plan() == new WelcomePlan(true, false, false), "offer unseen themes after WebView2 repair");
        seen.Clear();

        var fresh = Plan(first: true);
        Assert(fresh == new WelcomePlan(true, true, true), "three new-install topics");
        seen.Add("danmaku"); // Retired topic in previous installations.
        Assert(Plan(first: true) == fresh, "retired topic has no effect");
        seen.Add("theme");
        Assert(Plan(first: true) == new WelcomePlan(false, true, true), "resume unseen topics only");
        fresh.Complete(seen);
        Assert(!Plan().Any, "skip all without granting consent or repeating");
        seen.Clear();
        Assert(Plan() == new WelcomePlan(true, true, false), "legacy upgrade without either topic");
        seen.Clear();
        Assert(Plan(used: true) == new WelcomePlan(false, true, false), "only missing scout");
        Assert(!Plan(consent: "declined").Any, "uninstall does not reopen dismissed topics");
        foreach (var consent in new[] { "accepted", "declined" })
        {
            seen.Clear();
            var theme = Plan(consent: consent);
            Assert(theme == new WelcomePlan(true, false, false), "theme only preserves consent");
            theme.Complete(seen);
            seen = JsonSerializer.Deserialize<HashSet<string>>(JsonSerializer.Serialize(seen))!;
            Assert(!Plan(consent: consent).Any, "no repeat on relaunch");
        }
        seen.Clear();
        Assert(!Plan(consent: "accepted", available: false).Any, "unavailable store");
        Assert(Plan(consent: "accepted").Theme, "offer when available");

        var choice = new WelcomeScoutChoice();
        Assert(!choice.Selected, "new Star Scout consent starts unchecked");
        choice.EnterPage(1000);
        Assert(!choice.TryContinue(1100), "a double click cannot skip the page with animations disabled");
        Assert(choice.TryContinue(1500) && !choice.Accepted(completed: true), "navigation alone never grants consent");
        choice.EnterPage(2000);
        choice.SetSelected(true);
        Assert(!choice.Accepted(completed: true), "a check alone does not grant consent");
        Assert(choice.TryContinue(2500) && choice.Accepted(completed: true) && !choice.Accepted(completed: false),
            "an explicit opt-in takes effect only after completing the guide");
        choice.EnterPage(3000);
        Assert(!choice.TryContinue(3100) && !choice.Accepted(completed: true), "returning requires confirmation again");
        choice.SetSelected(false);
        Assert(!choice.Accepted(completed: true), "unchecking revokes confirmation");
        choice.SetSelected(true);
        Assert(!choice.Accepted(completed: true), "a revised choice needs confirmation again");
        Console.WriteLine("PASS: new, interrupted, skipped, theme-only, scout-only, combined and repeat onboarding");
    }

    private static async Task CheckSceneSyncAsync()
    {
        int closes = 0;
        Task Close() { closes++; return Task.CompletedTask; }
        await AssertThrowsAsync<IOException>(() => LauncherSceneSync.PreviewAsync(
            () => throw new IOException(), Close, () => true, default), "preview attachment failure");
        Assert(closes == 1, "failed preview returns to launcher");
        using var cancel = new CancellationTokenSource();
        var playing = LauncherSceneSync.PreviewAsync(() => Task.FromResult(true), Close, () => true, cancel.Token);
        cancel.Cancel();
        await playing;
        bool current = true;
        await LauncherSceneSync.PreviewAsync(() => { current = false; return Task.FromResult(false); },
            Close, () => current, default);
        Assert(closes == 1, "cancelled or superseded preview never closes another scene");
        await LauncherSceneSync.PreviewAsync(() => Task.FromResult(false), Close, () => true, default);
        Assert(closes == 2, "unavailable preview returns once");
        var sync = new LauncherSceneSync();
        var view = new LauncherSceneSync.Selection("a", true, true);
        int errors = 0, calls = 0;
        Task Run(Func<Task> hide, CancellationToken token = default) =>
            sync.RefreshAsync(() => view, hide, _ => errors++, token);
        await Run(() => throw new Exception());
        Assert(sync.Deferred && sync.Applied == null, "covered scene deferred");
        view = new(null, true, true);
        await Run(() => throw new Exception());
        Assert(!sync.Deferred, "reverted selection clears deferral");
        view = new("b", false, true);
        var gate = new TaskCompletionSource();
        var pending = Run(() => gate.Task);
        view = new("c", false, false);
        await Run(() => throw new Exception());
        gate.SetResult();
        await pending;
        Assert(sync.Applied == "c", "selection after hide wins");
        view = new("d", false, true);
        using var stop = new CancellationTokenSource();
        await Run(() => { stop.Cancel(); return Task.CompletedTask; }, stop.Token);
        Assert(sync.Applied == "c", "close while hiding ignores completion");
        await Run(async () =>
        {
            if (++calls == 1)
            {
                view = new("e", false, true);
                await Run(() => throw new Exception());
                throw new IOException();
            }
        });
        Assert(sync.Applied == "e" && calls == 2 && errors == 1, "retry queued switch");
        view = new(null, true, true);
        await Run(() => Task.CompletedTask);
        Assert(sync.Applied == null && !sync.Deferred, "removal while covered");
        view = new("f", false, true);
        calls = 0;
        await AssertThrowsAsync<IOException>(() => Run(async () =>
        {
            calls++;
            await Run(() => throw new Exception());
            throw new IOException();
        }), "repeated scene failure");
        Assert(sync.Applied == null && calls == 2 && errors == 2, "bounded retries preserve signature");
        await Run(() => Task.CompletedTask);
        Assert(sync.Applied == "f", "fresh request after repeated failure");
        Console.WriteLine("PASS scene switch, deferral, cancellation and retry");
    }

    private static async Task<int> Main(string[] args)
    {
        var testRoot = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? AppContext.BaseDirectory,
            "theme-store-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);

        try
        {
            if (args.Contains("--validate-theme"))
                return await ValidateThemeAsync(testRoot, args);
            if (args.Length == 0 || args.Contains("--skin"))
                await CheckSkinAsync(testRoot);
            if (args.Contains("--skin"))
                return 0;
            if (args.Length == 0 || args.Contains("--catalog-routes"))
                await CheckCatalogRoutesAsync(testRoot);
            if (args.Contains("--catalog-routes"))
                return 0;
            if (!args.Contains("--welcome"))
                await CheckLoadingVideoAsync(testRoot);
            if (args.Contains("--loading-video"))
                return 0;
            CheckWelcomePlan();
            await CheckWelcomeThemeSelectionAsync(testRoot);
            CheckWelcomeCovers();
            await CheckWelcomePreviewsAsync();
            await CheckWelcomeThemeAsync(testRoot);
            if (args.Contains("--welcome"))
                return 0;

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
            foreach (string mode in new[] { "success", "caller", "closed", "stale" })
            {
                Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", Path.Combine(testRoot, "import-" + mode));
                var catalog = new ThemeCatalogSession();
                using var lifetime = new CancellationTokenSource();
                using var request = new CancellationTokenSource();
                var result = await catalog.InstallAsync(package, id =>
                {
                    Assert(id == "store-space-test", "forget committed theme");
                    if (mode == "caller") request.Cancel();
                    if (mode == "closed") lifetime.Cancel();
                }, async scan =>
                {
                    var snapshot = await scan;
                    if (mode == "stale") await catalog.ScanAsync(default);
                    return catalog.Publish(snapshot, lifetime.Token);
                }, lifetime.Token, request.Token);
                Assert((result != null) == (mode == "success"), "installation receipt " + mode);
                Assert(catalog.Current.Packs.Count == (mode is "success" or "caller" ? 1 : 0),
                    "catalog catch-up " + mode);
            }
            Console.WriteLine("PASS committed theme import, caller cancellation, close and stale scan");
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

            // Only a caller that selected an upgrade may replace an installed theme.
            var unified = Path.Combine(testRoot, "unified.vitheme");
            CreatePackage(unified, "store-space-test", "Store Space Test v3", "intro3.webp", "loop3.webp");
            var unifiedPack = await store.UpgradeArchiveAsync(unified, "store-space-test");
            Assert(unifiedPack.DisplayName == "Store Space Test v3" &&
                   File.Exists(Path.Combine(storeTheme, "intro3.webp")),
                "install-or-upgrade replaces an existing theme without uninstalling first");
            AssertNoStagingDirectories(storePath, "unified replacement leaves no staging folders");

            // Two store instances importing the same ID share one root gate and cannot corrupt each other.
            var raceRoot = Path.Combine(testRoot, "race-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", raceRoot);
            var raceA = new LauncherThemePackStore();
            var raceB = new LauncherThemePackStore();
            var raceOne = Path.Combine(testRoot, "race-one.vitheme");
            var raceTwo = Path.Combine(testRoot, "race-two.vitheme");
            CreatePackage(raceOne, "race-theme", "Race One", "race1.webp", "race-loop.webp");
            CreatePackage(raceTwo, "race-theme", "Race Two", "race2.webp", "race-loop.webp");
            await Task.WhenAll(
                raceA.UpgradeArchiveAsync(raceOne, "race-theme"),
                raceB.UpgradeArchiveAsync(raceTwo, "race-theme"));
            var raceInstalled = raceA.LoadInstalled();
            Assert(raceInstalled.Count == 1 && raceInstalled[0].Id == "race-theme",
                "concurrent imports leave one complete theme");
            AssertNoStagingDirectories(raceRoot, "concurrent imports clean all transactional folders");

            // A validated old backup is restored and uncommitted staging is left untouched.
            var recoveryRoot = Path.Combine(testRoot, "recovery-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", recoveryRoot);
            CreateThemeDirectory(Path.Combine(recoveryRoot, ".staging-backup-" + Guid.NewGuid().ToString("N")),
                "recovery-theme", "Recovered Old", "old-intro.webp", "old-loop.webp");
            CreateThemeDirectory(Path.Combine(recoveryRoot, ".staging-" + Guid.NewGuid().ToString("N")),
                "recovery-theme", "Uncommitted New", "new-intro.webp", "new-loop.webp");
            var recoveryStore = new LauncherThemePackStore();
            var recovered = recoveryStore.LoadInstalled();
            Assert(recovered.Count == 1 && recovered[0].DisplayName == "Recovered Old" &&
                   File.Exists(Path.Combine(recoveryRoot, "recovery-theme", "old-intro.webp")),
                "interrupted upgrade restores the verified previous theme");
            Assert(Directory.EnumerateFileSystemEntries(recoveryRoot)
                    .Any(path => Path.GetFileName(path).StartsWith(".staging-", StringComparison.Ordinal) &&
                        !Path.GetFileName(path).StartsWith(".staging-backup-", StringComparison.Ordinal)),
                "ordinary staging directories are left untouched by recovery");

            // A lone ordinary staging directory is never promoted into an installed theme.
            var loneFresh = Path.Combine(recoveryRoot, ".staging-" + Guid.NewGuid().ToString("N"));
            CreateThemeDirectory(loneFresh,
                "recovered-new", "Recovered New", "recovered-intro.webp", "recovered-loop.webp");
            var recoveredNew = recoveryStore.LoadInstalled();
            Assert(!recoveredNew.Any(pack => pack.Id == "recovered-new") &&
                   !Directory.Exists(Path.Combine(recoveryRoot, "recovered-new")) &&
                   Directory.Exists(loneFresh),
                "uncommitted staging is neither promoted nor deleted by name");

            // A damaged live directory never causes a preserved backup to be deleted.
            var blockedRoot = Path.Combine(testRoot, "blocked-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", blockedRoot);
            CreateThemeDirectory(Path.Combine(blockedRoot, "blocked-theme"),
                "blocked-theme", "Blocked", "blocked-intro.webp", "blocked-loop.webp");
            var blockedBackup = Path.Combine(blockedRoot, ".staging-backup-" + Guid.NewGuid().ToString("N"));
            CreateThemeDirectory(blockedBackup, "blocked-theme", "Blocked Old", "blocked-old.webp", "blocked-loop.webp");
            File.WriteAllText(Path.Combine(blockedRoot, "blocked-theme", "theme.json"), "{broken");
            var blockedStore = new LauncherThemePackStore();
            AssertThrows<LauncherThemePackValidationException>(
                () => blockedStore.LoadInstalled(),
                "damaged live theme cannot be overwritten by recovery");
            Assert(Directory.Exists(blockedBackup) &&
                   File.Exists(Path.Combine(blockedBackup, "blocked-old.webp")),
                "preserved backup is not cleaned when the destination is damaged");

            // A redundant validated backup is removed only when the live destination validates.
            var redundantRoot = Path.Combine(testRoot, "redundant-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", redundantRoot);
            CreateThemeDirectory(Path.Combine(redundantRoot, "redundant-theme"),
                "redundant-theme", "Current", "current.webp", "loop.webp");
            CreateThemeDirectory(Path.Combine(redundantRoot, ".staging-backup-" + Guid.NewGuid().ToString("N")),
                "redundant-theme", "Previous", "previous.webp", "loop.webp");
            Assert(new LauncherThemePackStore().LoadInstalled().Single().DisplayName == "Current",
                "valid live theme stays authoritative over its backup");
            AssertNoStagingDirectories(redundantRoot, "redundant verified backup is reclaimed");

            var ambiguous = new[] { "First", "Second" }.Select(label =>
            {
                var path = Path.Combine(redundantRoot, ".staging-backup-" + Guid.NewGuid().ToString("N"));
                CreateThemeDirectory(path, "redundant-theme", label, "previous.webp", "loop.webp");
                return path;
            }).ToArray();
            Assert(new LauncherThemePackStore().LoadInstalled().Single().DisplayName == "Current"
                && ambiguous.All(Directory.Exists), "competing backups are not automatically discarded");

            // Uninstall removes its verified stale backups so a later load cannot resurrect them.
            var uninstallRoot = Path.Combine(testRoot, "uninstall-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", uninstallRoot);
            CreateThemeDirectory(Path.Combine(uninstallRoot, "gone-theme"),
                "gone-theme", "Current", "current.webp", "loop.webp");
            var staleBackup = Path.Combine(uninstallRoot, ".staging-backup-" + Guid.NewGuid().ToString("N"));
            CreateThemeDirectory(staleBackup, "gone-theme", "Older", "older.webp", "loop.webp");
            var uninstallStore = new LauncherThemePackStore();
            Assert(uninstallStore.Uninstall("gone-theme"), "theme with stale backup uninstalls");
            Assert(!Directory.Exists(staleBackup) && !Directory.Exists(Path.Combine(uninstallRoot, "gone-theme")),
                "uninstall removes the stale exchange backup with the live theme");
            Assert(uninstallStore.LoadInstalled().Count == 0, "uninstall cannot resurrect the old backup");

            var orphanRoot = Path.Combine(testRoot, "orphan-store");
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", orphanRoot);
            var orphanBackup = Path.Combine(orphanRoot, ".staging-backup-" + Guid.NewGuid().ToString("N"));
            CreateThemeDirectory(orphanBackup, "orphan-theme", "Preserved", "preserved.webp", "loop.webp");
            var orphanStore = new LauncherThemePackStore();
            Assert(!orphanStore.Uninstall("orphan-theme") && Directory.Exists(orphanBackup),
                "uninstall of a missing live theme preserves its backup");
            CheckExtractionLeases(testRoot);
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", storePath);

            var confirmed = store.LoadInstalled().Single(item => item.Id == installed.Id);
            string currentManifest = Path.Combine(confirmed.RootPath, "theme.json");
            File.AppendAllText(currentManifest, " ");
            AssertThrows<LauncherThemePackStoreException>(() => store.Uninstall(installed.Id, confirmed: confirmed),
                "changed manifest rejects stale removal");
            var replacement = store.LoadInstalled().Single(item => item.Id == installed.Id);
            {
                LauncherThemePackIncompatibility[] blocked = [new("first", "First", "9"), new("second", "Second", "9")];
                int attempts = 0, forgotten = 0, failures = 0;
                var selection = new[] { "first", "second" };
                var partial = await ThemeRemoval.RunAsync(selection, [], blocked, (id, item, pack, _) =>
                {
                    attempts++;
                    if (id == "first") throw new IOException();
                    return Task.FromResult(item == blocked[1] && pack == null);
                }, () => true, _ => false, _ => forgotten++, _ => failures++, default);
                Assert(partial.Removed == 1 && attempts == 2 && forgotten == 1 && failures == 1, "partial uninstall");
                foreach (bool shutdown in new[] { false, true })
                {
                    using var stop = new CancellationTokenSource();
                    attempts = forgotten = 0;
                    bool current = true;
                    var stale = await ThemeRemoval.RunAsync(selection, [], blocked, (_, _, _, _) =>
                    {
                        attempts++;
                        if (shutdown) stop.Cancel(); else current = false;
                        return Task.FromResult(true);
                    }, () => current, _ => false, _ => forgotten++, _ => failures++, stop.Token);
                    Assert(stale.State == ThemeRemoval.Status.Stale && attempts == 1 && forgotten == 0,
                        "stop or replacement suppresses stale completion");
                }
                Console.WriteLine("PASS batch uninstall, partial failure, stale inventory and shutdown");
            }
            await CheckSceneSyncAsync();
            var session = new ThemeCatalogSession();
            var earlier = session.ScanAsync(default);
            var latest = await session.ScanAsync(default);
            Assert(!session.IsCurrent(await earlier, default) && session.IsCurrent(latest, default),
                "scan request order wins over observation order");
            Assert(!session.Publish(latest, new CancellationToken(true)) && session.Publish(latest, default) &&
                !session.Publish(await earlier, default) && !session.Publish(latest, default) &&
                ReferenceEquals(session.Current, latest), "only latest catalog published once");
            Assert(await session.RemovePluginThemeAsync(replacement.Id.ToUpperInvariant(), id => id == replacement.Id,
                default) is null && Directory.Exists(replacement.RootPath), "busy theme retained");
            Assert(!session.IsCurrent(latest, new CancellationToken(true)) &&
                !new ThemeInventory(0, false, [], []).Missing(installed.Id) &&
                !new ThemeInventory(0, true, [], [new(installed.Id, "Blocked", "9")]).Missing(installed.Id) &&
                new ThemeInventory(0, true, [], []).Missing(installed.Id), "only a complete scan proves removal");
            try
            {
                await store.UninstallAsync(confirmed, default);
                throw new Exception("worker removed replacement");
            }
            catch (LauncherThemePackStoreException) { }
            using var cancelRemoval = new CancellationTokenSource();
            var gate = typeof(LauncherThemePackStore).GetProperty("SyncRoot",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store)!;
            using (var stop = new CancellationTokenSource())
            {
                Task<bool>? worker = null;
                Task<(ThemeRemoval.Status State, int Removed)> batch;
                lock (gate)
                {
                    batch = ThemeRemoval.RunAsync([replacement.Id], [replacement], [], (id, blocked, pack, token) =>
                        worker = store.UninstallAsync(id, blocked, pack, token), () => true, _ => false,
                        _ => throw new Exception("canceled theme forgotten"), error => throw error, stop.Token);
                    Assert(SpinWait.SpinUntil(() => worker?.Status == TaskStatus.Running, TimeSpan.FromSeconds(5)),
                        "batch uninstall reaches busy theme store");
                    stop.Cancel();
                }
                Assert(await batch.WaitAsync(TimeSpan.FromSeconds(5)) == (ThemeRemoval.Status.Stale, 0) &&
                    Directory.Exists(replacement.RootPath), "canceled batch keeps the theme after waiting for the store lock");
                Console.WriteLine("PASS batch uninstall canceled under store contention");
            }
            Task<bool> pendingRemoval;
            lock (gate)
            {
                pendingRemoval = store.UninstallAsync(replacement, cancelRemoval.Token);
                Assert(SpinWait.SpinUntil(() => pendingRemoval.Status == TaskStatus.Running, TimeSpan.FromSeconds(5)),
                    "worker reaches busy theme store without blocking caller");
                cancelRemoval.Cancel();
            }
            try
            {
                await pendingRemoval.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("canceled removal completed");
            }
            catch (OperationCanceledException) when (cancelRemoval.IsCancellationRequested) { }
            Console.WriteLine("PASS scan ordering, incompatible theme retention and cancellation during store contention");
            Assert(Directory.Exists(replacement.RootPath), "replacement survives stale and canceled requests");
            Assert(await store.UninstallAsync(replacement, default), "fresh confirmation removes replacement");
            Console.WriteLine("PASS exact HRESULT classification and transient move policy");
            Console.WriteLine("PASS capacity boundary and small-package install/reload/uninstall");
            Console.WriteLine("PASS transactional theme upgrade, ID/resource validation and swap recovery");
            Console.WriteLine("PASS unified entry, concurrent imports and interrupted-operation recovery");
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", null);
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private static async Task CheckLoadingVideoAsync(string root)
    {
        var storeRoot = Path.Combine(root, "video-store");
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", storeRoot);
        var store = new LauncherThemePackStore();
        var videoBytes = new byte[] { 0, 0, 0, 24 }; // Store validates inventory, decoding belongs to the renderer.
        Dictionary<string, object?> Manifest(string? video = "media/loading.mp4") => new()
        {
            ["schemaVersion"] = 1, ["id"] = "minecraft-loading", ["displayName"] = "Minecraft",
            ["gameVariant"] = "minecraft", ["loadingTextLayout"] = "VI", ["frameDurationMilliseconds"] = 42,
            ["gameLaunchLoopVideo"] = video, ["gameLaunchAudioTracks"] = new[] { "media/music.m4a" },
            ["buttonSounds"] = Array.Empty<object>()
        };
        string Package(string name, Dictionary<string, object?> manifest, bool includeVideo = true,
            bool extra = false, string videoEntry = "media/loading.mp4")
        {
            var path = Path.Combine(root, name + ".vitheme");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(archive.CreateEntry("theme.json").Open(), new UTF8Encoding(false)))
                writer.Write(JsonSerializer.Serialize(manifest));
            if (includeVideo)
                using (var media = archive.CreateEntry(videoEntry).Open()) media.Write(videoBytes);
            using (var audio = archive.CreateEntry("media/music.m4a").Open()) audio.WriteByte(1);
            if (extra)
                using (var unused = archive.CreateEntry("unused.mp4").Open()) unused.WriteByte(1);
            return path;
        }

        var archivePath = Package("loading-video", Manifest());
        var installed = await store.InstallArchiveAsync(archivePath);
        Assert(installed.GameVariant == "minecraft" && installed.GameLaunchLoopVideo == "media/loading.mp4" &&
            installed.LauncherIntroFrames.Count == 0 && installed.LauncherIntroVideo is null &&
            installed.GameLaunchLoopFrames.Count == 0 && installed.GameLaunchAudioTracks.Single() == "media/music.m4a",
            "loading-only theme installs with independent audio and no fake intro or frame sequence");
        Assert(installed.RootPath == Path.Combine(storeRoot, installed.Id) &&
            store.LoadInstalled().Single().GameLaunchLoopVideo == installed.GameLaunchLoopVideo,
            "published pack copy and reload retain the loading-video field");
        var upgraded = await store.UpgradeArchiveAsync(archivePath, installed.Id);
        Assert(upgraded.GameLaunchLoopVideo == installed.GameLaunchLoopVideo,
            "transactional reinstall retains the loading-video field");
        var exported = Path.Combine(root, "exported-video.vitheme");
        ZipFile.CreateFromDirectory(upgraded.RootPath, exported);
        Assert(store.Uninstall(installed.Id), "video theme uninstalls");
        var reimported = await store.InstallArchiveAsync(exported);
        Assert(reimported.GameLaunchLoopVideo == "media/loading.mp4" &&
            File.ReadAllBytes(Path.Combine(reimported.RootPath, "media", "loading.mp4")).SequenceEqual(videoBytes),
            "exported theme inventory and video survive reimport");
        Assert(store.Uninstall(installed.Id), "exported video theme uninstalls");

        var badPaths = new[] { "../escape.mp4", "/absolute.mp4", "C:/outside.mp4",
            "https://example.invalid/video.mp4", "media/../loading.mp4", "media/loading.mp4?query=1",
            "media/%2e%2e/loading.mp4", "media/loading#part.mp4", "theme.json", "media/script.js", "" };
        for (var index = 0; index < badPaths.Length; index++)
        {
            // These two names are legal Windows files: provide matching entries so
            // rejection proves URL ambiguity is blocked, not merely a missing file.
            var entry = badPaths[index].Contains('%') || badPaths[index].Contains('#')
                ? badPaths[index] : "media/loading.mp4";
            var bad = Package("invalid-video-" + index, Manifest(badPaths[index]), videoEntry: entry);
            await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(bad),
                "unsafe loading-video reference " + index);
        }
        var missing = Package("missing-video", Manifest(), includeVideo: false);
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(missing),
            "missing loading video cannot install");
        var duplicate = Manifest();
        duplicate["launcherIntroVideo"] = "media/loading.mp4";
        var duplicatePath = Package("duplicate-video", duplicate);
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(duplicatePath),
            "loading video cannot share the intro playback reference");
        duplicate = Manifest();
        duplicate["optionalFiles"] = new[] { "media/loading.mp4" };
        duplicatePath = Package("duplicate-optional", duplicate);
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(duplicatePath),
            "loading video cannot be duplicated as an optional file");
        var unusedPath = Package("unused-video", Manifest(), extra: true);
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(unusedPath),
            "video mode still rejects unreferenced package files");
        var emptyPath = Package("missing-playback", Manifest(null));
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(emptyPath),
            "video mode does not permit a package without any playback source");
        var introOnly = Manifest(null);
        introOnly["launcherIntroVideo"] = "media/loading.mp4";
        var introOnlyPath = Package("intro-without-loop", introOnly);
        await AssertThrowsAsync<LauncherThemePackValidationException>(() => store.InstallArchiveAsync(introOnlyPath),
            "an intro video still cannot replace the required game loading sequence");
        var oldPath = Path.Combine(root, "old-frames.vitheme");
        CreateSmallPackage(oldPath);
        Assert((await store.InstallArchiveAsync(oldPath)).GameLaunchLoopVideo is null,
            "existing frame themes remain installable");
        AssertNoStagingDirectories(storeRoot, "video validation failures leave no staging directories");

        var catalogJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            packs = new[] { new { id = "minecraft-loading", displayName = "Minecraft", gameVariant = "minecraft",
                version = "test", sizeBytes = 100, sha256 = new string('a', 64),
                url = "theme-packs/minecraft-loading/test/minecraft.vitheme" } }
        });
        Assert(LauncherThemeCatalog.Parse(catalogJson, new Uri("https://example.invalid/")).Packs.Single().GameVariant == "minecraft",
            "catalog accepts the Minecraft variant");
        Console.WriteLine("PASS loading-video install/reload/reinstall/export/reimport, path and inventory safety, legacy compatibility and catalog");
    }

    private static LauncherThemePack SoundSource(string id) => new(
        id, id, "vi", null, null, LauncherThemeLoadingTextLayout.Vi, 0, null, null, [], [], [], [], [],
        [new LauncherThemeSound(LauncherThemeDefaults.SoundProfileId, "VI", "selected", "Click", "click.wav")], id);

    private static void CheckSoundSources()
    {
        const string profile = LauncherThemeDefaults.SoundProfileId;
        var first = SoundSource("first");
        var second = SoundSource("second");
        var collision = SoundSource("launcher-ui");
        LauncherThemePack[] installed = [first, second, collision];
        LauncherThemePack? Resolve(ThemeSoundSelection choice) =>
            LauncherThemeDefaults.ResolveSoundPack(installed, first, choice.ProfileId, choice.PackId);

        var legacy = new ThemeSoundSelection(profile, null);
        var builtIn = new ThemeSoundSelection(profile, ThemeSoundSelection.BuiltInPackId);
        var bundled = Resolve(builtIn);
        Assert(builtIn.Pin(installed, first) == builtIn &&
            (bundled == null || bundled.Id == ThemeSoundSelection.BuiltInPackId),
            "built-in audio cannot be replaced by a third-party provider");
        Assert(Resolve(builtIn.Apply(first, useSounds: false)) == bundled,
            "applying visuals without audio keeps the built-in preference");
        Assert(Resolve(builtIn.Apply(second, useSounds: true)) == second, "explicit audio sync selects its own source");
        Assert(legacy.Pin(installed, second) == builtIn && legacy.Pin(installed, null) == builtIn,
            "legacy GTA VI preferences retain the reserved provider");
        Assert(Resolve(default) is null && Resolve(default(ThemeSoundSelection).Apply(first, false)) is null,
            "Off remains silent until explicitly changed");
        var chosen = ThemeSoundSelection.From(collision, profile);
        Assert(chosen.Key != builtIn.Key && Resolve(chosen) == collision,
            "even a package named launcher-ui is separately selectable");
        Assert(LauncherThemeDefaults.ResolveSoundPack([first], first, profile, chosen.PackId) is null,
            "removing the selected provider does not silently substitute a different package");
        var restored = JsonSerializer.Deserialize<ThemeSoundSelection>(JsonSerializer.Serialize(chosen));
        Assert(Resolve(restored) == collision, "persisted source resolves again on reinstall");
        var families = new[] { "gta-iv", "gta-v", "gta-vi" };
        var classics = new[] { "iv-classic", "ol-classic", "v-classic", "v-new-classic", "v-legacy-classic", "vi-classic" }
            .Select(id => new LauncherThemePack(id, id, id.Split("-classic")[0], null, null, LauncherThemeLoadingTextLayout.Vi,
                0, null, null, [], [], [], [], [], families.Select(f => new LauncherThemeSound(f, f, "select", f, f + ".wav")), id))
            .ToArray();
        Assert(classics.All(p => p.ButtonSounds.Single().ProfileId == LauncherThemePack.ClassicProfile(p.Id)),
            "old classic archives may expose only their own game's sounds");
        var selected = new ThemeSoundSelection("gta-v", "v-new-classic");
        var options = LauncherThemeDefaults.SoundOptions(classics, selected).Where(o => o.Pack != bundled).ToArray();
        Assert(options.Length == 3 && options.Select(o => o.Sound.ProfileId).ToHashSet().SetEquals(families) &&
            options.Single(o => o.Sound.ProfileId == "gta-v").Pack.Id == selected.PackId &&
            options.Single(o => o.Sound.ProfileId == profile).Pack == classics[^1],
            "one stock profile per game with stable V selection and the installed VI archive");
        Assert(LauncherThemeDefaults.ResolveSoundPack([], classics[^1], profile, classics[^1].Id) is null,
            "a stale active theme cannot play audio after uninstall");
        var vi = ThemeSoundSelection.From(classics[^1], profile);
        Assert(vi.PackId == "vi-classic" && default(ThemeSoundSelection).Apply(classics[^1], true) == vi &&
            LauncherThemeDefaults.ResolveSoundPack(classics, null, profile, vi.PackId) == classics[^1] &&
            Resolve(vi) is null && builtIn.Pin(classics, classics[^1]) == builtIn,
            "VI sounds belong to the installed VI archive and cannot fall back to a custom pack");
        Assert(new ThemeSoundSelection("gta-iv", "v-new-classic").Pin(classics, null).PackId == "iv-classic" &&
            new ThemeSoundSelection(profile, "ol-classic").Pin(classics, null) == vi &&
            legacy.Pin(classics, classics[^1]) == builtIn &&
            default(ThemeSoundSelection).Apply(classics[1], true).ProfileId == "gta-v" &&
            LauncherThemeDefaults.SoundOptions([.. classics, first, second], selected).Count(o => o.Pack != bundled) == 5,
            "migrate wrong legacy provider and retain custom providers");
        Console.WriteLine("PASS: legacy, duplicate, explicitly synced and missing installed sound providers");
    }

    private sealed class ByteLog : List<long>, IProgress<long>
    {
        public void Report(long value) => Add(value);
    }

    private static async Task CheckWelcomeThemeAsync(string root)
    {
        CheckSoundSources();
        var fixture = Path.Combine(root, "ui-audio");
        var folder = Directory.CreateDirectory(Path.Combine(fixture, "assets", "sounds", "gta-vi"));
        foreach (string action in new[] { "select", "selected", "progress", "back", "toggle" })
        {
            Assert(LauncherThemeDefaults.LoadBuiltInSounds(fixture) == null, "partial audio is not offered");
            File.WriteAllBytes(Path.Combine(folder.FullName, action + ".mp3"), [1, 2, 3]);
        }
        Assert(LauncherThemeDefaults.LoadBuiltInSounds(fixture)?.ButtonSounds.Count == 5, "complete audio offers five events");
        var bundled = LauncherThemeDefaults.SoundOptions([], default).SingleOrDefault().Pack;
        Assert((bundled != null) == LauncherThemeDefaults.HasBuiltInSounds() &&
               LauncherThemeDefaults.EffectiveSound([], null, "theme", default).Pack == bundled,
            "the default follows available bundled audio");
        Assert(LauncherThemeDefaults.ResolveSoundPack([], null, null) is null &&
               LauncherThemeDefaults.ResolveSoundPack([], null, "gta-v") is null,
            "off and unavailable profiles do not fall back to GTA VI");
        Console.WriteLine("PASS bundled audio availability and explicit mute");

        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", Path.Combine(root, "welcome-store"));
        var store = new LauncherThemePackStore();
        var cache = Path.Combine(root, "welcome-cache");
        var path = Path.Combine(root, "welcome.vitheme");
        CreatePackage(path, "vi-classic", "GTA VI", "intro.webp", "loop.webp");
        var handler = new ThemeServer(File.ReadAllBytes(path));
        using var http = new HttpClient(handler);
        var client = new LauncherThemeCatalogClient(http, "https://example.invalid/theme-packs/themes.json");
        var bytes = new ByteLog();
        var batch = new WelcomeThemeDownloadProgress(bytes);
        async Task Install(CancellationToken token = default)
        {
            var entry = (await client.FetchAsync(token)).Packs.Single();
            batch.BeginItem();
            await ThemePackageInstall.RunAsync(client, store, entry, cache, batch, token);
        }
        await AssertThrowsAsync<OperationCanceledException>(() => Install(new CancellationToken(true)),
            "cancelled welcome installation cannot install a theme");
        handler.BadHash = true;
        await AssertThrowsAsync<LauncherThemeDownloadException>(() => Install(), "bad SHA-256 blocks the welcome download");
        Assert(store.LoadInstalled().Count == 0 && !Directory.EnumerateFileSystemEntries(cache).Any(),
            "corrupt downloads leave no archive, record or staging directory");
        handler.BadHash = false;
        await Install();
        long size = handler.Package.Length;
        Assert(bytes.SequenceEqual(new[] { size, 2 * size }),
            "a fully downloaded pack that failed validation still counts towards transferred bytes");
        batch.BeginItem();
        batch.Report(new(70, 100));
        batch.Report(new(35, 100)); // Out-of-order parallel callbacks.
        batch.BeginItem(); // Network failure after a partial transfer.
        batch.Report(new(10, 200));
        Assert(bytes.TakeLast(2).SequenceEqual(new[] { 2 * size + 70, 2 * size + 80 }),
            "a partial transfer and out-of-order reports cannot rewind the batch");
        batch = new WelcomeThemeDownloadProgress(bytes);
        batch.BeginItem();
        batch.Report(new(1, 200));
        Assert(bytes[^1] == 1, "a retry starts a fresh attempt");
        Assert(store.LoadInstalled().Single().Id == "vi-classic" &&
               new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json")).Version("vi-classic") == "test",
            "welcome installs the official theme and records its version");
        await AssertThrowsAsync<LauncherThemePackAlreadyInstalledException>(() => Install(),
            "a concurrent local import is never replaced");
        Assert(Directory.EnumerateFileSystemEntries(cache).Count() == 1, "only the install record remains");
        var second = Path.Combine(root, "second.vitheme");
        CreatePackage(second, "second", "Second", "intro.webp", "loop.webp");
        handler.Id = "second";
        handler.Package = File.ReadAllBytes(second);
        handler.BadHash = true;
        await AssertThrowsAsync<LauncherThemeDownloadException>(() => Install(), "a failed second pack is isolated");
        Assert(store.LoadInstalled().Single().Id == "vi-classic", "the first installation survives");
        handler.BadHash = false;
        var secondEntry = (await client.FetchAsync(default)).Packs.Single();
        byte[] secondBytes = handler.Package;
        CreatePackage(second, "third", "Third", "intro.webp", "loop.webp");
        handler.Id = "third";
        handler.Package = File.ReadAllBytes(second);
        var thirdEntry = (await client.FetchAsync(default)).Packs.Single();
        var retry = new WelcomeThemeBatch(client, store, cache, [secondEntry, thirdEntry]);
        int failures = 0;
        Assert(!await retry.DownloadAsync(bytes, (_, _) => throw new Exception("canceled work"), (_, _) => failures++,
            new CancellationToken(true)), "canceled welcome batch stops");
        Assert(await retry.DownloadAsync(bytes, (_, _) => { }, (_, _) => failures++, default)
            && failures == 1 && retry.Pending.Single().Id == "second" &&
            store.LoadInstalled().Any(p => p.Id == "third"), "bad second pack does not block third");
        int refreshes = 0;
        bool active = true;
        Task<bool> Refresh() { refreshes++; return Task.FromResult(true); }
        Task<bool> Skip() => Task.FromResult(false);
        Task<bool> Done() => Task.FromResult(true);
        bool Installed(string id) => id == "third";
        Assert(await retry.RunAsync("third", Skip, Refresh, _ => throw new Exception(), Installed, () => active) is null
            && refreshes == 1, "cancel refreshes completed installs without applying");
        Assert(await retry.RunAsync("third", Done, Skip, _ => throw new Exception(), Installed, () => active) is null,
            "failed inventory blocks apply");
        Assert(await retry.RunAsync("third", Done, Refresh, _ => Skip(), Installed, () => active) == "third",
            "declining retry keeps successful selection");
        Assert(await retry.RunAsync("third", Done, Refresh, _ => { active = false; return Done(); }, Installed,
            () => active) is null, "late retry rejected");
        active = true;
        var prompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRun = retry.RunAsync("third", Done, Refresh, _ => prompt.Task, Installed, () => active);
        Assert(await retry.RunAsync("third", () => throw new Exception(), Refresh, _ => Skip(), Installed, () => active)
            is null, "concurrent welcome flow rejected");
        prompt.SetResult(false);
        Assert(await firstRun == "third", "original request remains active");
        handler.Package = secondBytes;
        int attempts = 0;
        Assert(await retry.RunAsync(null, () => retry.DownloadAsync(bytes, (_, _) => attempts++, (_, _) => failures++, default),
            Refresh, _ => Skip(), _ => throw new Exception(), () => active) is null &&
            attempts == 1 && failures == 1 && retry.Pending.Count == 0, "download only retries failed item without applying");
        Assert(store.LoadInstalled().Select(p => p.Id).Order().SequenceEqual(new[] { "second", "third", "vi-classic" }) &&
               new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json")).Version("second") == "test",
            "retry installs only the selected second pack");
        Console.WriteLine("PASS welcome theme selection, partial failure, retry, version and cache cleanup");
    }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    private static async Task CheckCatalogRoutesAsync(string root)
    {
        const string key = "theme-packs/demo/1/demo.vitheme";
        const string ticket = "theme-package-test-ticket";
        byte[] bytes = "theme fixture"u8.ToArray();
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var pack = new { id = "demo", displayName = "Demo", gameVariant = "vi", version = "1",
            sizeBytes = bytes.Length, url = key, sha256 };
        static HttpResponseMessage Json(object value) => new() { Content = new StringContent(JsonSerializer.Serialize(value)) };
        string scenario = "empty";
        int v2Requests = 0;
        using var midRead = new CancellationTokenSource();
        using var nextSession = new CancellationTokenSource();
        using var feeds = new HttpClient(new RouteHandler(request =>
        {
            bool v2 = request.RequestUri!.AbsolutePath.EndsWith("themes-v2.json", StringComparison.Ordinal);
            if (v2) v2Requests++;
            if (v2 && scenario == "cancel-second") midRead.Cancel();
            if (v2 && scenario == "reconnect") OnlineOperation.CatalogSession = nextSession.Token;
            if (scenario == "offline" || scenario == (v2 ? "no-v2" : "no-classic"))
                throw new HttpRequestException("offline");
            if (!v2) return Json(new { packs = scenario == "empty" ? Array.Empty<object>() : new object[] { pack } });
            return Json(new { packs = new[] {
                new { id = "coast", displayName = "Coast", themeSchema = 2, version = "1", sizeBytes = bytes.Length,
                    url = "theme-packs/coast/1/coast.vitheme", sha256 },
                new { id = "demo", displayName = "Duplicate", themeSchema = 2, version = "1", sizeBytes = bytes.Length,
                    url = key, sha256 }
            } });
        }));
        var combined = new LauncherThemeCatalogClient(feeds, LauncherThemeCatalog.DefaultUrl);
        var empty = await combined.FetchCombinedAsync(default);
        Assert(!empty.Partial && empty.Packs.Count == 2 && empty.Packs.All(p => p.ThemeSchema == 2),
            "empty classic feed still lists v2 themes");
        scenario = "both";
        var both = await combined.FetchCombinedAsync(default);
        Assert(!both.Partial && both.Packs.Count == 2 && both.Packs.Single(p => p.Id == "demo").ThemeSchema == 1,
            "classic IDs stay reserved across feeds");
        scenario = "no-classic";
        OnlineOperation.CatalogResults.Clear();
        var modern = await combined.FetchCombinedAsync(default);
        Assert(modern.Partial && modern.Packs.Count == 2, "v2 still available without classic");
        scenario = "no-v2";
        var classic = await combined.FetchCombinedAsync(default);
        Assert(classic.Partial && classic.Packs.Single().Id == "demo", "classic still available without v2");
        Assert(OnlineOperation.CatalogResults.SequenceEqual([true, true]),
            "each partial result reports exactly one healthy theme operation");
        int before = v2Requests;
        int observed = 0;
        var isolated = await new LauncherThemeCatalogClient(feeds, LauncherThemeCatalog.DefaultUrl + "?custom=1")
            .FetchCombinedAsync(default, (_, _) => observed++, (_, _) => observed++);
        Assert(!isolated.Partial && isolated.Packs.Count == 1 && before == v2Requests && observed == 0,
            "custom feed stays isolated from official routes and cache");
        scenario = "cancel-second";
        await AssertThrowsAsync<OperationCanceledException>(() => combined.FetchCombinedAsync(midRead.Token,
            (_, _) => observed++, (_, _) => observed++), "cancellation while the second feed is loading");
        Assert(observed == 0, "a cancelled pair never publishes its first result");
        scenario = "reconnect";
        OnlineOperation.CatalogResults.Clear();
        try
        {
            await AssertThrowsAsync<LauncherThemeCatalogException>(() => combined.FetchCombinedAsync(default,
                (_, _) => observed++, (_, _) => observed++), "reconnect rejects a stale theme response");
            Assert(observed == 0 && OnlineOperation.CatalogResults.Count == 0,
                "an old session cannot write caches or affect the current network status");
        }
        finally { OnlineOperation.CatalogSession = default; }
        scenario = "no-classic";
        var callbacks = new List<string>();
        var resilient = await combined.FetchCombinedAsync(default, (modernFeed, _) =>
        {
            callbacks.Add(modernFeed ? "cached-v2" : "cached-classic");
            throw new IOException("cache is unavailable");
        }, (modernFeed, _) =>
        {
            callbacks.Add(modernFeed ? "failed-v2" : "failed-classic");
            throw new InvalidOperationException("diagnostics are unavailable");
        });
        Assert(resilient.Partial && resilient.Packs.Count == 2 &&
            callbacks.SequenceEqual(["failed-classic", "cached-v2"]),
            "observer errors do not retry or discard a healthy directory");
        scenario = "offline";
        OnlineOperation.CatalogResults.Clear();
        await AssertThrowsAsync<LauncherThemeCatalogException>(() => combined.FetchCombinedAsync(default), "both feeds failed");
        Assert(OnlineOperation.CatalogResults.SequenceEqual([false]), "a whole outage reports one failure");
        await AssertThrowsAsync<OperationCanceledException>(() => combined.FetchCombinedAsync(new CancellationToken(true)),
            "combined fetch propagates cancellation");

        using var cancel = new CancellationTokenSource();
        string mode = "tls";
        int origins = 0, mirrors = 0, quota = 0, tickets = 0, downloads = 0;
        using var client = new HttpClient(new RouteHandler(request =>
        {
            Assert(request.Headers.Authorization == null && !request.Headers.Contains("X-Repository-Ticket") &&
                !request.Headers.Contains("Cookie"), "catalogue and R2 are anonymous");
            if (request.RequestUri!.AbsoluteUri == "https://vi.ramirinko.top/api/launcher/catalog/themes.json")
            {
                mirrors++;
                return Json(new { packs = new[] { pack, pack with { id = "bad", url = "https://vi.ramirinko.top/theme-packs/bad/1/a.vitheme" } } });
            }
            origins++;
            if (mode == "invalid") return Json(new { invalid = true });
            if (mode == "cancel") cancel.Cancel();
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS reset");
        }));
        var official = new LauncherThemeCatalogClient(client, LauncherThemeCatalog.DefaultUrl);
        var catalog = await official.FetchAsync(default);
        var entry = catalog.Packs.Single();
        Assert(entry.Url.AbsoluteUri == RepositoryDownloadRoutes.R2Root + key && catalog.Skipped == 1,
            "the fallback preserves R2 relative keys and rejects mirror-owned pack URLs");
        RepositoryDownloadRoutes.TestMirror = () => new RouteHandler(request =>
        {
            Assert(request.RequestUri!.Host == RepositoryDownloadRoutes.EdgeHost &&
                !request.Headers.Contains("X-Repository-Grant"), "direct IP uses guest quota");
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/repository/quota":
                    quota++;
                    return Json(new { usedBytes = 0, limitBytes = 1500000000, remainingBytes = 1500000000, resetAt = DateTimeOffset.UtcNow });
                case "/api/repository/ticket":
                    tickets++;
                    Assert(request.Method == HttpMethod.Post, "ticket requested before transfer");
                    return Json(new { ticket });
                default:
                    downloads++;
                    Assert(request.RequestUri.AbsoluteUri == RepositoryDownloadRoutes.CcRoot + key &&
                        request.Headers.GetValues("X-Repository-Ticket").Single() == ticket, "ticket sent to the matching CC file");
                    return new() { Content = new ByteArrayContent(bytes) };
            }
        });
        try
        {
            string file = await official.DownloadAsync(entry, root, null, default);
            Assert(File.ReadAllBytes(file).SequenceEqual(bytes) && origins == 2 && quota == 1 && tickets == 1 && downloads == 1,
                "TLS failures on both catalogue and package fall back to a verified CC download");
        }
        finally { RepositoryDownloadRoutes.TestMirror = null; }
        mode = "invalid";
        await official.FetchAsync(default);
        var custom = new LauncherThemeCatalogClient(client, LauncherThemeCatalog.DefaultUrl + "?custom=1");
        await AssertThrowsAsync<LauncherThemeCatalogException>(() => custom.FetchAsync(default), "custom URL stays isolated");
        mode = "cancel";
        await AssertThrowsAsync<OperationCanceledException>(() => official.FetchAsync(cancel.Token), "caller cancellation stops the route loop");
        Assert(mirrors == 2 && origins == 5, "invalid official document retries, custom and cancelled requests do not");
    }

    private sealed class ThemeServer(byte[] bytes) : HttpMessageHandler
    {
        internal bool BadHash { get; set; }
        internal string Id { get; set; } = "vi-classic";
        internal byte[] Package { get; set; } = bytes;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = new
            {
                id = Id, displayName = Id, gameVariant = "vi", version = "test",
                sizeBytes = Package.Length, url = $"theme-packs/{Id}/test/{Id}.vitheme",
                sha256 = BadHash ? new string('0', 64) : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Package))
            };
            return Task.FromResult(new HttpResponseMessage
            {
                Content = request.RequestUri!.AbsolutePath == "/theme-packs/themes.json"
                    ? new StringContent(JsonSerializer.Serialize(new { packs = new[] { item } }))
                    : new ByteArrayContent(Package)
            });
        }
    }

    private static void CheckExtractionLeases(string testRoot)
    {
        string root = Path.Combine(testRoot, "lease-store");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", root);
        var writer = new LauncherThemePackStore();
        var reader = new LauncherThemePackStore();
        string wrapper;
        using (var lease = writer.CreateStagingLease())
        {
            wrapper = Path.GetDirectoryName(lease.Name)!;
            string pack = Directory.CreateDirectory(Path.Combine(wrapper, "pack")).FullName;
            File.WriteAllText(Path.Combine(pack, "partial"), "incomplete");
            Assert(reader.LoadInstalled().Count == 0 && File.Exists(Path.Combine(pack, "partial")),
                "a second instance leaves an active extraction alone");
        }
        Assert(reader.LoadInstalled().Count == 0 && !Directory.Exists(wrapper),
            "after an interruption an unlocked partial extraction is reclaimed");

        using (var lease = writer.CreateStagingLease())
            wrapper = Path.GetDirectoryName(lease.Name)!;
        reader.LoadInstalled();
        Assert(!Directory.Exists(wrapper), "post-publish wrapper without a payload is reclaimed");

        string owner;
        using (var lease = writer.CreateStagingLease())
            owner = lease.Name;
        wrapper = Path.GetDirectoryName(owner)!;
        string payload = Directory.CreateDirectory(Path.Combine(wrapper, "pack")).FullName;
        string data = Path.Combine(payload, "partial");
        File.WriteAllText(data, "keep");
        string other = Directory.CreateDirectory(Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"))).FullName;
        string copied = Path.Combine(other, Path.GetFileName(owner));
        File.Copy(owner, copied);
        string note = Path.Combine(wrapper, "unknown.txt");
        File.WriteAllText(note, "not ours");
        reader.LoadInstalled();
        Assert(File.Exists(copied) && File.Exists(note) && File.Exists(data),
            "a copied proof and a wrapper with unrelated siblings are both preserved");
        File.Delete(note);
        var proof = File.ReadAllBytes(owner);
        File.WriteAllBytes(owner, proof[..^1]);
        reader.LoadInstalled();
        Assert(File.Exists(data), "a truncated proof cannot authorize deletion");
        File.WriteAllBytes(owner, proof);

        string link = Path.Combine(payload, "link");
        string outside = Directory.CreateDirectory(Path.Combine(testRoot, "external")).FullName;
        File.WriteAllText(Path.Combine(outside, "sentinel"), "keep");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Console.WriteLine("SKIP symbolic link creation unavailable");
        }
        if (Directory.Exists(link))
        {
            reader.LoadInstalled();
            Assert(Directory.Exists(link) && File.Exists(data) && File.Exists(owner) &&
                File.Exists(Path.Combine(outside, "sentinel")), "a nested link prevents even partial cleanup");
            Directory.Delete(link);
            Console.WriteLine("PASS extraction rejects nested links");
        }
        if (OperatingSystem.IsWindows())
        {
            using var busy = new FileStream(data, FileMode.Open, FileAccess.Read, FileShare.None);
            reader.LoadInstalled();
            Assert(File.Exists(data) && File.Exists(owner), "failed cleanup retains its proof");
        }
        reader.LoadInstalled();
        Assert(!Directory.Exists(wrapper) && File.Exists(copied), "retry reclaims only the owned extraction");
        Console.WriteLine("PASS interrupted extraction, exclusive lease, proof validation and retry");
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

    private static void CreateThemeDirectory(string directory, string id, string displayName,
        string introFrame, string loopFrame)
    {
        Directory.CreateDirectory(directory);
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
        File.WriteAllText(Path.Combine(directory, "theme.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllBytes(Path.Combine(directory, introFrame), [0]);
        File.WriteAllBytes(Path.Combine(directory, loopFrame), [0]);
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
