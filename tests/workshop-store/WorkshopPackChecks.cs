using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Engine;

internal static class WorkshopPackChecks
{
    // Opt-in smoke test. Only read source ZIPs. Publish into a disposable build and never run its files.
    internal static async Task VerifyFixtureAsync(string root, string draft, string directory)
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
        var removed = LauncherWorkshopStore.UninstallModRecord(record, registry, _ => null);
        if (!removed.Ok || record.Files.Any(f => File.Exists(Path.Combine(targetRoot, f))))
            throw new InvalidOperationException("Fixture removal failed. " + removed.Message);
        Console.WriteLine("PASS  Fixture uninstalled");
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
        Check(Parse(isolated).Single().Pack is { Layout: "ursa-v2", Targets.Count: 3 },
            "The isolated Ursa core must support its three standard targets.");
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
}
