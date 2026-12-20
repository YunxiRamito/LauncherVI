using System.Text.Json;

namespace LauncherVI.Engine;

internal sealed record PortGraphicsAdvice(double Fps, int Target, IReadOnlyDictionary<string, string> Values)
{
    // Site data describes a preset. Only translate known graphics values to options
    // that exist in the locally resolved profile, never arbitrary remote settings.
    internal static PortGraphicsAdvice? Parse(byte[] payload, PortLaunchProfile profile)
    {
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("estimate", out var estimate) || estimate.ValueKind != JsonValueKind.Object ||
            !estimate.TryGetProperty("recommendation", out var rec) || rec.ValueKind != JsonValueKind.Object ||
            !rec.TryGetProperty("avgFps", out var fps) || fps.ValueKind != JsonValueKind.Number ||
            !fps.TryGetDouble(out double average) || average is <= 0 or > 240 ||
            !rec.TryGetProperty("targetFps", out var target) || target.ValueKind != JsonValueKind.Number ||
            !target.TryGetInt32(out int goal) || goal is not (30 or 45 or 60)) return null;
        string Field(string name) => rec.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? "" : "";
        var options = profile.AllOptions().DistinctBy(o => o.Key).ToDictionary(o => o.Key);
        Dictionary<string, string> values = new();
        bool Select(string key, string value)
        {
            if (value.Length == 0 || !options.TryGetValue(key, out var option) || option.Kind != "select" ||
                !option.Choices.Any(c => c.Value == value)) return false;
            values[key] = value;
            return true;
        }
        void Toggle(string key, bool on)
        {
            if (options.TryGetValue(key, out var option) && LauncherPortProfiles.IsBooleanKind(option.Kind))
                values[key] = option.DefaultValue switch
                {
                    "1" or "0" => on ? "1" : "0",
                    "on" or "off" => on ? "on" : "off",
                    _ => on ? "true" : "false"
                };
        }
        Select("resolution", Field("resolution") switch
        {
            "720p" => "1280x720", "1080p" => "1920x1080", "1440p" => "2560x1440",
            "2160p" or "4k" => "3840x2160", _ => ""
        });
        if (Field("consoleProfile") is "series-s" or "series-x") Select("console", Field("consoleProfile"));
        if (Field("rayTracing") is "on" or "off") Toggle("rayTracing", Field("rayTracing") == "on");
        string up = Field("upscaler");
        if (up == "off")
        {
            Select("upscaler", "off");
            Select("fsr", "off");
            Toggle("dlss", false);
        }
        else if (up.Split('-') is ["dlss" or "fsr", "quality" or "balanced" or "performance"] parts)
        {
            bool dlss = parts[0] == "dlss";
            if (Select("upscaler", parts[0]))
                Select("upscaler_mode", parts[1]);
            else if (options.ContainsKey("dlss") && Select("fsr", dlss ? "off" : parts[1]))
                Toggle("dlss", dlss);
        }
        return values.Count == 0 ? null : new(average, goal, values);
    }
}
