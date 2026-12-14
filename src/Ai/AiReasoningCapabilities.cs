using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// An absent list keeps the manual picker. Only a clear negative signal hides it.
internal sealed record AiReasoningCapabilities(IReadOnlyList<string> Levels, string? DefaultLevel, bool HasMetadata)
{
    internal static readonly AiReasoningCapabilities Empty = new([], null, false);
    private static readonly AiReasoningCapabilities Unsupported = new([], null, true);
    private static readonly string[] Known = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    private static bool IsFalse(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out bool supported) && !supported;

    private static string? Level(JsonNode? node)
    {
        if (node is JsonObject obj) node = obj["effort"] ?? obj["value"] ?? obj["level"];
        if (node is not JsonValue value || !value.TryGetValue(out string? text)) return null;
        return Known.FirstOrDefault(level => level.Equals(text?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    internal static AiReasoningCapabilities Read(JsonObject model)
    {
        var levels = new HashSet<string>(StringComparer.Ordinal);
        string? fallback = Level((model["default_parameters"] as JsonObject)?["reasoning_effort"]);
        foreach (var container in new[] { model, model["capabilities"] as JsonObject,
            model["parameters"] as JsonObject, model["supported_parameters"] as JsonObject })
        {
            if (container is null) continue;
            if (IsFalse(container["supports_reasoning"]) || IsFalse(container["supports_reasoning_effort"]) ||
                IsFalse(container["reasoning"]) || IsFalse(container["thinking"])) return Unsupported;

            fallback ??= Level(container["default_reasoning_effort"] ?? container["default_reasoning_level"] ??
                container["defaultReasoningEffort"] ?? container["defaultThinkingLevel"]);

            foreach (var field in new[] { "supported_reasoning_efforts", "supported_reasoning_levels",
                "reasoning_efforts", "reasoning_effort", "reasoning", "supportedReasoningEfforts",
                "supportedThinkingLevels", "thinkingLevel", "effort" })
            {
                var node = container[field];
                if (node is null) continue;
                if (IsFalse(node)) return Unsupported;
                if (node is JsonObject spec)
                {
                    if (IsFalse(spec["supported"])) return Unsupported;
                    fallback ??= Level(spec["default"] ?? spec["default_effort"] ?? spec["default_level"]);
                    // Anthropic model capabilities encode each effort as { supported: bool }.
                    foreach (var level in Known)
                        if (spec[level] is JsonObject flag && flag["supported"] is JsonValue v &&
                            v.TryGetValue(out bool supported) && supported) levels.Add(level);
                    node = spec["enum"] ?? spec["values"] ?? spec["levels"] ?? spec["efforts"] ??
                        spec["supported_efforts"] ?? spec["options"] ?? spec["supported"];
                }
                if (node is not JsonArray list) continue;
                foreach (var choice in list)
                {
                    if (choice is JsonObject detail && IsFalse(detail["supported"])) continue;
                    if (Level(choice) is string level) levels.Add(level);
                }
            }
        }
        if (levels.Count == 0) return fallback is null ? Empty : new([], fallback, false);
        return new(Known.Where(levels.Contains).ToArray(), fallback != null && levels.Contains(fallback) ? fallback : null, true);
    }
}

// Both the settings refresh and the drawer use the existing provider-specific models GET.
// Keep only one short-lived parsed catalog. Neither response bodies nor API keys are retained.
internal sealed class AiModelCatalogClient(Func<LauncherAiSettings, string, CancellationToken, Task<string>> request)
{
    private readonly object _gate = new();
    private readonly record struct Scope(AiCustomProtocol Protocol, string Endpoint, string KeyHash);
    private Scope _scope;
    private long _generation;
    private long _expires;
    private Dictionary<string, AiReasoningCapabilities>? _catalog;

    internal async Task<IReadOnlyList<string>> FetchModelsAsync(LauncherAiSettings settings, string key, CancellationToken ct)
    {
        var models = await LoadAsync(settings, key, refresh: true, ct).ConfigureAwait(false);
        return models.Keys.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<AiReasoningCapabilities> FetchReasoningCapabilitiesAsync(LauncherAiSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (settings.Mode != AiServiceMode.Custom || string.IsNullOrWhiteSpace(settings.CustomModel) ||
            string.IsNullOrWhiteSpace(settings.CustomBaseUrl)) return AiReasoningCapabilities.Empty;
        try
        {
            var catalog = await LoadAsync(settings, settings.GetDecryptedApiKey(), refresh: false, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string model = settings.CustomModel.Trim();
            if (settings.CustomProtocol == AiCustomProtocol.Gemini) model = CleanName(model);
            return catalog.GetValueOrDefault(model, AiReasoningCapabilities.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            // Discovery is optional. Some compatible services provide chat but no models endpoint.
            return AiReasoningCapabilities.Empty;
        }
    }

    private async Task<Dictionary<string, AiReasoningCapabilities>> LoadAsync(
        LauncherAiSettings settings, string key, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = new Scope(settings.CustomProtocol, settings.CustomBaseUrl.Trim().TrimEnd('/'),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        long generation;
        lock (_gate)
        {
            if (!refresh && scope == _scope && _catalog != null && Environment.TickCount64 < _expires)
                return _catalog;
            generation = ++_generation;
        }
        string body = await request(settings, key, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var catalog = new Dictionary<string, AiReasoningCapabilities>(StringComparer.Ordinal);
        if (JsonNode.Parse(body) is JsonObject root)
        {
            var data = root["data"] as JsonArray;
            if ((data ?? root["models"]) is JsonArray items)
            {
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is not JsonObject model || model[data == null ? "name" : "id"] is not JsonValue id ||
                        !id.TryGetValue(out string? name) || string.IsNullOrWhiteSpace(name)) continue;
                    string modelId = data == null ? CleanName(name) : name;
                    catalog.TryAdd(modelId, AiReasoningCapabilities.Read(model));
                }
            }
        }
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (generation == _generation)
            {
                _scope = scope;
                _catalog = catalog;
                _expires = Environment.TickCount64 + 300_000;
            }
        }
        return catalog;
    }

    private static string CleanName(string name) =>
        name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name["models/".Length..] : name;
}
