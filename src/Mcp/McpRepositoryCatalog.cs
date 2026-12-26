using System.IO;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

/// <summary>Shared by in-app AI and stdio MCP. Never substitute store adapters for the port catalog.</summary>
internal static class McpRepositoryCatalog
{
    internal static async Task<CatalogRefreshResult> RefreshAsync(CancellationToken cancellation)
    {
        var current = LauncherRuntime.RepositoryCatalog;
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        var refresh = await downloader.RefreshCatalogIfChangedAsync(current, cancellation, TimeSpan.FromSeconds(8))
            .ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        // Don't replace a newer catalog the picker loaded while this request was in flight.
        if (refresh.Updated && ReferenceEquals(current, LauncherRuntime.RepositoryCatalog))
            LauncherRuntime.RepositoryCatalog = refresh.Catalog;
        return refresh;
    }

    internal static McpToolResult Describe(CatalogRefreshResult refresh, string language, string active,
        HashSet<string> installedKeys, JsonArray installed, string filter, JsonObject? hardware,
        bool allBrands, int offset, int limit)
    {
        var catalog = refresh.Catalog;
        bool live = !refresh.UsedFallback && catalog is not null;
        bool fromMemory = !live && catalog?.ContentHash is not null;
        var brands = LauncherRepositoryFilterStore.SelectedBrands;
        var adapters = LauncherGpuInventory.Detect();
        var candidates = (catalog?.Repositories ?? [])
            .Where(r => filter.Length == 0 || LauncherRepositoryInstall.Same(filter, r.Repo))
            .DistinctBy(r => r.Repo, StringComparer.OrdinalIgnoreCase).ToList();
        var repos = allBrands ? candidates : candidates.Where(r => MatchesFilter(r, brands)).ToList();
        int downloadable = repos.Count(r => r.Versions.Any(Deployable));
        string source = catalog is null ? "unavailable" : live ? "live" : fromMemory ? "memory" : "offline";
        string status = catalog is null ? "unavailable" : fromMemory ? "stale" : !live ? "offline"
            : catalog.Repositories.Any(r => r.Versions.Any(Deployable)) ? "ready" : "empty";
        var rows = new JsonArray();
        var result = new JsonObject
        {
            ["ok"] = catalog is not null,
            ["activeRepoId"] = active,
            ["catalogSource"] = source,
            ["catalogStatus"] = status,
            ["catalogCount"] = repos.Count,
            ["allBrandCount"] = candidates.Count,
            ["includeAllBrands"] = allBrands,
            ["versionOffset"] = offset,
            ["versionLimit"] = limit,
            ["matchingBrandCount"] = repos.Count(r => MatchesFilter(r, brands)),
            ["brandFilter"] = Strings(brands),
            ["downloadableCount"] = live ? downloadable : null,
            ["catalog"] = rows,
            ["installedCount"] = installed.Count,
            ["installed"] = installed
        };
        if (filter.Length != 0)
            result["filteredByRepoId"] = true;
        if (catalog is null)
        {
            result["error"] = "catalog_unavailable";
            result["message"] = "Repository catalog unavailable. Only local installations are known. Retry before recommending.";
        }
        else if (!live)
            result["warning"] = "Catalog refresh failed. Current downloads are unverified. Retired versions are launch-only.";

        var samples = hardware is null ? null : McpStarScoutSamples.Read(
            Path.Combine(LauncherPaths.DataDir, "portwatch-cache", "site-stats.json"), hardware, result);
        // Inventory.Name can be a family label ("GeForce RTX 40"). Use the exact
        // hardware reader model for samples and classify it separately for build matching.
        GpuAdapter[] primaryAdapters = result["performanceGpu"]?.GetValue<string>() is { } gpu
            ? [LauncherGpuInventory.Classify(gpu)] : [];
        bool compare = samples != null && filter.Length == 0 && offset == 0;
        // The official API truncates a tool message at 24k characters. Keep whole, valid JSON
        // rows and reserve space for counts and fallback information even for very large installs.
        int remaining = (compare ? 20_500 : 22_000) - result.ToJsonString().Length;
        while (remaining < 15_000 && installed.Count > 0)
        {
            remaining += installed[^1]!.ToJsonString().Length;
            installed.RemoveAt(installed.Count - 1);
            result["installedTruncated"] = true;
        }
        foreach (var repo in repos)
        {
            var versions = LauncherVersionOrder.Sort(repo.Versions.Where(Deployable));
            var row = new JsonObject
            {
                ["repoId"] = repo.Repo,
                ["name"] = repo.Title(language),
                ["categories"] = Strings(repo.Categories),
                ["matchesBrandFilter"] = MatchesFilter(repo, brands),
                ["isInstalled"] = installedKeys.Contains(repo.Repo),
                ["downloadable"] = !live && versions.Count > 0 ? null : versions.Count > 0,
                ["versionCount"] = versions.Count
            };
            var listed = new JsonArray();
            row["availableVersions"] = listed;
            // Report compatible older builds separately so every page obeys the requested limit.
            row["bestMatchingVersion"] = versions.FirstOrDefault(v =>
                v.Builds.Any(b => b.Asset.IsUsable && RepositoryBuildMatcher.IsCompatible(b, adapters)))?.Name;
            foreach (var version in versions.Skip(offset).Take(limit))
            {
                var usable = version.Builds.Where(b => b.Asset.IsUsable).ToArray();
                var match = RepositoryBuildMatcher.Select(usable, adapters);
                var fallback = usable.Length == 1 ? usable[0] : null;
                var entry = new JsonObject
                {
                    ["name"] = version.Name,
                    ["label"] = version.DisplayName,
                    ["builtAt"] = version.BuiltAt,
                    ["downloadable"] = live ? true : null,
                    ["availableBuildCount"] = usable.Length,
                    ["gpuMatch"] = match?.Reason ?? (adapters.Count == 0 ? "unknown" : "no_match"),
                    ["buildId"] = match?.Build.Id,
                    ["downloadBytes"] = (match?.Build ?? fallback)?.Asset.SizeBytes,
                    ["downloadSizeSource"] = match is not null ? "matching_build" : fallback is not null ? "only_build" : "varies_by_build"
                };
                if (filter.Length > 0 && listed.Count == 0)
                {
                    string notes = string.Join(" ", version.NotesFor(language).Take(4));
                    entry["notes"] = notes.Length <= 360 ? notes : notes[..360] + "…";
                }
                listed.Add(entry);
            }
            row["nextVersionOffset"] = offset + listed.Count < versions.Count ? offset + listed.Count : null;
            if (samples is not null)
            {
                var sample = samples.ForRepo(repo.Repo);
                sample["compatibleVersion"] = primaryAdapters.Length == 0 ? null : versions.FirstOrDefault(v =>
                    v.Builds.Any(b => b.Asset.IsUsable && RepositoryBuildMatcher.IsCompatible(b, primaryAdapters)))?.Name;
                row["performance"] = sample;
            }
            int length = row.ToJsonString().Length + 1;
            while (length > remaining && listed.Count > 1)
            {
                listed.RemoveAt(listed.Count - 1);
                row["nextVersionOffset"] = offset + listed.Count;
                length = row.ToJsonString().Length + 1;
            }
            if (length > remaining)
            {
                result["catalogTruncated"] = true;
                continue;
            }
            remaining -= length;
            rows.Add(row);
        }
        if (compare) result["scoutComparison"] = McpStarScoutSamples.Compare(result, rows, language);
        return new McpToolResult(result, IsError: catalog is null);
    }

    private static bool Deployable(RepositoryVersion version) =>
        !version.Retired && version.IsLauncherCompatible && version.Builds.Any(build => build.Asset.IsUsable);

    private static bool MatchesFilter(RepositoryRecord repo, IReadOnlyList<string> brands) =>
        brands.Count == 0 || repo.Categories.Count == 0 ||
        repo.Categories.Any(brand => brands.Contains(brand, StringComparer.OrdinalIgnoreCase));

    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
}
