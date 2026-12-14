using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal static class AiReasoningPolicy
{
    internal const string Official = "low";

    private static bool IsDeepSeek(string model) => model.Contains("deepseek", StringComparison.OrdinalIgnoreCase);

    // Only offer an override when the selected protocol can encode it. Without a
    // published list, keep an optional manual override and default to omission.
    internal static string[] Choices(AiCustomProtocol protocol, string model, IReadOnlyList<string>? advertised)
    {
        string[] supported = protocol switch
        {
            AiCustomProtocol.Gemini when model.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase) =>
                model.Contains("2.5-pro", StringComparison.OrdinalIgnoreCase) ? ["low", "medium", "high"] : ["none", "low", "medium", "high"],
            AiCustomProtocol.Gemini when model.Contains("3-pro", StringComparison.OrdinalIgnoreCase) => ["low", "high"],
            AiCustomProtocol.Gemini => ["minimal", "low", "medium", "high"],
            _ when IsDeepSeek(model) => ["none", "low", "high", "max"],
            AiCustomProtocol.Anthropic => ["low", "medium", "high", "xhigh", "max"],
            _ => ["none", "minimal", "low", "medium", "high", "xhigh", "max"]
        };
        if (advertised is not null) return supported.Where(advertised.Contains).ToArray();
        if (protocol == AiCustomProtocol.OpenAi && !IsDeepSeek(model)) return supported[..^1];
        return supported;
    }

    internal static void ApplyCustom(JsonObject payload, AiCustomProtocol protocol, string model, string? effort)
    {
        if (effort is null || !Choices(protocol, model, [effort]).Contains(effort)) return;
        if (protocol == AiCustomProtocol.Gemini)
        {
            var config = new JsonObject();
            if (model.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase))
                config["thinkingBudget"] = effort switch { "none" => 0, "low" => 1024, "medium" => 4096, _ => 8192 };
            else
                config["thinkingLevel"] = effort.ToUpperInvariant();
            payload["generationConfig"] = new JsonObject { ["thinkingConfig"] = config };
            return;
        }
        if (IsDeepSeek(model))
        {
            payload["thinking"] = new JsonObject { ["type"] = effort == "none" ? "disabled" : "enabled" };
            if (effort == "none") return;
        }
        if (protocol == AiCustomProtocol.Anthropic)
            payload["output_config"] = new JsonObject { ["effort"] = effort };
        else
            payload["reasoning_effort"] = effort;
    }
}
