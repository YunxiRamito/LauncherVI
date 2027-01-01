using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Engine;

internal static class WorkshopPackChecks
{
    // Opt-in smoke test. Only read source ZIPs. Publish into a disposable build and never run its files.
    private static (WorkshopItem Item, WorkshopPack Pack, Dictionary<string, string> Archives)
        ReadFixture(string draft, string directory)
    {
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(File.ReadAllText(draft)).Items.Single();
        if (item.Pack is not { Layout: "ursa-v1" or "ursa-v2", ActivationProvider: "ursa" } pack)
            throw new InvalidDataException("Expected the reviewed vehicle pack layout.");
        var archives = new Dictionary<string, string>();
        foreach (string path in Directory.EnumerateFiles(directory, "*.zip"))
        {
            var size = new FileInfo(path).Length;
            var possible = pack.Components.Where(c => c.SizeBytes == size).ToArray();
            if (possible.Length == 0) continue;
            string hash = LauncherWorkshopStore.ComputeFileSha256(path);
            var match = possible.SingleOrDefault(c => c.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (match != null) archives.Add(match.Id, path);
        }
        if (archives.Count != pack.Components.Count) throw new InvalidDataException("Missing fixture archive.");
        return (item, pack, archives);
    }

    internal static async Task VerifyFixtureAsync(string root, string draft, string directory,
        string? nextDraft = null, string? nextDirectory = null)
    {
        var (item, pack, archives) = ReadFixture(draft, directory);
        string targetRoot = Directory.CreateDirectory(Path.Combine(root, "test-build")).FullName;
        Directory.CreateDirectory(Path.Combine(targetRoot, "runtime"));
        File.WriteAllText(Path.Combine(targetRoot, "vodka.exe"), "stub");
        var build = LauncherInstalledBuilds.Record(new InstalledBuild { Repo = "skuza-oss/vodka", Version = "0.9.6",
            BuildId = "pack-fixture", Directory = targetRoot, FileName = "vodka.exe", SizeBytes = 4 });
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, targetRoot, build.FileName);
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "fixture.json"));
        var plan = WorkshopPackPlanner.Plan(pack, null, archives.Keys, [], "en");
        var result = await LauncherWorkshopStore.ApplyPackAsync(item, target, null, plan, archives, "en", default,
            registry, _ => null);
        if (!result.Ok) throw new InvalidOperationException(result.Message);
        var record = registry.ReadInventory().Single();
        if (record.PackComponents?.Count != archives.Count ||
            LauncherWorkshopStore.GetModHealth(record, verifyHashes: true) != ModHealth.Ready)
            throw new InvalidDataException("Invalid deployed inventory.");
        Console.WriteLine($"PASS  {archives.Count} components, {record.Files.Count} files verified");
        if (nextDraft != null && nextDirectory != null)
        {
            var (next, incoming, zips) = ReadFixture(nextDraft, nextDirectory);
            if (!WorkshopPackPlanner.RetiresUrsaX2(incoming, record) ||
                LauncherVersionRequirement.Parse(next.MinLauncherVersion) is not { } minimum ||
                LauncherWorkshopStore.FindModUpdates([next], [record], [target], new Version(2, 0, 0, 1)).Count != 0)
                throw new InvalidOperationException("Expected a gated Ursa 0.6.0 migration.");
            var update = LauncherWorkshopStore.FindModUpdates([next], [record], [target], minimum).Single();
            var expected = archives.Keys.Intersect(zips.Keys).ToHashSet();
            var upgrade = WorkshopPackPlanner.Plan(incoming, record, expected, [], "en");
            if (!expected.SetEquals(update.ComponentUpdates.Select(c => c.Id)) ||
                !expected.SetEquals(upgrade.Downloads.Select(c => c.Id)) || upgrade.Removed is not [{ Id: "ursa_x2" }])
                throw new InvalidOperationException("Unexpected selection in Ursa upgrade review.");
            string seat = Path.Combine(targetRoot, "mods", "ursa_4s", "ursa_seat.lic");
            string garage = Path.Combine(targetRoot, "mods", "ursa_4s", "ursa_garage_store.json");
            File.WriteAllText(seat, "fixture-license");
            File.WriteAllText(garage, "fixture-garage");
            var applied = await LauncherWorkshopStore.ApplyPackAsync(next, target, record, upgrade, zips, "en",
                default, registry, _ => null);
            if (!applied.Ok) throw new InvalidOperationException(applied.Message);
            var upgraded = registry.ReadInventory().Single();
            if (upgraded.InstallId != record.InstallId || upgraded.Version != next.Version ||
                !expected.SetEquals(upgraded.PackComponents!.Select(c => c.Id)) ||
                record.Files.Except(upgraded.Files).Any(f => File.Exists(Path.Combine(targetRoot, f))) ||
                File.ReadAllText(seat) != "fixture-license" || File.ReadAllText(garage) != "fixture-garage" ||
                LauncherWorkshopStore.GetModHealth(upgraded, verifyHashes: true) != ModHealth.Ready)
                throw new InvalidOperationException("Migration lost player data or retained legacy payloads.");
            record = upgraded;
            Console.WriteLine($"PASS  Gated upgrade to {next.Version}, {expected.Count} components, " +
                $"{record.Files.Count} files, X2 retired, {zips.Count - expected.Count} new options left unselected");
        }
        var removed = LauncherWorkshopStore.UninstallModRecord(record, registry, _ => null);
        if (!removed.Ok || record.Files.Any(f => File.Exists(Path.Combine(targetRoot, f))))
            throw new InvalidOperationException("Fixture removal failed. " + removed.Message);
        Console.WriteLine("PASS  Fixture uninstalled");
    }

    // One small real add-on per target, with both optional proxy directories
    // present. Only the profile may decide which directory receives a file.
    internal static async Task VerifyProfilesAsync(string root, string draft, string directory)
    {
        var (item, pack, archives) = ReadFixture(draft, directory);
        var addon = pack.Components.Where(c => !c.Required).MinBy(c => c.SizeBytes)!;
        var plan = WorkshopPackPlanner.Plan(pack, null, [addon.Id], [], "en");
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "profiles.json"));
        int index = 0;
        foreach (string repo in item.TargetRepos)
        {
            var profile = pack.Targets![repo];
            string folder = Directory.CreateDirectory(Path.Combine(root, $"target-{++index}")).FullName;
            Directory.CreateDirectory(Path.Combine(folder, "runtime"));
            Directory.CreateDirectory(Path.Combine(folder, "bin"));
            File.WriteAllText(Path.Combine(folder, "game.exe"), "stub");
            var build = LauncherInstalledBuilds.Record(new InstalledBuild { Repo = repo, Version = "0.9.6",
                BuildId = $"profile-{index}", Directory = folder, FileName = "game.exe", SizeBytes = 4 });
            var target = new ModTargetBuild(repo, build.Version, build.BuildId, folder, build.FileName);
            var applied = await LauncherWorkshopStore.ApplyPackAsync(item, target, null, plan, archives, "en",
                default, registry, _ => null);
            if (!applied.Ok) throw new InvalidOperationException(repo + " " + applied.Message);
            var installed = registry.ReadInventory().Single();
            string expected = Path.Combine(folder, profile.Prefix);
            bool runtime = profile.RuntimeProxy && LauncherVersionRequirement.Allows(profile.RuntimeProxyMinVersion,
                LauncherVersionRequirement.Parse(build.Version));
            if (installed.PackComponents?.Count != 2 || installed.PackTargetPrefix != profile.Prefix ||
                !File.Exists(Path.Combine(expected, "mods", "UrsaBootstrap.dll")) ||
                !File.Exists(Path.Combine(expected, "native", "winmm.dll")) ||
                File.Exists(Path.Combine(expected, "runtime", "winmm.dll")) != runtime ||
                installed.Files.Any(p => p.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) != (profile.Prefix == "bin")) ||
                LauncherWorkshopStore.GetModHealth(installed, true) != ModHealth.Ready)
                throw new InvalidDataException("Incorrect component mapping for " + repo);
            if (!LauncherWorkshopStore.UninstallModRecord(installed, registry, _ => null).Ok ||
                installed.Files.Any(f => File.Exists(Path.Combine(folder, f))))
                throw new InvalidOperationException("Could not clean up " + repo);
            Console.WriteLine($"PASS  {repo} + {addon.Id}, {installed.Files.Count} files, runtime proxy {runtime}");
        }
    }

    internal static void Run()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }
        static object Component(string id, char digest, bool required = false, params string[] requires) => new
        {
            id, version = "2.0", required, requires,
            titles = new Dictionary<string, string> { ["zh-CN"] = id, ["zh-TW"] = id, ["en"] = id, ["ja"] = id },
            packageUrl = $"https://dl.ramirinko.top/workshop/test/{id}.zip",
            imageUrl = id == "car" ? "https://dl.ramirinko.top/workshop/test/car.png" : null,
            sha256 = new string(digest, 64), sizeBytes = 800_000_000
        };
        var entry = JsonSerializer.SerializeToNode(new
        {
            id = "community.test", kind = "mod", packageMode = "mod-pack", version = "2.0",
            minLauncherVersion = "1.9.0.2", targetRepos = new[] { "example/port" },
            pack = new { schema = 1, layout = "mods-dir", components = new[]
            {
                Component("core", 'a', true), Component("sound", 'b'),
                Component("car", 'c', false, "sound"), Component("new", 'd')
            }}
        })!;
        static IReadOnlyList<WorkshopItem> Parse(JsonNode value) =>
            LauncherWorkshopCatalogParser.ParseExtensionsJson("{\"items\":[" + value.ToJsonString() + "]}").Items;
        var item = Parse(entry).Single();
        var pack = item.Pack!;
        Check(item.SizeBytes == 3_200_000_000 && !item.TryPackage(out _), "Aggregate size and legacy download guard");
        Check(pack.Components.Single(c => c.Id == "car").ImageUrl?.AbsoluteUri ==
            "https://dl.ramirinko.top/workshop/test/car.png", "Component artwork URL is retained");
        Check(LauncherWorkshopStore.ComputeState(item, [], new HashSet<string>(), null, null) ==
            WorkshopInstallState.NotInstalled, "Not a repository extra");
        void Reject(Action<JsonNode> mutate)
        {
            var copy = entry.DeepClone();
            mutate(copy);
            Check(Parse(copy).Count == 0, "Accepted invalid pack");
        }
        Reject(n => n["package"] = new JsonObject());
        Reject(n => n["pack"]!["layout"] = "ursa-v1");
        Reject(n => n["pack"]!["activation"] = new JsonObject { ["provider"] = "ursa" });
        Reject(n => n["pack"]!["schema"] = 2);
        Reject(n => n["pack"]!["components"]![0]!["required"] = false);
        Reject(n => n["pack"]!["components"]![1]!["id"] = "CORE");
        Reject(n => n["pack"]!["components"]![1]!["requires"] = new JsonArray("car"));
        Reject(n => n["pack"]!["components"]![1]!["requires"] = new JsonArray("absent"));
        Reject(n => n["pack"]!["components"]![1]!["packageUrl"] = "https://dl.ramirinko.top/a/../b.zip");
        Reject(n => n["pack"]!["components"]![1]!["sha256"] = "");
        Reject(n => n["pack"]!["components"]![1]!["minCoreVersion"] = "3.0");
        Reject(n => n["pack"]!["components"]![2]!["imageUrl"] = "https://images.example/car.png");
        Reject(n => n["pack"]!["components"]![2]!["imageUrl"] = "https://dl.ramirinko.top/other/car.png");
        Reject(n => n["pack"]!["components"]![2]!["imageUrl"] = "https://dl.ramirinko.top/workshop/test/../car.png");
        var larpEntry = JsonSerializer.SerializeToNode(new
        {
            id = "community.ursa", kind = "mod", packageMode = "mod-pack", version = "2.0",
            minLauncherVersion = "1.9.0.2", targetRepos = new[] { "gamingwithhomie/larp" },
            pack = new
            {
                schema = 1, layout = "ursa-v1",
                targetProfiles = new Dictionary<string, object> { ["gamingwithhomie/larp"] = new { prefix = "bin" } },
                activation = new { provider = "ursa" },
                components = new[] { Component("core", 'a', true) }
            }
        })!;
        var larpItem = Parse(larpEntry).Single();
        var isolated = larpEntry.DeepClone();
        isolated["pack"]!["layout"] = "ursa-v2";
        isolated["pack"]!.AsObject().Remove("targetProfiles");
        isolated["targetRepos"] = new JsonArray("skuza-oss/vodka", "recompdev/tequila", "TrustNo1/Darner");
        var online = Parse(isolated).Single();
        Check(online.Pack is { Layout: "ursa-v2", Targets.Count: 3 },
            "The isolated Ursa core must support its three standard targets.");
        var serverBuild = new ModTargetBuild("skuza-oss/vodka", "0.7.6", "A",
            Path.Combine(Path.GetTempPath(), "online-target"), "game.exe");
        var other = serverBuild with { Directory = serverBuild.Directory + "-other" };
        ModTargetBuild? Resolve(WorkshopItem candidate, params ModTargetBuild[] builds) =>
            LauncherWorkshopStore.OnlinePackTarget(candidate, builds, serverBuild.Repo.ToUpperInvariant(),
                serverBuild.Version, serverBuild.Directory);
        Check(Resolve(online, other, serverBuild) == serverBuild, "Use only the server-selected installation.");
        Check(Resolve(online, other) is null && Resolve(online, serverBuild with { Version = "0.7.7" }) is null &&
            Resolve(online, serverBuild with { Repo = "TrustNo1/Darner" }) is null &&
            Resolve(online, serverBuild with { FileName = "" }) is null &&
            Resolve(online, serverBuild, serverBuild with { BuildId = "B" }) is null,
            "A missing or ambiguous deployment must not fall back to another target.");
        Check(Resolve(online with { Pack = online.Pack! with { Layout = "ursa-v1" } }, serverBuild) is null,
            "Never install the single-player pack for online mode.");
        isolated["targetRepos"] = new JsonArray("skuza-oss/vodka-continued");
        Check(Parse(isolated).Count == 0, "Additional targets require explicit profiles.");
        isolated["targetRepos"] = new JsonArray("TrustNo1/Darner");
        isolated["id"] = "community.other";
        Check(Parse(isolated).Count == 0, "Other mods cannot claim the Ursa layout.");
        Check(larpItem.Pack?.Targets?["gamingwithhomie/larp"].Prefix == "bin",
            "Explicit Ursa target capability is retained");
        var missingProfile = larpEntry.DeepClone();
        missingProfile["pack"]!["targetProfiles"] = null;
        Check(Parse(missingProfile).Count == 0, "Unverified Ursa repository must require a target profile");
        var invalidPrefix = larpEntry.DeepClone();
        invalidPrefix["pack"]!["targetProfiles"]!["gamingwithhomie/larp"]!["prefix"] = "mods";
        Check(Parse(invalidPrefix).Count == 0, "Ursa target prefix must stay constrained");
        CheckUrsaMigration(larpItem.Pack!);
        foreach (string repo in new[] { "skuza-oss/vodka-continued", "recompdev/tequila-classic" })
        {
            var unverified = larpEntry.DeepClone();
            unverified["targetRepos"] = new JsonArray(repo);
            unverified["pack"]!["targetProfiles"] = null;
            Check(Parse(unverified).Count == 0, $"Unverified Ursa mode must stay blocked: {repo}");
        }
        var plan = WorkshopPackPlanner.Plan(pack, null, ["car"], [], "en");
        Check(plan.Downloads.Select(c => c.Id).ToHashSet().SetEquals(["core", "sound", "car"]),
            "Include required and transitive dependencies only");
        var installed = new WorkshopInstalledRecord { PackComponents =
        [
            new("core", "1.0", new string('f', 64), false, ["mods/core.dat"], "", []),
            new("car", "1.0", new string('e', 64), true, ["mods/old.dat"], "", []),
            new("sound", "2.0", new string('b', 64), false, ["mods/sound.dat"], "", []),
            new("retired", "1.0", new string('f', 64), true, ["mods/other.dat"], "", [])
        ] };
        Check(WorkshopPackPlanner.HasUpdate(pack, installed), "Core update is visible");
        var skipped = WorkshopPackPlanner.Plan(pack, installed, ["car", "sound"], ["car"], "en", ["core"]);
        var afterSkip = new WorkshopInstalledRecord { PackComponents = skipped.Retained.ToList() };
        Check(!WorkshopPackPlanner.HasUpdate(pack, afterSkip) && skipped.Downloads.Count == 0,
            "Skipped core should not be offered twice");
        var future = pack with { Components = [pack.Components[0] with { Version = "2.1",
            Sha256 = new string('1', 64) }, .. pack.Components.Skip(1)] };
        Check(WorkshopPackPlanner.HasUpdate(future, afterSkip) &&
            WorkshopPackPlanner.Plan(future, afterSkip, ["car", "sound"], ["car"], "en").Downloads is [{ Id: "core" }],
            "Skipping one release must not pin future versions");
        plan = WorkshopPackPlanner.Plan(pack, installed, ["car", "sound"], ["car"], "en");
        Check(plan.Downloads is [{ Id: "core" }] && plan.Retained.Count == 3 && plan.Removed.Count == 0,
            "Keep pinned, unchanged and retired parts without opting into new content");
        plan = WorkshopPackPlanner.Plan(pack, installed, [], ["core"], "en");
        Check(plan.Downloads.Count == 0 && plan.Removed.Count == 2, "Remove only unchecked components");
        var restricted = pack with { Components = pack.Components.Select(c => c.Id == "car"
            ? c with { MinCoreVersion = "2.0" } : c).ToArray() };
        var coreLocked = new WorkshopInstalledRecord
        {
            PackComponents = installed.PackComponents!.Select(c => c with { Pinned = c.Id == "core" }).ToList()
        };
        Check(!WorkshopPackPlanner.HasUpdate(restricted, coreLocked),
            "Do not advertise an update incompatible with the locked core");
        var newDependency = new WorkshopInstalledRecord { PackComponents =
        [
            new("core", "2.0", new string('a', 64), false, ["mods/core.dat"], "", []),
            new("car", "2.0", new string('c', 64), false, ["mods/car.dat"], "", [])
        ] };
        Check(WorkshopPackPlanner.ComponentUpdates(pack, newDependency) is [{ Id: "sound" }],
            "Only the newly required dependency belongs in the update, not an unselected optional part");
        var newRequired = pack with { Components = pack.Components.Select(c => c.Id == "new"
            ? c with { Required = true } : c).ToArray() };
        Check(WorkshopPackPlanner.ComponentUpdates(newRequired, newDependency)
            .Select(c => c.Id).ToHashSet().SetEquals(["new", "sound"]),
            "New mandatory components belong in the same review as dependencies");
        try
        {
            WorkshopPackPlanner.Plan(restricted, installed, ["car"], ["core"], "en");
            throw new Exception("Failed to block incompatible pin");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("2.0")) { }

        // Verify updatedAt parsing and all four Workshop Discover sort modes (default = Newest).
        var parsedSort = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
        {
          "items": [
            {"id":"a.old","kind":"mod","packageMode":"mod-package","version":"1.0","title":{"en":"Alpha"},"downloads":500,"featured":true,"publishedAt":"2026-12-01T00:00:00Z","updatedAt":"2026-12-02T00:00:00Z"},
            {"id":"b.mid","kind":"mod","packageMode":"mod-package","version":"1.0","title":{"en":"Charlie"},"downloads":50,"featured":false,"publishedAt":"2026-12-20T00:00:00Z"},
            {"id":"c.new","kind":"plugin","packageMode":"declarative","version":"1.0","title":{"en":"Bravo"},"downloads":10,"featured":false,"publishedAt":"2026-12-05T00:00:00Z","updatedAt":"2026-12-30T04:00:00Z"}
          ]
        }
        """).Items;
        Check(parsedSort.Count == 3 && parsedSort.Single(x => x.Id == "c.new").UpdatedAt == "2026-12-30T04:00:00Z",
            "Catalog parser did not retain updatedAt");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Newest, "en").Select(x => x.Id)
            .SequenceEqual(["c.new", "b.mid", "a.old"]), "Newest sort did not order by updatedAt/publishedAt desc");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Featured, "en").Select(x => x.Id)
            .SequenceEqual(["a.old", "b.mid", "c.new"]), "Featured sort did not preserve kind+featured+downloads order");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Downloads, "en").Select(x => x.Id)
            .SequenceEqual(["a.old", "b.mid", "c.new"]), "Downloads sort did not order by downloads desc");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Name, "en").Select(x => x.Id)
            .SequenceEqual(["a.old", "c.new", "b.mid"]), "Name sort did not order alphabetically");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Newest, "en", highlightedKey: "mod:a.old")
            .First().Id == "a.old", "Highlighted item was not pinned to top");
        Check(WorkshopCatalogSort.Order(parsedSort, WorkshopSortMode.Newest, "en", recentOrder: ["mod:b.mid", "mod:a.old", "plugin:c.new"])
            .Select(x => x.Id).SequenceEqual(["b.mid", "a.old", "c.new"]), "Recent library view order was not preserved");

        Console.WriteLine("PASS  Pack parsing, dependency selection, pinning, sorting and compatibility");
    }

    private static void CheckUrsaMigration(WorkshopPack template)
    {
        var core = template.Components[0] with { Version = "0.6.1" };
        var car = core with { Id = "ursa_p7plus", Required = false, Requires = ["core"],
            Sha256 = new string('b', 64), MinCoreVersion = "0.6.1" };
        var pack = template with { Components = [core, car, car with { Id = "ursa_p7", Sha256 = new string('c', 64) }] };
        var old = new WorkshopInstalledRecord
        {
            Id = "community.ursa", PackLayout = "ursa-v1", Version = "0.6.0", Enabled = true,
            PackComponents =
            [
                new("core", "0.6.0", new string('d', 64), false, ["plugins/ursa_core.asi"], "", [], Required: true),
                new(car.Id, "0.6.0", new string('e', 64), false, ["mods/stream/p7plus.zft"], "", ["core"], Required: false),
                new("ursa_x2", "0.6.0", new string('f', 64), false, ["mods/stream/seasparrow.zft"], "", ["core"], Required: false)
            ]
        };
        var otherLayout = pack with { Layout = "ursa-v2" };
        if (WorkshopPackPlanner.HasUpdate(otherLayout, old))
            throw new InvalidOperationException("A registered v1 must not silently switch to v2");
        try
        {
            WorkshopPackPlanner.Plan(otherLayout, old, [car.Id], [], "en");
            throw new Exception("A registered v1 could be converted to v2 without removal");
        }
        catch (InvalidOperationException) { }
        var updates = WorkshopPackPlanner.ComponentUpdates(pack, old).Select(c => c.Id).ToHashSet();
        var plan = WorkshopPackPlanner.Plan(pack, old, [car.Id], [], "en");
        if (!updates.SetEquals(["core", car.Id]) || !updates.SetEquals(plan.Downloads.Select(c => c.Id)) ||
            plan.Removed is not [{ Id: "ursa_x2" }] || plan.Retained.Count != 0)
            throw new InvalidOperationException("An upgrade must review X2 removal without opting in to new cars.");
        var configured = WorkshopPackPlanner.Plan(pack, old, [car.Id], [car.Id], "en", keepInstalled: true);
        if (configured.Downloads.Count != 0 || configured.Removed.Count != 0 || configured.Retained.Count != 3)
            throw new InvalidOperationException("Configuring the old pack attempted a migration.");

        void RejectMix(string[] selected, string[] pins, string[] skipped, bool configure = false)
        {
            try { WorkshopPackPlanner.Plan(pack, old, selected, pins, "en", skipped, configure); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Ursa migration mixed generations or silently removed a protected car.");
        }
        RejectMix([car.Id], ["core"], []);
        RejectMix([car.Id], [car.Id], []);
        RejectMix([car.Id], [], [car.Id]);
        RejectMix([car.Id], ["ursa_x2"], []);
        RejectMix([car.Id, "ursa_x2"], [], []);
        RejectMix(["ursa_p7"], [], [], configure: true);
        old.PackComponents[1] = old.PackComponents[1] with { Pinned = true };
        if (WorkshopPackPlanner.HasUpdate(pack, old))
            throw new InvalidOperationException("A locked 0.6.0 car was advertised as ready to migrate.");

        var rollback = template with { Components = [core with { Version = "0.6.0", Sha256 = new string('d', 64) }] };
        var current = new WorkshopInstalledRecord
        {
            Id = old.Id, PackLayout = old.PackLayout, Version = "0.6.1", Enabled = true,
            PackComponents = [new("core", "0.6.1", core.Sha256, false, ["mods/UrsaBootstrap.dll"], "", [], Required: true)]
        };
        if (WorkshopPackPlanner.HasUpdate(rollback, current) ||
            WorkshopPackPlanner.Plan(rollback, current, [], [], "en", keepInstalled: true).Retained.Count != 1)
            throw new InvalidOperationException("A rolled-back catalog must not downgrade the isolated Ursa installation.");
    }
}
