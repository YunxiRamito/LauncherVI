using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Plugins;

internal static class CompanionPluginChecks
{
    internal static void Run(string testRoot)
    {
        static void Require(bool cond, string message)
        {
            if (!cond)
                throw new InvalidOperationException(message);
        }

        static byte[] MakeZip(params (string Name, byte[] Bytes)[] entries)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, bytes) in entries)
                {
                    var entry = archive.CreateEntry(name);
                    using var stream = entry.Open();
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            return ms.ToArray();
        }

        static string Sha256Hex(byte[] data) =>
            Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        string dir = Path.Combine(testRoot, "companion-checks");
        Directory.CreateDirectory(dir);

        static void Register(ModTargetBuild build)
        {
            File.WriteAllText(Path.Combine(build.Directory, build.FileName), "test");
            LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = build.Repo, Version = build.Version, BuildId = build.BuildId, FileName = build.FileName,
                Directory = build.Directory, SizeBytes = 4
            });
        }

        static ModBridgeSnapshot Snapshot(WorkshopInstalledRecord record) => new()
        {
            ModId = record.Id, SelectedRepository = record.TargetRepo, SelectedVersion = record.TargetVersion,
            BuildId = record.TargetBuildId, SelectedBuildDirectory = record.InstalledPath,
            InstallId = LauncherWorkshopStore.ModInstallId(record), InstalledVersion = record.Version,
            InstallPath = record.InstalledPath,
            EnabledInSelectedRepo = record.Enabled, CanRepair = true
        };

        // 1. Catalog parsing: shorthand string, object entries, modes, localized reasons,
        //    dedup, self-ref rejection, invalid ID/mode/key rejection, non-mod rejection, max-8 cap.
        const string parseJson = """
            {
              "updatedAt": "2026-12-22T00:00:00Z",
              "items": [
                {
                  "id": "community.better-radio",
                  "kind": "mod",
                  "version": "2.1.0",
                  "packageMode": "mod-package",
                  "title": { "zh-CN": "Better Radio", "en": "Better Radio" },
                  "package": {
                    "url": "workshop/mods/community.better-radio/2.1.0/br.zip",
                    "sizeBytes": 1024,
                    "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                  },
                  "companionPlugins": [
                    "com.betterradio.quick",
                    "COM.BETTERRADIO.QUICK",
                    "community.better-radio",
                    "COMMUNITY.BETTER-RADIO",
                    "https://evil.example/drop.zip",
                    "../escape",
                    "bad/slash",
                    "a",
                    "trailing.",
                    { "id": "com.bad.mode", "mode": "optional" },
                    { "id": "com.bad.urlkey", "mode": "recommended", "url": "https://evil.example/p.zip" },
                    { "id": "com.bad.pkgkey", "package": { "url": "https://evil.example/p.zip" } },
                    {
                      "id": "com.betterradio.lyrics",
                      "mode": "required",
                      "reason": {
                        "zh-CN": "在主页显示实时歌词\n支持切歌",
                        "zh-TW": "在主頁顯示即時歌詞",
                        "en": "Live lyrics on Home screen",
                        "ja": "ホーム画面に歌詞を表示"
                      }
                    },
                    { "id": "com.betterradio.eq" },
                    "com.extra.4",
                    "com.extra.5",
                    "com.extra.6",
                    "com.extra.7",
                    "com.extra.8",
                    "com.extra.9-over-cap"
                  ]
                },
                {
                  "id": "com.plugin.with.companions",
                  "kind": "plugin",
                  "version": "1.0.0",
                  "companionPlugins": ["com.betterradio.quick"]
                },
                {
                  "id": "theme.with.companions",
                  "kind": "theme",
                  "version": "1.0.0",
                  "companionPlugins": ["com.betterradio.quick"]
                }
              ]
            }
            """;

        var parsed = LauncherWorkshopCatalogParser.ParseExtensionsJson(parseJson).Items;
        var brMod = parsed.Single(i => i.Id == "community.better-radio");
        var badPlugin = parsed.Single(i => i.Id == "com.plugin.with.companions");
        var badTheme = parsed.Single(i => i.Id == "theme.with.companions");

        Require(badPlugin.CompanionPlugins.Count == 0, "plugin items must not accept companionPlugins");
        Require(badTheme.CompanionPlugins.Count == 0, "theme items must not accept companionPlugins");
        Require(brMod.CompanionPlugins.Count == 8, $"expected max 8 valid unique companions, got {brMod.CompanionPlugins.Count}");
        Require(brMod.CompanionPlugins[0].Id == "com.betterradio.quick" && !brMod.CompanionPlugins[0].Required,
            "shorthand string companion must default to Required=false");
        Require(brMod.CompanionPlugins[1].Id == "com.betterradio.lyrics" && brMod.CompanionPlugins[1].Required,
            "object entry with mode=required must parse Required=true");
        Require(brMod.CompanionPlugins[1].LocalizedReason("zh-CN") == "在主页显示实时歌词 支持切歌",
            "multiline reason must be flattened to single line");
        Require(brMod.CompanionPlugins[1].LocalizedReason("zh-Hant") == "在主頁顯示即時歌詞",
            "zh-Hant must resolve zh-TW fallback cleanly");
        Require(brMod.CompanionPlugins[1].LocalizedReason("en") == "Live lyrics on Home screen",
            "English reason mismatch");
        Require(brMod.CompanionPlugins[1].LocalizedReason("ja") == "ホーム画面に歌詞を表示",
            "Japanese reason mismatch");
        Require(brMod.CompanionPlugins[2].Id == "com.betterradio.eq" && !brMod.CompanionPlugins[2].Required,
            "object entry omitting mode must default to Required=false");
        Require(!brMod.CompanionPlugins.Any(c => c.Id == "com.extra.9-over-cap"),
            "companionPlugins must enforce max 8 cap");

        // 2. Companion state resolution: NotInstalled / UpdateAvailable / Installed / Unavailable
        string pluginRoot = Path.Combine(dir, "plugins");
        string installedV1Dir = Path.Combine(pluginRoot, "com.comp.outdated");
        string installedCurrentDir = Path.Combine(pluginRoot, "com.comp.current");
        string installedNewerDir = Path.Combine(pluginRoot, "com.comp.newer");
        Directory.CreateDirectory(installedV1Dir);
        Directory.CreateDirectory(installedCurrentDir);
        Directory.CreateDirectory(installedNewerDir);

        WorkshopItem MakePlugin(string id, string version, string minLauncher = "0.3.0", string? url = null, string packageMode = "code-plugin", string kind = "plugin") =>
            new(
                Id: id, Kind: kind, PackageMode: packageMode, Version: version, MinLauncherVersion: minLauncher,
                Author: "Dev", Titles: new Dictionary<string, string> { ["zh-CN"] = id, ["en"] = id },
                Descriptions: new Dictionary<string, string>(), Categories: [], TargetRepos: [], Capabilities: [], Tags: [],
                SourceUrl: null,
                PackageUrl: url ?? $"https://dl.ramirinko.top/workshop/plugins/{id}/{version}/plugin.zip",
                PackageSha256: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                SizeBytes: 512, Downloads: 0, Featured: false, PublishedAt: "", Changelog: "");

        var pFresh = MakePlugin("com.comp.fresh", "1.0.0");
        var pOutdated = MakePlugin("com.comp.outdated", "2.1.0");
        var pCurrent = MakePlugin("com.comp.current", "2.1.0");
        var pNewerLocal = MakePlugin("com.comp.newer", "2.1.0");
        var pTooNew = MakePlugin("com.comp.toonew", "1.0.0", minLauncher: "99.0.0");
        var pUntrustedUrl = MakePlugin("com.comp.badurl", "1.0.0", url: "https://evil.example/plugin.zip");
        var radioUpdate = MakePlugin("better-radio", "2.0.6", kind: "mod") with
        {
            PackageMode = "mod-package",
            PackageUrl = "https://dl.ramirinko.top/workshop/mods/better-radio/2.0.6/radio.zip",
        };
        var quickUpdate = MakePlugin("com.betterradio.quick", "2.4.0");
        Require(LauncherWorkshopStore.UpdateCompanions(radioUpdate, [quickUpdate]).Single() == (quickUpdate, true) &&
            LauncherWorkshopStore.UpdateCompanions(quickUpdate, [radioUpdate]).Single() == (radioUpdate, true),
            "Both update rows show the author-confirmed pairing");
        Require(!LauncherWorkshopStore.UpdateCompanions(radioUpdate, [quickUpdate with { Version = "2.5.0" }]).Any(),
            "Do not imply unconfirmed version compatibility");
        var pairedMod = radioUpdate with
        {
            Id = "custom-radio", CompanionPlugins = [new(quickUpdate.Id, false, new Dictionary<string, string>())]
        };
        Require(LauncherWorkshopStore.UpdateCompanions(pairedMod, [quickUpdate]).Single() == (quickUpdate, false),
            "A catalog link alone never promises version compatibility");

        var pWrongKind = MakePlugin("com.comp.ismod", "1.0.0", kind: "mod");
        var pBundled = MakePlugin("com.launcher.danmaku", "1.0.0");
        var pBuiltIn = MakePlugin("com.comp.builtin", "1.0.0", packageMode: "builtin");
        var pLoadedHost = MakePlugin("com.comp.hostonly", "2.0.0");

        // A hint may point at an installable Workshop package, never an arbitrary or stale URL.
        var radioRecord = new WorkshopInstalledRecord { Kind = "mod", Id = "better-radio", Version = "2.0.3" };
        var legacyRadio = MakePlugin("better-radio", "2.0.3", kind: "mod");
        var quick = MakePlugin("com.betterradio.quick", "2.1.0");
        LauncherWorkshopStore.CompanionHint[] Hints(WorkshopItem[] catalog, params string[] installed) =>
            LauncherWorkshopStore.MissingCompanionHints([radioRecord], catalog, installed, "zh-CN", (_, fallback) => fallback).ToArray();
        Require(Hints([]).Single() is { TargetId: null } offline && !offline.Message.Contains("尚未上架"),
            "offline catalog is not evidence of an unpublished plugin");
        Require(Hints([legacyRadio]).Single() is { TargetId: null } pending && pending.Message.Contains("可独立使用"),
            "standalone legacy radio gets a non-blocking notice");
        Require(Hints([legacyRadio, quick]).Single().TargetId == quick.Id, "link to compatible companion");
        Require(Hints([legacyRadio, quick], "COM.BETTERRADIO.QUICK").Length == 0, "skip already installed companion");
        Require(Hints([legacyRadio, quick with { MinLauncherVersion = "99.0.0" }]).Single().TargetId == null,
            "incompatible plugin gets no link");
        Require(Hints([legacyRadio, quick with { PackageUrl = "https://evil.example/plugin.zip" }]).Single().TargetId == null,
            "untrusted plugin gets no link");
        radioRecord.SourceType = "local";
        Require(Hints([legacyRadio, quick]).Length == 0, "do not infer dependencies for local files");
        radioRecord.SourceType = "workshop";
        radioRecord.CompanionPlugins = [pFresh.Id, pFresh.Id, radioRecord.Id];
        Require(Hints([legacyRadio, quick, pFresh]).Single().TargetId == pFresh.Id,
            "explicit declarations override the fallback, ignoring self-references and duplicates");

        var resolveCatalog = new[] { pFresh, pOutdated, pCurrent, pNewerLocal, pTooNew, pUntrustedUrl, pWrongKind, pBundled, pBuiltIn, pLoadedHost };
        var resolveRecords = new List<WorkshopInstalledRecord>
        {
            new() { Id = "com.comp.outdated", Kind = "plugin", Version = "2.0.0", InstalledPath = installedV1Dir },
            new() { Id = "com.comp.current", Kind = "plugin", Version = "2.1.0", InstalledPath = installedCurrentDir },
            new() { Id = "com.comp.newer", Kind = "plugin", Version = "2.2.0", InstalledPath = installedNewerDir },
        };
        var loadedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["com.comp.hostonly"] = "1.5.0",
        };
        var currentVer = new Version(1, 0, 3, 4);

        var modForResolve = MakePlugin("community.test-mod", "1.0.0", kind: "mod", packageMode: "mod-package") with
        {
            CompanionPlugins =
            [
                new WorkshopCompanionPlugin("com.comp.fresh", true, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.outdated", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.current", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.newer", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.missing", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.toonew", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.badurl", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.ismod", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.launcher.danmaku", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.builtin", false, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.hostonly", false, new Dictionary<string, string>()),
            ],
        };

        var resolved = LauncherWorkshopCatalogParser.ResolveCompanionPlugins(
            modForResolve, resolveCatalog, resolveRecords,
            builtInPluginIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "com.comp.builtin" },
            loadedPluginVersions: loadedVersions,
            currentLauncherVersion: currentVer).ToDictionary(r => r.Declaration.Id, StringComparer.OrdinalIgnoreCase);

        Require(resolved["com.comp.fresh"].State == WorkshopCompanionState.NotInstalled && resolved["com.comp.fresh"].CanInstallOrUpdate,
            "fresh companion must resolve to NotInstalled");
        Require(resolved["com.comp.outdated"].State == WorkshopCompanionState.UpdateAvailable &&
                resolved["com.comp.outdated"].InstalledVersion == "2.0.0" && resolved["com.comp.outdated"].CanInstallOrUpdate,
            "outdated companion must resolve to UpdateAvailable");
        Require(resolved["com.comp.current"].State == WorkshopCompanionState.Installed && !resolved["com.comp.current"].CanInstallOrUpdate,
            "up-to-date companion must resolve to Installed");
        Require(resolved["com.comp.current"].IsCheckedByDefault && !resolved["com.comp.current"].IsSelectable,
            "installed companions must stay checked and disabled");
        Require(resolved["com.comp.newer"].State == WorkshopCompanionState.Installed,
            "newer local plugin must not be downgraded");
        Require(resolved["com.comp.missing"].State == WorkshopCompanionState.Unavailable && resolved["com.comp.missing"].UnavailableReason == "missing",
            "missing companion must resolve to Unavailable");
        Require(resolved["com.comp.toonew"].State == WorkshopCompanionState.Unavailable && resolved["com.comp.toonew"].UnavailableReason == "launcher-version",
            "companion requiring newer launcher must resolve to Unavailable");
        Require(resolved["com.comp.badurl"].State == WorkshopCompanionState.Unavailable && resolved["com.comp.badurl"].UnavailableReason == "package",
            "companion with untrusted package URL must resolve to Unavailable");
        Require(resolved["com.comp.ismod"].State == WorkshopCompanionState.Unavailable && resolved["com.comp.ismod"].PluginItem is null,
            "non-plugin item must never resolve as companion plugin");
        Require(resolved["com.launcher.danmaku"].State == WorkshopCompanionState.Unavailable && resolved["com.launcher.danmaku"].UnavailableReason == "bundled",
            "bundled widget ID must be rejected as Unavailable");
        Require(resolved["com.comp.builtin"].State == WorkshopCompanionState.Unavailable && resolved["com.comp.builtin"].UnavailableReason == "builtin",
            "built-in plugin must be rejected as Unavailable");
        Require(resolved["com.comp.hostonly"].State == WorkshopCompanionState.UpdateAvailable && resolved["com.comp.hostonly"].InstalledVersion == "1.5.0",
            "plugin loaded in host without workshop ledger must still detect update");

        // 3. Batch deduplication: merges recommended + required into required and keeps first non-empty reason
        var modBatchA = MakePlugin("mod.batch.a", "1.0.0", kind: "mod", packageMode: "mod-package") with
        {
            CompanionPlugins =
            [
                new WorkshopCompanionPlugin("com.comp.fresh", Required: false,
                    new Dictionary<string, string> { ["en"] = "Quick toggle" }),
            ],
        };
        var modBatchB = MakePlugin("mod.batch.b", "1.0.0", kind: "mod", packageMode: "mod-package") with
        {
            CompanionPlugins =
            [
                new WorkshopCompanionPlugin("com.comp.fresh", Required: true, new Dictionary<string, string>()),
                new WorkshopCompanionPlugin("com.comp.outdated", Required: false, new Dictionary<string, string>()),
            ],
        };
        var batchResolved = LauncherWorkshopStore.CollectBatchCompanions(
            [modBatchA, modBatchB], resolveCatalog, resolveRecords, currentLauncherVersion: currentVer);
        Require(batchResolved.Count == 2, $"expected 2 deduplicated batch companions, got {batchResolved.Count}");
        Require(batchResolved[0].Declaration.Id == "com.comp.fresh" &&
                batchResolved[0].Declaration.Required &&
                batchResolved[0].Declaration.LocalizedReason("en") == "Quick toggle",
            "batch merge must escalate Required=true and preserve non-empty localized reason");

        // 4. Shared-companion protection & last-build uninstall linkage
        string repo1Dir = Path.Combine(dir, "repo1");
        string repo2Dir = Path.Combine(dir, "repo2");
        string sharedPluginDir = Path.Combine(pluginRoot, "com.shared.companion");
        string localPluginDir = Path.Combine(pluginRoot, "com.local.untracked");
        Directory.CreateDirectory(Path.Combine(repo1Dir, "mods"));
        Directory.CreateDirectory(Path.Combine(repo2Dir, "mods"));
        Directory.CreateDirectory(sharedPluginDir);
        Directory.CreateDirectory(localPluginDir);
        File.WriteAllText(Path.Combine(repo1Dir, "mods", "a.dll"), "modA1");
        File.WriteAllText(Path.Combine(repo2Dir, "mods", "a.dll"), "modA2");
        File.WriteAllText(Path.Combine(repo1Dir, "mods", "b.dll"), "modB1");

        var modARec1 = new WorkshopInstalledRecord
        {
            Id = "mod.a", Kind = "mod", SourceType = "workshop", DisplayName = "Mod A", Version = "1.0.0",
            TargetRepo = "demo/repo1", InstalledPath = repo1Dir, Files = ["mods/a.dll"],
            CompanionPlugins = ["com.shared.companion"],
        };
        var modARec2 = new WorkshopInstalledRecord
        {
            Id = "mod.a", Kind = "mod", SourceType = "workshop", DisplayName = "Mod A", Version = "1.0.0",
            TargetRepo = "demo/repo2", InstalledPath = repo2Dir, Files = ["mods/a.dll"],
            CompanionPlugins = ["com.shared.companion"],
        };
        var modBRec1 = new WorkshopInstalledRecord
        {
            Id = "mod.b", Kind = "mod", SourceType = "workshop", DisplayName = "Mod B", Version = "1.0.0",
            TargetRepo = "demo/repo1", InstalledPath = repo1Dir, Files = ["mods/b.dll"],
            CompanionPlugins = ["com.shared.companion"],
        };
        var sharedPluginRec = new WorkshopInstalledRecord
        {
            Id = "com.shared.companion", Kind = "plugin", SourceType = "workshop", DisplayName = "Shared Companion",
            Version = "1.0.0", InstalledPath = sharedPluginDir,
        };
        var localPluginRec = new WorkshopInstalledRecord
        {
            Id = "com.local.untracked", Kind = "plugin", SourceType = "local", DisplayName = "Local Plugin",
            Version = "1.0.0", InstalledPath = localPluginDir,
        };

        var sharedCatalog = new[]
        {
            MakePlugin("com.shared.companion", "1.0.0") with { Titles = new Dictionary<string, string> { ["zh-CN"] = "共享伴侣插件", ["en"] = "Shared Companion Plugin" } },
            MakePlugin("mod.a", "1.0.0", kind: "mod", packageMode: "mod-package") with
            {
                CompanionPlugins = [new WorkshopCompanionPlugin("com.shared.companion", false, new Dictionary<string, string>())],
            },
            MakePlugin("mod.b", "1.0.0", kind: "mod", packageMode: "mod-package") with
            {
                CompanionPlugins = [new WorkshopCompanionPlugin("com.shared.companion", false, new Dictionary<string, string>())],
            },
        };

        // Case 4a: Mod A removed from repo1, STILL installed in repo2 -> MUST NOT prompt
        var orphansPartial = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.a"], [modARec2, sharedPluginRec], sharedCatalog, language: "en");
        Require(orphansPartial.Count == 0, "must not suggest removing companion while another build of the same mod remains installed");

        // Case 4b: Mod A completely removed (zero builds), but Mod B still references com.shared.companion -> MUST NOT prompt
        var orphansShared = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.a"], [modBRec1, sharedPluginRec], sharedCatalog, language: "en");
        Require(orphansShared.Count == 0, "must not suggest removing companion still referenced by another installed mod");

        // Case 4c: Another still-installed Mod references com.shared.companion in Dependencies -> MUST NOT prompt
        var modCRecDep = new WorkshopInstalledRecord
        {
            Id = "mod.c", Kind = "mod", SourceType = "workshop", DisplayName = "Mod C", Version = "1.0.0",
            TargetRepo = "demo/repo1", InstalledPath = repo1Dir, Files = ["mods/b.dll"],
            Dependencies = ["com.shared.companion"],
        };
        var orphansDepProtected = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.a"], [modCRecDep, sharedPluginRec], sharedCatalog, language: "en");
        Require(orphansDepProtected.Count == 0, "must not suggest removing plugin still listed in another mod's dependencies");

        // Case 4d: Last referencing Mod removed -> MUST prompt for com.shared.companion with localized title
        var orphansLastRemoved = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.b"], [sharedPluginRec, localPluginRec], sharedCatalog, language: "zh-CN");
        Require(orphansLastRemoved.Count == 1 &&
                orphansLastRemoved[0].PluginId == "com.shared.companion" &&
                orphansLastRemoved[0].DisplayName == "共享伴侣插件",
            "must suggest removing workshop companion when last referencing mod is removed");

        // Case 4e: Offline removal (empty catalog) still works via captured persisted CompanionPlugins
        var capturedOffline = LauncherWorkshopStore.CaptureModCompanionMap([modARec1], catalog: null);
        var orphansOffline = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.a"], [sharedPluginRec], catalog: [], removedModCompanionIds: capturedOffline, language: "en");
        Require(orphansOffline.Count == 1 && orphansOffline[0].PluginId == "com.shared.companion",
            "offline uninstall must still find orphan companion using persisted ledger CompanionPlugins");

        // Case 4f: Built-in plugin must NEVER be suggested for removal
        var orphansBuiltIn = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            ["mod.a"], [sharedPluginRec], sharedCatalog,
            builtInPluginIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "com.shared.companion" });
        Require(orphansBuiltIn.Count == 0, "built-in plugin must never be suggested for removal");

        // 5. Safe plugin replace lifecycle (preparePluginReplace / completePluginReplace) & mod companion persistence
        byte[] pluginV1Zip = MakeZip(
            ("plugin.json", """{"id":"com.test.replace","name":"Replace Test","version":"1.0.0"}"""u8.ToArray()),
            ("payload.txt", "v1"u8.ToArray()));
        byte[] pluginV2Zip = MakeZip(
            ("plugin.json", """{"id":"com.test.replace","name":"Replace Test","version":"2.0.0"}"""u8.ToArray()),
            ("payload.txt", "v2"u8.ToArray()));
        byte[] spoofDanmakuZip = MakeZip(
            ("plugin.json", """{"id":"com.launcher.danmaku","name":"Spoof","version":"1.0.0"}"""u8.ToArray()),
            ("payload.txt", "bad"u8.ToArray()));

        string replaceRegPath = Path.Combine(dir, "replace-registry.json");
        var replaceReg = new LauncherWorkshopRegistry(replaceRegPath);
        string userPluginsDir = Path.Combine(dir, "user-plugins");

        byte[] activeZip = pluginV1Zip;
        using var http = new HttpClient(new InlineZipHandler(() => activeZip));

        var replaceItemV1 = MakePlugin("com.test.replace", "1.0.0") with { PackageSha256 = Sha256Hex(pluginV1Zip), SizeBytes = pluginV1Zip.Length };
        var freshRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV1, null, null, CancellationToken.None,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http).GetAwaiter().GetResult();
        Require(freshRes.Ok, $"fresh plugin install failed: {freshRes.Message}");
        Require(File.ReadAllText(Path.Combine(userPluginsDir, "com.test.replace", "payload.txt")) == "v1", "v1 payload missing");

        // Update v1 -> v2 with prepare/complete callbacks (restoreEnabled = true)
        activeZip = pluginV2Zip;
        var events = new List<string>();
        var replaceItemV2 = MakePlugin("com.test.replace", "2.0.0") with { PackageSha256 = Sha256Hex(pluginV2Zip), SizeBytes = pluginV2Zip.Length };
        var updateRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV2, null, null, CancellationToken.None,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
            preparePluginReplace: id =>
            {
                events.Add($"prepare:{id}:{File.ReadAllText(Path.Combine(userPluginsDir, id, "payload.txt"))}");
                return true;
            },
            completePluginReplace: (id, restore) =>
            {
                string ver = replaceReg.Find("plugin", id)?.Version ?? "none";
                events.Add($"complete:{id}:{restore}:{ver}:{File.ReadAllText(Path.Combine(userPluginsDir, id, "payload.txt"))}");
            }).GetAwaiter().GetResult();

        Require(updateRes.Ok, $"safe plugin replace failed: {updateRes.Message}");
        Require(events.Count == 2 &&
                events[0] == "prepare:com.test.replace:v1" &&
                events[1] == "complete:com.test.replace:True:2.0.0:v2",
            $"unexpected replace lifecycle order: {string.Join(" | ", events)}");

        // Preserve disabled state (restoreEnabled = false)
        events.Clear();
        var disabledUpdateRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV2, null, null, CancellationToken.None,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
            preparePluginReplace: id => { events.Add("prepare"); return false; },
            completePluginReplace: (id, restore) => { events.Add($"complete:{restore}"); }).GetAwaiter().GetResult();
        Require(disabledUpdateRes.Ok && events.SequenceEqual(["prepare", "complete:False"]),
            "disabled plugin replace must preserve restoreEnabled=false");
        string? Previous() => LauncherWorkshopStore.GetPluginRollbackVersion(replaceItemV1.Id, replaceReg, userPluginsDir);
        WorkshopOperationResult Rollback() => LauncherWorkshopStore.RollbackPlugin(replaceItemV1.Id,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir);
        Require(Previous() == replaceItemV1.Version, "same-version install replaced the previous version");

        // SHA-256 mismatch must abort BEFORE calling preparePluginReplace
        events.Clear();
        var badShaItem = replaceItemV2 with { PackageSha256 = new string('0', 64) };
        var badShaRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            badShaItem, null, null, CancellationToken.None,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
            preparePluginReplace: _ => { events.Add("prepare"); return true; },
            completePluginReplace: (_, _) => { events.Add("complete"); }).GetAwaiter().GetResult();
        Require(!badShaRes.Ok && events.Count == 0,
            "SHA-256 mismatch must not unload live plugin");

        // Bundled widget spoof inside ZIP must abort BEFORE calling preparePluginReplace
        activeZip = spoofDanmakuZip;
        events.Clear();
        var spoofItem = replaceItemV2 with { PackageSha256 = Sha256Hex(spoofDanmakuZip), SizeBytes = spoofDanmakuZip.Length };
        var spoofRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            spoofItem, null, null, CancellationToken.None,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
            preparePluginReplace: _ => { events.Add("prepare"); return true; },
            completePluginReplace: (_, _) => { events.Add("complete"); }).GetAwaiter().GetResult();
        Require(!spoofRes.Ok && events.Count == 0,
            "bundled widget spoof must be rejected before calling preparePluginReplace");

        activeZip = pluginV2Zip;
        var wrongId = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV2 with { Id = "com.test.other" }, null, null, default,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
            preparePluginReplace: _ => { events.Add("prepare"); return true; }).GetAwaiter().GetResult();
        Require(!wrongId.Ok && events.Count == 0, "unrelated manifest must never unload a plugin");

        // Force a registry commit failure after the directory swap. The old payload must already
        // be back when the host reloads the plugin.
        activeZip = pluginV1Zip;
        string blockedPath = Path.Combine(dir, "blocked-registry.json");
        File.Copy(replaceRegPath, blockedPath);
        var badRegistry = new LauncherWorkshopRegistry(blockedPath);
        using var pluginRegistryLock = File.Open(blockedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var failedCommit = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV1, null, null, default, registry: badRegistry, userPluginsRootOverride: userPluginsDir,
            httpClientOverride: http, preparePluginReplace: _ => { events.Add("prepare"); return false; },
            completePluginReplace: (id, enabled) => events.Add($"{enabled}:{File.ReadAllText(Path.Combine(userPluginsDir, id, "payload.txt"))}"))
            .GetAwaiter().GetResult();
        Require(!failedCommit.Ok && !failedCommit.PendingRestart && events.SequenceEqual(["prepare", "False:v2"]),
            "plugin registry rollback");
        pluginRegistryLock.Dispose();

        // A locked target must leave the live copy in place, including user data and disabled state.
        activeZip = pluginV1Zip;
        events.Clear();
        string lockedFile = Path.Combine(userPluginsDir, "com.test.replace", "payload.txt");
        string dataDir = Directory.CreateDirectory(Path.Combine(userPluginsDir, "com.test.replace", "data", "state")).FullName;
        string dataFile = Path.Combine(dataDir, "settings.ini");
        File.WriteAllText(dataFile, "preserve");
        PendingPluginOperation Pending() => LauncherWorkshopStore.GetPendingPluginOperation(replaceItemV1.Id, userPluginsDir);
        var appliedUpdates = new List<WorkshopInstalledRecord>();
        void Restart() => LauncherWorkshopStore.ApplyPendingPluginOperations(userPluginsDir,
            new LauncherWorkshopRegistry(replaceRegPath), appliedUpdates);
        WorkshopOperationResult Remove() => LauncherWorkshopStore.UninstallExtension("plugin", replaceItemV1.Id, replaceReg, userPluginsDir);
        WorkshopOperationResult Update() => LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            replaceItemV1, null, null, default, replaceReg, userPluginsDir, httpClientOverride: http).GetAwaiter().GetResult();
        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedRes = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
                replaceItemV1, null, null, CancellationToken.None,
                registry: replaceReg, userPluginsRootOverride: userPluginsDir, httpClientOverride: http,
                preparePluginReplace: id => { events.Add($"prepare:{id}"); return false; },
                completePluginReplace: (id, restore) => { events.Add($"recover:{id}:{restore}"); }).GetAwaiter().GetResult();
            Require(lockedRes.Ok && lockedRes.PendingRestart && Pending() == PendingPluginOperation.Update,
                $"locked plugin update should be queued: {lockedRes.Message}");
            Require(events.SequenceEqual(["prepare:com.test.replace", "recover:com.test.replace:False"]),
                $"pending update must restore the live plugin, got: {string.Join(" | ", events)}");
            Require(!Remove().Ok && Pending() == PendingPluginOperation.Update, "cannot replace pending update with removal");
            Restart();
            Require(Pending() == PendingPluginOperation.Update && replaceReg.Find("plugin", replaceItemV1.Id)?.Version == "2.0.0",
                "a second lock must keep the update pending and ledger unchanged");
        }
        Require(File.ReadAllText(lockedFile) == "v2", "deferred replace must keep existing v2 payload intact");
        File.WriteAllText(dataFile, "last edit");
        string installedDir = Path.GetDirectoryName(lockedFile)!;
        Directory.Move(installedDir, installedDir + $".rollback-{Guid.NewGuid():N}");
        Restart();
        Require(Pending() == PendingPluginOperation.None && File.ReadAllText(lockedFile) == "v1" &&
            File.ReadAllText(dataFile) == "last edit" &&
            replaceReg.Find("plugin", replaceItemV1.Id) is { Version: "1.0.0", Enabled: false }, "restart update lost data or state");
        Require(Previous() == replaceItemV2.Version, "deferred update failed to retain previous version");
        Require(appliedUpdates is [{ Version: "1.0.0", Enabled: false }], "startup recovery should track only committed updates");
        string oldPayload = Path.Combine(userPluginsDir, ".previous-" + replaceItemV1.Id, "files", "payload.txt");
        File.WriteAllText(oldPayload, "altered");
        Require(!Rollback().Ok && File.ReadAllText(lockedFile) == "v1", "modified backup restored");
        File.WriteAllText(oldPayload, "v2");
        using (var lockStream = File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(Rollback() is { Ok: true, PendingRestart: true } && Pending() == PendingPluginOperation.Rollback,
                "locked rollback was not queued");
            Require(replaceReg.Find("plugin", replaceItemV1.Id)?.Version == "1.0.0", "pending rollback changed ledger");
        }
        File.WriteAllText(dataFile, "edited while pending");
        Restart();
        Require(Previous() is null && File.ReadAllText(lockedFile) == "v2" &&
            File.ReadAllText(dataFile) == "edited while pending" &&
            replaceReg.Find("plugin", replaceItemV1.Id) is { Version: "2.0.0", Enabled: false },
            "restart rollback lost data, previous files or disabled state");
        Require(appliedUpdates.Count == 1, "startup rollback must not trigger another automatic rollback");
        Require(Update().Ok && Previous() == "2.0.0", "missing previous version for direct rollback");
        bool restoredEnabled = false;
        var automatic = LauncherWorkshopStore.RollbackPlugin(replaceItemV1.Id, preparePluginReplace: _ => false,
            completePluginReplace: (_, enabled) => restoredEnabled = enabled, restoreEnabled: true,
            registry: replaceReg, userPluginsRootOverride: userPluginsDir);
        Require(automatic.Ok && restoredEnabled && automatic.Record is { Version: "2.0.0", Enabled: true } &&
            File.ReadAllText(lockedFile) == "v2" && Previous() is null, "failed-load recovery did not restore original state");
        Require(LauncherWorkshopStore.InstallOrUpdateExtensionAsync(replaceItemV1, null, null, default,
            replaceReg, userPluginsDir, httpClientOverride: http, preparePluginReplace: _ => false).GetAwaiter().GetResult().Ok,
            "setup for stale package check failed");
        File.WriteAllText(dataFile, "last edit");

        using (var lockStream = File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(Update().PendingRestart, "expected another deferred update");
            string zip = Directory.GetFiles(userPluginsDir, "package.zip", SearchOption.AllDirectories).Single();
            File.AppendAllText(zip, "tampered");
        }
        Restart();
        Require(Pending() == PendingPluginOperation.None && File.ReadAllText(lockedFile) == "v1" &&
            replaceReg.Find("plugin", replaceItemV1.Id)?.Enabled == false, "tampered update changed the active plugin");
        using (var lockStream = File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(Remove() is { Ok: true, PendingRestart: true } && Pending() == PendingPluginOperation.Remove,
                "locked uninstall should be queued");
            Require(replaceReg.Find("plugin", replaceItemV1.Id) is not null && File.Exists(dataFile),
                "pending uninstall removed the ledger or plugin data");
        }
        Restart();
        Require(!File.Exists(lockedFile) && File.ReadAllText(dataFile) == "last edit" &&
            replaceReg.Find("plugin", replaceItemV1.Id) is null && Pending() == PendingPluginOperation.None,
            "restart should remove only plugin payload and ledger");
        Require(!File.Exists(oldPayload) && Previous() is null, "uninstall retained rollback payload");
        Require(Update().Ok && File.ReadAllText(dataFile) == "last edit", "reinstallation lost data");
        using (var lockStream = File.Open(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Require(Remove().PendingRestart, "expected deferred removal");
        string installedManifest = Path.Combine(installedDir, "plugin.json");
        File.AppendAllText(installedManifest, " ");
        Restart();
        Require(Pending() == PendingPluginOperation.None && File.Exists(lockedFile) &&
            replaceReg.Find("plugin", replaceItemV1.Id) is not null, "stale removal deleted a changed plugin");
        Require(!LauncherWorkshopStore.InstallOrUpdateExtensionAsync(replaceItemV1 with { Version = "4.0.0" },
            null, null, default, replaceReg, userPluginsDir, httpClientOverride: http).GetAwaiter().GetResult().Ok,
            "mismatched manifest version must not change the installed plugin");
        Require(!LauncherWorkshopStore.InstallOrUpdateExtensionAsync(replaceItemV1 with { Capabilities = ["window.notify"] },
            null, null, default, replaceReg, userPluginsDir, httpClientOverride: http).GetAwaiter().GetResult().Ok,
            "mismatched manifest capabilities must not change the installed plugin");
        var registered = replaceReg.Find("plugin", replaceItemV1.Id)!;
        replaceReg.Remove("plugin", registered.Id);
        Require(!Update().Ok && !Remove().Ok && File.Exists(lockedFile), "unregistered plugin was overwritten");
        registered.SourceType = "local";
        replaceReg.Upsert(registered);
        Require(!Update().Ok && !Remove().Ok && File.Exists(lockedFile), "local plugin was overwritten");
        registered.SourceType = "workshop";
        registered.Version = "3.0.0";
        replaceReg.Upsert(registered);
        Require(!Update().Ok && !Remove().Ok && File.Exists(lockedFile), "plugin with a stale ledger was overwritten");
        registered.Version = replaceItemV1.Version;
        replaceReg.Upsert(registered);
        Require(Remove() is { Ok: true, PendingRestart: false } && File.ReadAllText(dataFile) == "last edit",
            "unlocked uninstall lost data");

        // SyncModAcrossReposAsync persists CompanionPlugins on ledger record
        byte[] modZip = MakeZip(("mods/radio.dll", "MZ-RADIO"u8.ToArray()));
        activeZip = modZip;
        string modBuildDir = Path.Combine(dir, "mod-build");
        Directory.CreateDirectory(modBuildDir);
        var modTarget = new ModTargetBuild("demo/port", "v1", "default", modBuildDir, "port.exe");
        var modWithCompanion = MakePlugin("community.br-persist", "2.1.0", kind: "mod", packageMode: "mod-package") with
        {
            PackageSha256 = Sha256Hex(modZip),
            SizeBytes = modZip.Length,
            CompanionPlugins = [new WorkshopCompanionPlugin("com.betterradio.quick", false, new Dictionary<string, string>())],
        };
        var modInstallRes = LauncherWorkshopStore.SyncModAcrossReposAsync(
            modWithCompanion, [modTarget], [], null, CancellationToken.None,
            registry: replaceReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Require(modInstallRes.Ok && modInstallRes.InstalledCount == 1, $"mod sync failed: {modInstallRes.Summary}");
        var persistedMod = replaceReg.FindAll("mod", "community.br-persist").Single();
        Require(persistedMod.CompanionPlugins is ["com.betterradio.quick"],
            "SyncModAcrossReposAsync must persist declared CompanionPlugins on the mod ledger record");

        // 6. Preflight OS file-lock probe + full rollback (zero half-deleted state)
        string lockBuildDir = Path.Combine(dir, "lock-build");
        Directory.CreateDirectory(lockBuildDir);
        var lockReg = new LauncherWorkshopRegistry(Path.Combine(dir, "lock-registry.json"));
        var lockTarget = new ModTargetBuild("demo/port", "v1", "default", lockBuildDir, "port.exe");

        Register(lockTarget);
        byte[] brV20Zip = MakeZip(
            ("mods/BetterRadio-VI.dll", "BR-DLL-2.0.0"u8.ToArray()),
            ("mods/BetterRadio.VI/engine.exe", "BR-ENG-2.0.0"u8.ToArray()));
        byte[] brV21Zip = MakeZip(
            ("mods/BetterRadio-VI.dll", "BR-DLL-2.1.0"u8.ToArray()),
            ("mods/BetterRadio.VI/engine.exe", "BR-ENG-2.1.0"u8.ToArray()));

        var brV20 = MakePlugin("community.better-radio", "2.0.0", kind: "mod", packageMode: "mod-package") with
        {
            PackageSha256 = Sha256Hex(brV20Zip),
            SizeBytes = brV20Zip.Length,
        };
        var brV21 = MakePlugin("community.better-radio", "2.1.0", kind: "mod", packageMode: "mod-package") with
        {
            PackageSha256 = Sha256Hex(brV21Zip),
            SizeBytes = brV21Zip.Length,
        };

        activeZip = brV20Zip;
        var brInstall = LauncherWorkshopStore.SyncModAcrossReposAsync(
            brV20, [lockTarget], [], null, CancellationToken.None,
            registry: lockReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Require(brInstall.Ok && brInstall.InstalledCount == 1, $"initial br v2.0 install failed: {brInstall.Summary}");

        string brDllPath = Path.Combine(lockBuildDir, "mods", "BetterRadio-VI.dll");
        string brEnginePath = Path.Combine(lockBuildDir, "mods", "BetterRadio.VI", "engine.exe");

        // Hold an exclusive OS lock on engine.exe (simulating running background process not caught by port exe name)
        activeZip = brV21Zip;
        using (var lockHandle = new FileStream(brEnginePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blockedUpdate = LauncherWorkshopStore.SyncModAcrossReposAsync(
                brV21, [lockTarget], [], null, CancellationToken.None,
                registry: lockReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
            Require(!blockedUpdate.Ok && blockedUpdate.Details.Any(d => d.ProcessLocked && d.Message.Contains("engine.exe", StringComparison.OrdinalIgnoreCase)),
                $"locked update must abort with ProcessLocked naming engine.exe, got: {blockedUpdate.Summary}");
            Require(File.ReadAllText(brDllPath) == "BR-DLL-2.0.0",
                "preflight lock abort must NOT delete or modify unlocked sibling BetterRadio-VI.dll");

            var recV20 = lockReg.FindAll("mod", "community.better-radio").Single();
            var blockedUninstall = LauncherWorkshopStore.UninstallModRecord(
                recV20, registry: lockReg, runningProcessChecker: _ => null, language: "en");
            Require(!blockedUninstall.Ok && blockedUninstall.ProcessLocked && blockedUninstall.Message.Contains("engine.exe", StringComparison.OrdinalIgnoreCase),
                $"locked uninstall must abort with ProcessLocked naming engine.exe, got: {blockedUninstall.Message}");
            Require(File.ReadAllText(brDllPath) == "BR-DLL-2.0.0" && lockReg.FindAll("mod", "community.better-radio").Count == 1,
                "locked uninstall must keep all files and ledger intact");

            var blockedRepair = LauncherWorkshopStore.RepairModRecordAsync(
                recV20, [brV20], null, CancellationToken.None,
                registry: lockReg, httpClientOverride: http, runningProcessChecker: _ => null, language: "en").GetAwaiter().GetResult();
            Require(!blockedRepair.Ok && blockedRepair.ProcessLocked,
                $"locked repair must abort with ProcessLocked, got: {blockedRepair.Message}");
        }

        // Mid-copy I/O failure rollback: place a directory at a new v2.1 file path so File.Copy fails midway
        byte[] brRollbackZip = MakeZip(
            ("mods/BetterRadio-VI.dll", "BR-DLL-2.1.0-PARTIAL"u8.ToArray()),
            ("mods/BetterRadio.VI/blocker", "COLLIDE-WITH-DIR"u8.ToArray()));
        var brRollbackItem = brV21 with { PackageSha256 = Sha256Hex(brRollbackZip), SizeBytes = brRollbackZip.Length };
        string blockerDir = Path.Combine(lockBuildDir, "mods", "BetterRadio.VI", "blocker");
        Directory.CreateDirectory(blockerDir);
        activeZip = brRollbackZip;
        var failedMidCopy = LauncherWorkshopStore.SyncModAcrossReposAsync(
            brRollbackItem, [lockTarget], [], null, CancellationToken.None,
            registry: lockReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Directory.Delete(blockerDir, recursive: true);
        Require(!failedMidCopy.Ok, "mid-copy directory collision must fail");
        Require(File.ReadAllText(brDllPath) == "BR-DLL-2.0.0" && File.ReadAllText(brEnginePath) == "BR-ENG-2.0.0",
            "mid-copy failure must fully roll back all prior v2.0.0 files");

        // Windows allows reading this ledger but denies the atomic replacement. Both deployment
        // and removal must restore the previous file set when their last commit step fails.
        activeZip = brV21Zip;
        using (var registryLock = new FileStream(Path.Combine(dir, "lock-registry.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failedLedger = LauncherWorkshopStore.SyncModAcrossReposAsync(
                brV21, [lockTarget], [], null, default, lockReg, http, _ => null).GetAwaiter().GetResult();
            Require(!failedLedger.Ok && File.ReadAllText(brDllPath) == "BR-DLL-2.0.0" &&
                File.ReadAllText(brEnginePath) == "BR-ENG-2.0.0", "deployment registry rollback");
            var previous = lockReg.FindAll("mod", brV20.Id).Single();
            var failedRemoval = LauncherWorkshopStore.UninstallModRecord(previous, lockReg, _ => null);
            Require(!failedRemoval.Ok && File.ReadAllText(brDllPath) == "BR-DLL-2.0.0" &&
                File.ReadAllText(brEnginePath) == "BR-ENG-2.0.0" && lockReg.FindAll("mod", brV20.Id).Single().Version == brV20.Version,
                "uninstall registry rollback");
        }

        // 7. Duplicate local <-> workshop record reconciliation & safe uninstall protection
        string dedupBuildDir = Path.Combine(dir, "dedup-build");
        Directory.CreateDirectory(dedupBuildDir);
        var dedupReg = new LauncherWorkshopRegistry(Path.Combine(dir, "dedup-registry.json"));
        var dedupTarget = new ModTargetBuild("demo/port", "v1", "default", dedupBuildDir, "port.exe");

        // Local import with 2 files: BetterRadio-VI.dll (will overlap) + keep-local.dll (distinct)
        string localZipPath = Path.Combine(dir, "local-br-pack.zip");
        File.WriteAllBytes(localZipPath, MakeZip(
            ("mods/BetterRadio-VI.dll", "LOCAL-OLD-DLL"u8.ToArray()),
            ("mods/keep-local.dll", "KEEP-LOCAL"u8.ToArray())));
        var localImport = LauncherWorkshopStore.ImportLocalModToRepos(
            localZipPath, [dedupTarget], registry: dedupReg, runningProcessChecker: _ => null);
        Require(localImport.Ok && dedupReg.Load().Count == 1, $"local import failed: {localImport.Summary}");

        // Workshop install overlapping BetterRadio-VI.dll reconciles the local record cleanly
        activeZip = brV21Zip;
        var wsOverlapInstall = LauncherWorkshopStore.SyncModAcrossReposAsync(
            brV21, [dedupTarget], [], null, CancellationToken.None,
            registry: dedupReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Require(wsOverlapInstall.Ok, $"workshop overlap install failed: {wsOverlapInstall.Summary}");

        var dedupRecords = dedupReg.Load();
        var survivingLocal = dedupRecords.Single(r => r.SourceType == "local");
        var survivingWs = dedupRecords.Single(r => r.SourceType == "workshop");
        Require(!survivingLocal.Files.Contains("mods/BetterRadio-VI.dll", StringComparer.OrdinalIgnoreCase) &&
                survivingLocal.Files.Contains("mods/keep-local.dll", StringComparer.OrdinalIgnoreCase),
            "partial local overlap must strip shared BetterRadio-VI.dll from local record while keeping keep-local.dll");
        Require(survivingWs.Files.Contains("mods/BetterRadio-VI.dll", StringComparer.OrdinalIgnoreCase),
            "workshop record must exclusively own BetterRadio-VI.dll");

        // Full local overlap: single-file local DLL replaced by workshop removes the stale local record entirely
        string fullOverlapBuildDir = Path.Combine(dir, "full-overlap-build");
        Directory.CreateDirectory(fullOverlapBuildDir);
        var fullOverlapReg = new LauncherWorkshopRegistry(Path.Combine(dir, "full-overlap-registry.json"));
        var fullOverlapTarget = new ModTargetBuild("demo/port", "v1", "default", fullOverlapBuildDir, "port.exe");
        Register(fullOverlapTarget);
        string singleLocalDll = Path.Combine(dir, "BetterRadio-VI.dll");
        File.WriteAllBytes(singleLocalDll, "LOCAL-SINGLE"u8.ToArray());
        Require(LauncherWorkshopStore.ImportLocalModToRepos(
            singleLocalDll, [fullOverlapTarget], registry: fullOverlapReg, runningProcessChecker: _ => null).Ok,
            "single local dll import failed");
        Require(LauncherWorkshopStore.SyncModAcrossReposAsync(
            brV21, [fullOverlapTarget], [], null, CancellationToken.None,
            registry: fullOverlapReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult().Ok,
            "workshop full overlap install failed");
        Require(fullOverlapReg.Load().Count == 1 && fullOverlapReg.Load()[0].SourceType == "workshop",
            "full local overlap must remove the replaced local record so no duplicate co-ownership exists");

        // Safe uninstall: even if a legacy stale record still points at BetterRadio-VI.dll, uninstalling it must NEVER delete the workshop DLL
        var staleDup = new WorkshopInstalledRecord
        {
            Id = "local.stale-dup",
            Kind = "mod",
            SourceType = "local",
            DisplayName = "Stale Local",
            Version = "local",
            TargetRepo = "demo/port",
            TargetVersion = "v1",
            TargetBuildId = "default",
            InstalledPath = fullOverlapBuildDir,
            Files = ["mods/BetterRadio-VI.dll"],
            FileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Enabled = true,
            InstalledAt = "2026-01-01T00:00:00Z",
        };
        fullOverlapReg.Upsert(staleDup);
        var staleRemoveRes = LauncherWorkshopStore.UninstallModRecord(staleDup, registry: fullOverlapReg, runningProcessChecker: _ => null);
        Require(staleRemoveRes.Ok, $"stale record removal failed: {staleRemoveRes.Message}");
        string survivingDllPath = Path.Combine(fullOverlapBuildDir, "mods", "BetterRadio-VI.dll");
        Require(File.Exists(survivingDllPath) && File.ReadAllText(survivingDllPath) == "BR-DLL-2.1.0",
            "uninstalling a stale/duplicate record must NEVER delete a file owned by another surviving record");

        // 8. Same-version redeploy / one-click repair restores missing & corrupted files while preserving disabled state
        string repairDll = Path.Combine(fullOverlapBuildDir, "mods", "BetterRadio-VI.dll");
        string repairEng = Path.Combine(fullOverlapBuildDir, "mods", "BetterRadio.VI", "engine.exe");
        File.WriteAllText(repairDll, "CORRUPTED-BYTES");
        File.Delete(repairEng);
        var wsRecBeforeRepair = fullOverlapReg.FindAll("mod", "community.better-radio").Single();
        Require(LauncherWorkshopStore.GetModHealth(wsRecBeforeRepair, verifyHashes: true) != ModHealth.Ready,
            "corrupted + missing mod must report unhealthy before repair");

        activeZip = brV21Zip;
        var repairRes = LauncherWorkshopStore.RepairModRecordAsync(
            wsRecBeforeRepair, [brV21], null, CancellationToken.None,
            registry: fullOverlapReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Require(repairRes.Ok, $"same-version repair failed: {repairRes.Message}");
        Require(File.ReadAllText(repairDll) == "BR-DLL-2.1.0" && File.ReadAllText(repairEng) == "BR-ENG-2.1.0",
            "same-version repair must restore both corrupted and missing files");
        Require(LauncherWorkshopStore.GetModHealth(fullOverlapReg.FindAll("mod", "community.better-radio").Single(), verifyHashes: true) == ModHealth.Ready,
            "repaired mod must pass hash health check");

        // Disabled state preservation during repair + RepairModByIdAsync entry point
        var wsRecEnabled = fullOverlapReg.FindAll("mod", "community.better-radio").Single();
        Require(LauncherWorkshopStore.SetModEnabled(wsRecEnabled, false, registry: fullOverlapReg, runningProcessChecker: _ => null).Ok,
            "disabling mod before repair failed");
        string disabledDll = repairDll + LauncherWorkshopStore.DisabledSuffix;
        File.WriteAllText(disabledDll, "CORRUPTED-DISABLED");
        var byIdRes = LauncherWorkshopStore.RepairModByIdAsync(
            Snapshot(wsRecEnabled), CancellationToken.None, catalogOverride: [brV21],
            registry: fullOverlapReg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Require(byIdRes.Ok, $"RepairModByIdAsync failed: {byIdRes.Message}");
        var wsRecAfterDisabledRepair = fullOverlapReg.FindAll("mod", "community.better-radio").Single();
        Require(!wsRecAfterDisabledRepair.Enabled && !File.Exists(repairDll) &&
                File.Exists(disabledDll) && File.ReadAllText(disabledDll) == "BR-DLL-2.1.0",
            "repair must restore exact verified bytes while preserving disabled state");

        // Two installations of the same Mod in the same repository, with only one DLL per build.
        var singleZip = MakeZip(("mods/only.dll", "only"u8.ToArray()));
        var single = brV21 with { Id = "community.single", PackageSha256 = Sha256Hex(singleZip), SizeBytes = singleZip.Length };
        activeZip = singleZip;
        var otherBuild = lockTarget with { Version = "v2", BuildId = "alternate" };
        Register(otherBuild);
        var targets = new[] { fullOverlapTarget, otherBuild };
        Require(LauncherWorkshopStore.SyncModAcrossReposAsync(single, targets, [], null, default,
            fullOverlapReg, http, _ => null).GetAwaiter().GetResult().Ok, "install two builds");
        var installed = fullOverlapReg.FindAll("mod", single.Id);
        var selected = installed.Single(r => r.TargetBuildId == "alternate");
        var original = installed.Single(r => r.TargetBuildId == "default");
        Require(Guid.TryParse(selected.InstallId, out _) && original.InstallId != selected.InstallId, "per-install UUID");
        string otherFile = Path.Combine(original.InstalledPath, "mods", "only.dll");
        string selectedFile = Path.Combine(selected.InstalledPath, "mods", "only.dll");
        File.WriteAllText(otherFile, "leave alone");
        var stale = Snapshot(selected);
        Require(LauncherWorkshopStore.SetModEnabled(selected, false, fullOverlapReg, _ => null).Ok, "disable single DLL");
        File.Delete(selectedFile + LauncherWorkshopStore.DisabledSuffix);
        bool Repair(ModBridgeSnapshot snapshot) => LauncherWorkshopStore.RepairModByIdAsync(snapshot, default,
            [single], registry: fullOverlapReg, httpClientOverride: http, runningProcessChecker: _ => null)
            .GetAwaiter().GetResult().Ok;
        Require(!Repair(stale), "state changed after confirmation");
        var expected = Snapshot(selected);
        Require(Repair(expected), "repair missing unique DLL");
        Require(!File.Exists(selectedFile) && File.ReadAllText(selectedFile + LauncherWorkshopStore.DisabledSuffix) == "only" &&
            File.ReadAllText(otherFile) == "leave alone", "only selected build's disabled slot may change");
        var replaced = fullOverlapReg.FindAll("mod", single.Id).Single(r => r.TargetBuildId == "alternate");
        replaced.InstallId = Guid.NewGuid().ToString("N");
        fullOverlapReg.Upsert(replaced);
        Require(!Repair(expected), "stale UUID rejected");
        replaced.InstallId = null;
        fullOverlapReg.Upsert(replaced);
        string legacyId = LauncherWorkshopStore.ModInstallId(replaced);
        Require(legacyId.Length == 64 && legacyId == LauncherWorkshopStore.ModInstallId(
            fullOverlapReg.FindAll("mod", single.Id).Single(r => r.TargetBuildId == "alternate")),
            "stable legacy identity without raw paths");
        LauncherInstalledBuilds.ForgetRepository(lockTarget.Repo);
    }

    private sealed class InlineZipHandler(Func<byte[]> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] data = factory();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data),
            };
            response.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(response);
        }
    }
}
