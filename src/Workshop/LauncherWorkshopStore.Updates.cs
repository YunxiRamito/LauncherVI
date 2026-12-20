using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record WorkshopModUpdate(WorkshopItem Item, WorkshopInstalledRecord Installed, ModTargetBuild Build)
{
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
                !LauncherWorkshopCatalogParser.IsAllowedPackageUrl(item.PackageUrl, out _) ||
                item.PackageSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                item.SizeBytes > MaxPackageBytes || IsXboxTrigger(item.Id) ||
                (IsViseRuntime(item.Id) && !IsViseRuntimePackage(item)) ||
                (item.Id.Equals("community.leonidasub", StringComparison.OrdinalIgnoreCase) && !IsLeonidaPackage(item)))
                continue;

            foreach (var record in records)
            {
                if (!record.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) || !HasModUpdate(record, item.Version) ||
                    record.InstallLayout != item.InstallLayout ||
                    (item.TargetRepos.Count > 0 && !item.TargetRepos.Contains(record.TargetRepo, StringComparer.OrdinalIgnoreCase)) ||
                    !IsRecordPresentOnDisk(record)) continue;
                // A shared appdata-mods installation can serve multiple builds. Offer it only once.
                var build = builds.FirstOrDefault(b => MatchesTargetBuild(record, b));
                if (build is null || WorkshopModConflict.Find(item, build, records) is not null) continue;
                if (item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins && VisePrefix(build.Directory) is null &&
                    (runtime is null || !CanAddViseRuntime(build, runtime) || WorkshopModConflict.Find(runtime, build, records) is not null))
                    continue;
                result.Add(new(item, record, build));
            }
        }
        return result;
    }

    internal static bool IsCurrentModUpdate(WorkshopModUpdate update) =>
        LoadDeployedBuilds().Contains(update.Build) &&
        LauncherWorkshopRegistry.Default().Load().Any(r => update.Matches(r) && IsRecordPresentOnDisk(r));
}
