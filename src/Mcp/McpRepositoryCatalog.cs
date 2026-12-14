using System.IO;
using System.Text.Json;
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
        HashSet<string> installedKeys, JsonArray installed, string filter, JsonObject? hardware)
    {
        var catalog = refresh.Catalog;
        bool live = !refresh.UsedFallback && catalog is not null;
        bool fromMemory = !live && catalog?.ContentHash is not null;
        var brands = LauncherRepositoryFilterStore.SelectedBrands;
        var adapters = LauncherGpuInventory.Detect();
        var repos = (catalog?.Repositories ?? [])
            .Where(r => filter.Length == 0 || LauncherRepositoryInstall.Same(filter, r.Repo))
            .DistinctBy(r => r.Repo, StringComparer.OrdinalIgnoreCase).ToList();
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

        var samples = hardware is null ? null : ReadSamples(hardware, result);
        // The official API truncates a tool message at 24k characters. Keep whole, valid JSON
        // rows and reserve space for counts and fallback information even for very large installs.
        int remaining = 22_000 - result.ToJsonString().Length;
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
            // Include a matching version even if the newest packages target another GPU.
            var picks = versions.Take(filter.Length > 0 ? 20 : 3).ToList();
            if (versions.FirstOrDefault(v => RepositoryBuildMatcher.IsVersionCompatible(v, adapters)) is { } best
                && !picks.Contains(best))
                picks.Add(best);
            foreach (var version in picks)
            {
                var match = RepositoryBuildMatcher.Select(version.Builds, adapters);
                var entry = new JsonObject
                {
                    ["name"] = version.Name,
                    ["label"] = version.DisplayName,
                    ["builtAt"] = version.BuiltAt,
                    ["gpuMatch"] = match?.Reason ?? (adapters.Count == 0 ? "unknown" : "no_match"),
                    ["buildId"] = match?.Build.Id,
                    ["downloadBytes"] = match?.Build.Asset.SizeBytes
                };
                if (filter.Length > 0 && listed.Count == 0)
                {
                    string notes = string.Join(" ", version.NotesFor(language).Take(4));
                    entry["notes"] = notes.Length <= 360 ? notes : notes[..360] + "…";
                }
                listed.Add(entry);
            }
            if (samples is not null)
                row["performance"] = samples.GetValueOrDefault(repo.Repo);
            int length = row.ToJsonString().Length + 1;
            if (length > remaining)
            {
                result["catalogTruncated"] = true;
                continue;
            }
            remaining -= length;
            rows.Add(row);
        }
        return new McpToolResult(result, IsError: catalog is null);
    }

    private static bool Deployable(RepositoryVersion version) =>
        !version.Retired && version.Builds.Any(build => build.Asset.IsUsable);

    private static bool MatchesFilter(RepositoryRecord repo, IReadOnlyList<string> brands) =>
        brands.Count == 0 || repo.Categories.Count == 0 ||
        repo.Categories.Any(brand => brands.Contains(brand, StringComparer.OrdinalIgnoreCase));

    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    // The widget may estimate by GPU tier or global average. Only report observations
    // for an exact repository and GPU here, retaining Laptop/Ti/Super distinctions.
    private static Dictionary<string, JsonObject>? ReadSamples(JsonObject hardware, JsonObject result)
    {
        var models = (hardware["gpus"] as JsonArray ?? []).Select(g => g?["model"]?.GetValue<string>())
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        result["performanceSource"] = models.Count == 0 ? "gpu_unknown" : "unavailable";
        if (models.Count == 0)
            return null;
        try
        {
            string path = Path.Combine(LauncherPaths.DataDir, "portwatch-cache", "site-stats.json");
            using var file = File.OpenRead(path);
            if (file.Length > 4 * 1024 * 1024)
                return null;
            using var data = JsonDocument.Parse(file);
            if (!data.RootElement.TryGetProperty("repos", out var repos) || repos.ValueKind != JsonValueKind.Array)
                return null;
            var samples = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var repo in repos.EnumerateArray())
            {
                if (repo.ValueKind != JsonValueKind.Object || !repo.TryGetProperty("repo", out var id) ||
                    id.ValueKind != JsonValueKind.String || id.GetString() is not { } key ||
                    !repo.TryGetProperty("topGpus", out var gpus) || gpus.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var row in gpus.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("gpu", out var gpu) ||
                        gpu.ValueKind != JsonValueKind.String || gpu.GetString() is not { } model ||
                        !models.Contains(model) || !row.TryGetProperty("fpsSamples", out var count) ||
                        count.ValueKind != JsonValueKind.Number ||
                        !count.TryGetInt32(out int n) || n <= 0 || !row.TryGetProperty("avgFps", out var fps) ||
                        fps.ValueKind != JsonValueKind.Number ||
                        !fps.TryGetDouble(out double avg) || avg is not (> 0 and <= 400))
                        continue;
                    samples[key] = new JsonObject
                    {
                        ["gpu"] = model, ["fpsSamples"] = n, ["avgFps"] = avg, ["smallSample"] = n < 3
                    };
                    break;
                }
            }
            result["performanceSource"] = "star_scout_cache";
            result["performanceCachedAtUtc"] = File.GetLastWriteTimeUtc(path);
            result["performanceScope"] = "Same GPU, mixed versions/settings. Missing means insufficient data. Do not predict FPS.";
            return samples;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
