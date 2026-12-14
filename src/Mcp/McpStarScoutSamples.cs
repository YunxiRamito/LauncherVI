using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Mcp;

// Community observations describe the same model, not the current game or a specific build.
internal sealed class McpStarScoutSamples
{
    private readonly Dictionary<string, JsonObject> _repos = new(StringComparer.OrdinalIgnoreCase);
    private string _missingReason = "repo_not_in_cache";
    internal JsonObject ForRepo(string id) => _repos.TryGetValue(id, out var row)
        ? (JsonObject)row.DeepClone() : new JsonObject { ["reason"] = _missingReason };

    // Preserve Laptop, Ti, Super, XT, etc. Similar tiers are not evidence for another card.
    internal static string Normalize(string model)
    {
        string name = Regex.Replace(model.ToUpperInvariant(), @"\((?:R|TM)\)|\b(?:NVIDIA|GEFORCE|AMD|INTEL|GPU|SERIES|EDITION)\b", " ");
        name = Regex.Replace(name, @"\b(?:MOBILE|NOTEBOOK)\b", "LAPTOP");
        name = Regex.Replace(name, @"\bRADEON\s+(?=RX)", "");
        return Regex.Replace(name, "[^A-Z0-9]", "");
    }

    internal static McpStarScoutSamples Read(string path, JsonObject hardware, JsonObject result)
    {
        var samples = new McpStarScoutSamples();
        McpStarScoutSamples Missing(string reason)
        {
            result["performanceSource"] = "unavailable";
            result["performanceReason"] = samples._missingReason = reason;
            return samples;
        }
        if (hardware["primaryGpu"]?["model"]?.GetValue<string>() is not { } primary ||
            Normalize(primary) is not { Length: > 0 } normalized)
            return Missing("gpu_unknown");

        result["performanceGpu"] = primary;
        result["performanceGpuNormalized"] = normalized;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 4 * 1024 * 1024) return Missing("cache_too_large");
            using var data = JsonDocument.Parse(file);
            if (data.RootElement.ValueKind != JsonValueKind.Object ||
                !data.RootElement.TryGetProperty("repos", out var repos) || repos.ValueKind != JsonValueKind.Array)
                return Missing("invalid_cache");
            result["performanceCachedAtUtc"] = File.GetLastWriteTimeUtc(path);
            foreach (var repo in repos.EnumerateArray())
            {
                if (repo.ValueKind != JsonValueKind.Object || !repo.TryGetProperty("repo", out var id) ||
                    id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 } key) continue;
                samples._repos[key] = Match(repo, normalized);
            }
            result["performanceSource"] = "star_scout_cache";
            result["performanceScope"] = "Same GPU only. Mixed versions and settings. Not a live measurement or FPS prediction.";
            if (samples._repos.Count == 0) return Missing("empty_cache");
            return samples;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return Missing("offline_no_cache");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Missing("cache_unreadable"); }
        catch (JsonException) { return Missing("invalid_cache"); }
    }

    private static JsonObject Match(JsonElement repo, string normalized)
    {
        if (!repo.TryGetProperty("topGpus", out var gpus) || gpus.ValueKind != JsonValueKind.Array)
            return new JsonObject { ["reason"] = "gpu_breakdown_missing" };
        int bestCount = -1;
        string? matchedKey = null;
        double? median = null;
        double? low1 = null;
        JsonArray? range = null;
        string missing = gpus.GetArrayLength() == 0 ? "no_samples" : "gpu_not_in_sample";
        foreach (var row in gpus.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("gpu", out var gpu) ||
                gpu.ValueKind != JsonValueKind.String || gpu.GetString() is not { Length: > 0 and <= 160 } model ||
                Normalize(model) != normalized) continue;
            missing = "invalid_sample";
            if (!row.TryGetProperty("fpsSamples", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out int n) || n < 0 || n <= bestCount) continue;
            if (n == 0) { bestCount = 0; matchedKey = model; continue; }
            if (!row.TryGetProperty("avgFps", out var fps) || fps.ValueKind != JsonValueKind.Number ||
                !fps.TryGetDouble(out double value) || value is not (> 0 and <= 400)) continue;
            bestCount = n;
            matchedKey = model;
            median = value;
            // /api/stats/summary already aggregates per machine. Its avgFps is the median of
            // machine averages, and fpsRange contains the 25th and 75th percentiles.
            low1 = row.TryGetProperty("low1Fps", out var low) && low.ValueKind == JsonValueKind.Number &&
                low.TryGetDouble(out double measured) && measured is > 0 and <= 400 ? measured : null;
            range = null;
            if (row.TryGetProperty("fpsRange", out var bounds) && bounds.ValueKind == JsonValueKind.Array &&
                bounds.GetArrayLength() == 2 && bounds[0].ValueKind == JsonValueKind.Number && bounds[1].ValueKind == JsonValueKind.Number &&
                bounds[0].TryGetDouble(out double lower) && bounds[1].TryGetDouble(out double upper) &&
                lower > 0 && lower <= value && value <= upper && upper <= 400)
                range = new JsonArray(lower, upper);
        }
        var result = new JsonObject
        {
            ["matchedGpuKey"] = matchedKey,
            ["reason"] = bestCount switch { < 0 => missing, 0 => "no_fps_samples", < 3 => "insufficient_samples", _ => "same_gpu" }
        };
        if (bestCount >= 0) result["fpsSamples"] = bestCount;
        if (bestCount > 0) result["smallSample"] = bestCount < 3;
        if (bestCount >= 3)
        {
            result["avgFps"] = median; // Existing consumers use the upstream field name.
            result["medianFps"] = median;
            result["low1Fps"] = low1;
            result["fpsRange"] = range;
            result["rangeType"] = range is null ? null : "p25_p75";
            if (range is null || low1 is null) result["missingMetricsReason"] = "not_reported_or_invalid";
        }
        return result;
    }
}
