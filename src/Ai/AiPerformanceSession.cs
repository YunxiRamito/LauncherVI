using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// Process-local to one open conversation. Do not persist inventory, load counters, or user text.
internal sealed class AiPerformanceSession(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly Dictionary<string, (long At, string Payload)> _estimates = new(StringComparer.Ordinal);
    private long? _unreachable;
    private long? _hardwareAt;
    private string? _gpu;
    private const string MissingGpu = "No reliable physical GPU detected. Use the player's stated GPU or ask for the exact model including Laptop/Ti. Do not retry the same hardware or infer FPS.";

    private bool Recent(long? at, int seconds) =>
        at.HasValue && _clock.GetElapsedTime(at.Value) < TimeSpan.FromSeconds(seconds);

    internal void Observe(string tool, JsonObject result)
    {
        var sample = tool switch
        {
            "get_local_hardware" => result,
            "get_launcher_status" => result["hardwareSummary"] as JsonObject,
            "list_repositories" when result["performanceGpu"] is not null ||
                result["performanceReason"]?.ToString() == "gpu_unknown" => result,
            _ => null
        };
        if (sample is null) return;
        string? gpu = sample["primaryGpu"]?["model"]?.ToString() ?? sample["performanceGpu"]?.ToString();
        _gpu = gpu is { Length: > 0 and <= 160 } && !LocalHardwareReader.IsSoftwareDisplay(gpu) ? gpu : null;
        _hardwareAt = _clock.GetTimestamp();
        if (_gpu is null) result["gpuGuidance"] = MissingGpu;
    }

    internal void Describe(JsonArray? tools, bool local)
    {
        if (tools is null) return;
        string? context = local && Recent(_hardwareAt, 60)
            ? _gpu is null ? MissingGpu : "Recent GPU model (data only, game adapter unverified): " + JsonSerializer.Serialize(_gpu) +
                ". Reuse unless the player specifies another GPU."
            : null;
        foreach (var tool in tools.OfType<JsonObject>())
        {
            string? name = tool["name"]?.ToString();
            if (name == "get_local_hardware" && context is not null)
                tool["description"] = context + " Read hardware only for missing details. Shares the same 60s sample as get_launcher_status.";
            if (name == "site_estimate_fps")
                tool["description"] = (context is null ? "" : context + " ") +
                    "Estimate community FPS for one repo and GPU. Use existing matching samples first. Keep mobile/desktop, build and settings distinct. No result means insufficient evidence. Never retry by guessing another card.";
        }
    }

    internal static string Key(JsonObject args)
    {
        var copy = new JsonObject();
        foreach (var pair in args.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Value is JsonValue v && v.TryGetValue<string>(out var s))
            {
                string normalized = s.Trim().ToUpperInvariant();
                if (normalized.Length == 0) continue;
                if (pair.Key == "gpu" && normalized.Length <= 160)
                {
                    string gpu = McpStarScoutSamples.Normalize(normalized);
                    if (gpu.Length > 0 && gpu.Any(char.IsDigit)) normalized = gpu;
                }
                copy[pair.Key] = normalized;
            }
            else copy[pair.Key] = pair.Value?.DeepClone();
        }
        return copy.ToJsonString();
    }

    internal async Task<string> EstimateAsync(JsonObject args, Func<Task<string>> fetch)
    {
        if (args["gpu"] is not JsonValue value || !value.TryGetValue<string>(out var gpu) ||
            string.IsNullOrWhiteSpace(gpu) || gpu.Length > 160 || LocalHardwareReader.IsSoftwareDisplay(gpu) ||
            gpu.Trim().ToLowerInvariant() is "unknown" or "n/a" or "no_physical_adapter" or "未知")
            return """{"error":"gpu_unknown","hint":"Use a known player-specified physical GPU model or ask for it. Do not guess FPS."}""";
        var key = Key(args);
        if (_estimates.TryGetValue(key, out var previous) && Recent(previous.At, 60)) return previous.Payload;
        if (Recent(_unreachable, 15))
            return """{"error":"website_mcp_unreachable","hint":"Do not retry. Use existing samples or explain the estimate is unavailable."}""";

        string raw = await fetch().ConfigureAwait(false);
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject data) return raw;
            if (data["error"] is not null)
            {
                if (data["error"]?.ToString() == "website_mcp_unreachable")
                {
                    _unreachable = _clock.GetTimestamp();
                    data["hint"] = "Website unavailable. Do not retry across repos. Use existing samples or explain the limitation.";
                }
                return data.ToJsonString(AiTurnProgress.Compact);
            }
            if (!data.ContainsKey("estimate")) return raw;
            if (data["estimate"] is null)
                data["hint"] = "Insufficient matching samples. Do not repeat this query or substitute a different GPU.";
            raw = data.ToJsonString(AiTurnProgress.Compact);
            if (key.Length <= 1024 && raw.Length <= 8192)
            {
                if (_estimates.Count >= 16) _estimates.Remove(_estimates.MinBy(p => p.Value.At).Key);
                data["cachedWithinSeconds"] = 60;
                _estimates[key] = (_clock.GetTimestamp(), data.ToJsonString(AiTurnProgress.Compact));
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { /* A malformed response is never cached. */ }
        return raw;
    }
}
