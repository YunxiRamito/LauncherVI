using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record WorkshopModUpdate(WorkshopItem Item, WorkshopInstalledRecord Installed, ModTargetBuild Build)
{
    // A mod can have several installations. Deduplicate only for the summary, never for selection.
    internal static int ModCount(IEnumerable<WorkshopModUpdate> updates) =>
        updates.DistinctBy(update => update.Item.Id, StringComparer.OrdinalIgnoreCase).Count();

    internal static WorkshopModUpdate[] InScope(IEnumerable<WorkshopModUpdate> updates,
        IReadOnlyList<WorkshopInstalledRecord> installations) =>
        updates.Where(update => installations.Any(update.Matches)).ToArray();

    internal bool Matches(WorkshopInstalledRecord? current) =>
        current is { Kind: "mod", SourceType: "workshop" } &&
        current.Id.Equals(Item.Id, StringComparison.OrdinalIgnoreCase) &&
        current.Version == Installed.Version && current.Sha256 == Installed.Sha256 &&
        current.InstalledAt == Installed.InstalledAt && current.Enabled == Installed.Enabled &&
        current.InstallLayout == Installed.InstallLayout &&
        LauncherWorkshopStore.MatchesTargetBuild(current, Build) &&
        LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, Installed.InstalledPath);
}

internal static partial class LauncherWorkshopStore
{
    // v8 was published as a VODKA mods/ package before its VISE layout was
    // identified. Never infer a layout transition from a version alone.
    internal static bool IsPandaMartLayoutFix(WorkshopInstalledRecord prior, WorkshopItem? item) =>
        item is { Kind: "mod", PackageMode: "mod-package", Id: "PandaMart", Version: "8",
            InstallLayout: LauncherWorkshopCatalogParser.LayoutVisePlugins,
            TargetRepos: ["skuza-oss/vodka"], EffectiveProxyFiles.Count: 0 } &&
        item.PackageSha256 == LauncherWorkshopCatalogParser.PandaMartV8Hash &&
        IsMisplacedPandaMart(prior);

    internal static bool IsMisplacedPandaMart(WorkshopInstalledRecord prior) =>
        prior is { Kind: "mod", SourceType: "workshop", Id: "PandaMart", Version: "8",
            TargetRepo: "skuza-oss/vodka", InstallLayout: LauncherWorkshopCatalogParser.LayoutModsDir,
            ProxyFiles.Count: 0 } &&
        string.Equals(prior.Sha256, LauncherWorkshopCatalogParser.PandaMartV8Hash, StringComparison.OrdinalIgnoreCase) &&
        prior.Files.Contains("mods/plugins/phonemod.asi", StringComparer.OrdinalIgnoreCase);

    internal static bool CanUpdateMod(WorkshopInstalledRecord record, WorkshopItem item) =>
        (record.InstallLayout == item.InstallLayout && HasModUpdate(record, item.Version)) ||
        IsPandaMartLayoutFix(record, item);

    // Workshop versions include v6, dotted dates and prereleases. Opaque labels and
    // cosmetic changes are not evidence that a package is newer than the local copy.
    private static readonly Regex ModVersion = new(
        @"^v?([0-9]+(?:\.[0-9]+){0,3})(?:[-.]?(alpha|beta|rc)[.-]?([0-9]*))?(?:\+[a-z0-9.-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool HasModUpdate(WorkshopInstalledRecord record, string? targetVersion)
    {
        if (record.SourceType != "workshop" || record.Kind != "mod" ||
            string.Equals(record.Version, targetVersion, StringComparison.OrdinalIgnoreCase)) return false;

        static int[]? Parse(string? value)
        {
            if (value is not { Length: > 0 and <= 96 }) return null;
            var match = ModVersion.Match(value.Trim());
            if (!match.Success) return null;
            var parts = match.Groups[1].Value.Split('.');
            int[] numbers = new int[6];
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], out numbers[i])) return null;
            numbers[4] = match.Groups[2].Value.ToLowerInvariant() switch
            {
                "alpha" => 0, "beta" => 1, "rc" => 2, _ => 3,
            };
            if (match.Groups[3].Length > 0 && !int.TryParse(match.Groups[3].Value, out numbers[5])) return null;
            return numbers;
        }

        return Parse(record.Version) is { } current && Parse(targetVersion) is { } next &&
            next.AsSpan().SequenceCompareTo(current) > 0;
    }

    internal static IReadOnlyList<WorkshopModUpdate> FindModUpdates(IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyList<WorkshopInstalledRecord> records, IReadOnlyList<ModTargetBuild> builds)
    {
        var result = new List<WorkshopModUpdate>();
        var runtime = catalog.FirstOrDefault(IsViseRuntimePackage);
        foreach (var item in catalog.Where(i => i.Kind == "mod").DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!LauncherVersionRequirement.Allows(item.MinLauncherVersion) ||
                !item.TryPackage(out _) ||
                item.PackageSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                item.SizeBytes > MaxPackageBytes || IsXboxTrigger(item.Id) ||
                (IsViseRuntime(item.Id) && !IsViseRuntimePackage(item)) ||
                !IsCompatibleWorkshopPackage(item) ||
                IsModVersionSkipped?.Invoke(item.Id, item.Version) == true)
                continue;

            foreach (var record in records)
            {
                if (!record.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) || !CanUpdateMod(record, item) ||
                    (item.TargetRepos.Count > 0 && !item.TargetRepos.Contains(record.TargetRepo, StringComparer.OrdinalIgnoreCase)) ||
                    !IsRecordPresentOnDisk(record)) continue;
                // A shared appdata-mods installation can serve multiple builds. Offer it only once.
                var build = builds.FirstOrDefault(b => MatchesTargetBuild(record, b));
                if (build is null || !SupportsWorkshopBuild(item.Id, build) ||
                    WorkshopModConflict.Find(item, build, records) is not null) continue;
                if (item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins && VisePrefix(build.Directory) is null &&
                    (runtime is null || !CanAddViseRuntime(build, runtime) || WorkshopModConflict.Find(runtime, build, records) is not null))
                    continue;
                result.Add(new(item, record, build));
            }
        }
        return result;
    }

    internal static bool IsCurrentModUpdate(WorkshopModUpdate update) =>
        IsCompatibleWorkshopPackage(update.Item) &&
        LoadDeployedBuilds().Contains(update.Build) &&
        LauncherWorkshopRegistry.Default().Load().Any(r => update.Matches(r) && IsRecordPresentOnDisk(r));

    // Only selected installations are scheduled. A selected dependency runs before its
    // dependents in the same build, while independent items and builds run concurrently.
    internal static async Task<IReadOnlyList<(WorkshopModUpdate Update, bool Ok, string Message)>> RunModUpdatesAsync(
        IReadOnlyList<WorkshopModUpdate> selected, string dependencyFailure,
        Func<WorkshopModUpdate, int, Task<(bool Ok, string Message)>> apply, CancellationToken cancellation)
    {
        var results = new List<(WorkshopModUpdate Update, bool Ok, string Message)>();
        int startedIndex = 0;

        async Task<(bool Ok, string Message)> ApplyAsync(WorkshopModUpdate update)
        {
            try { return await apply(update, Interlocked.Increment(ref startedIndex)); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception error) { return (false, error.Message); }
        }

        async Task RunBuildGroupAsync(IEnumerable<WorkshopModUpdate> items)
        {
            var pending = items.DistinctBy(u => u.Item.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(u => u.Item.Id, StringComparer.OrdinalIgnoreCase);
            var running = new Dictionary<string, Task<(bool Ok, string Message)>>(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Finish(WorkshopModUpdate update, bool ok, string message)
            {
                string id = update.Item.Id;
                pending.Remove(id);
                running.Remove(id);
                if (!ok) failed.Add(id);
                lock (results) results.Add((update, ok, message));
            }

            // Keep running items in pending until their result is known. Only this loop mutates
            // the group state. Resume on the caller's context because apply can update WinUI.
            while (pending.Count > 0)
            {
                bool skipped = false;
                foreach (var update in pending.Values.ToArray())
                {
                    if (cancellation.IsCancellationRequested) break;
                    string id = update.Item.Id;
                    if (running.ContainsKey(id)) continue;
                    var dependencies = update.Item.EffectiveDependencies;
                    if (dependencies.Any(failed.Contains))
                    {
                        Finish(update, false, dependencyFailure);
                        skipped = true;
                    }
                    else if (!dependencies.Any(pending.ContainsKey))
                        running.Add(id, ApplyAsync(update));
                }

                if (running.Count == 0)
                {
                    if (cancellation.IsCancellationRequested) break;
                    if (skipped) continue;
                    // All remaining items are in or depend on a cycle.
                    foreach (var update in pending.Values.ToArray()) Finish(update, false, dependencyFailure);
                    break;
                }
                await Task.WhenAny(running.Values);
                foreach (var (id, task) in running.Where(pair => pair.Value.IsCompleted).ToArray())
                {
                    if (task.IsCanceled && cancellation.IsCancellationRequested)
                    {
                        running.Remove(id);
                        pending.Remove(id);
                        continue;
                    }
                    var outcome = await task;
                    Finish(pending[id], outcome.Ok, outcome.Message);
                }
            }
        }

        await Task.WhenAll(selected.GroupBy(u => u.Build).Select(RunBuildGroupAsync));
        return results;
    }
}
