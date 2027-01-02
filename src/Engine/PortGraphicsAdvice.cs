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
        return Map(profile, average, goal, Field("resolution"), Field("consoleProfile"), Field("rayTracing"), Field("upscaler"));
    }

    // Build the preview and the final write set through the same path. Trial
    // policy is supplied by the caller so this model doesn't depend on a UI
    // or on the launch service. Only accepted changes affect dependent fields.
    internal IReadOnlyList<(PortProfileOption Option, string Before, string Proposed)> Changes(
        PortLaunchProfile profile, IReadOnlyDictionary<string, string> stored, PortIniDocument? ini,
        Func<PortProfileOption, string, bool> allowed)
    {
        var draft = profile.AllOptions().DistinctBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(o => o.Key, o => LauncherPortProfiles.ResolveEffectiveValue(profile, o, stored, ini),
                StringComparer.OrdinalIgnoreCase);
        var diff = new List<(PortProfileOption, string, string)>();
        foreach (var (key, proposed) in Values.OrderBy(kv => kv.Key == "upscaler_mode" ? 1 : 0))
        {
            var option = profile.FindOption(key);
            if (option is null || option.Target is not ("env" or "cli" or "ini" or "sidecar-ini") ||
                GameSettingPins.PinnedValue(profile, option, stored) is not null || !allowed(option, proposed) ||
                !LauncherPortProfiles.EvaluateCondition(option.DependsOn, k => draft.GetValueOrDefault(k, ""))) continue;
            if (key == "upscaler_mode" && Values.TryGetValue("upscaler", out var required) &&
                !string.Equals(draft.GetValueOrDefault("upscaler"), required, StringComparison.OrdinalIgnoreCase)) continue;
            string before = draft[key];
            if (LauncherPortProfiles.IsBooleanKind(option.Kind)
                ? LauncherPortProfiles.IsTruthy(before) == LauncherPortProfiles.IsTruthy(proposed)
                : string.Equals(before, proposed, StringComparison.OrdinalIgnoreCase)) continue;
            diff.Add((option, before, proposed));
            draft[key] = proposed;
        }
        return diff;
    }

    internal static PortGraphicsAdvice? Map(PortLaunchProfile profile, double average, int goal,
        string resolution, string console, string rayTracing, string up)
    {
        if (average is not (> 0 and <= 240) || goal is not (30 or 45 or 60)) return null;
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
        string dimensions = resolution switch
        {
            "720p" => "1280x720", "1080p" => "1920x1080", "1440p" => "2560x1440",
            "2160p" or "4k" => "3840x2160", _ => ""
        };
        if (profile.Id == "wingvin")
        {
            Select("display.output", dimensions);
            if (console is "series-s" or "series-x") Select("title.console", console);
            if (rayTracing is "on" or "off") Select("display.ray_tracing", rayTracing);
            // The generic FSR preset does not identify FSR 3 vs 4. Preserve the
            // selected backend and its associated frame generation settings.
            return values.Count == 0 ? null : new(average, goal, values);
        }
        if (!Select("resolution", dimensions))
        {
            Select("internal_resolution", resolution switch
            {
                "1080p" => "1080p", "1440p" => "1440p", "2160p" or "4k" => "2160p", _ => ""
            });
        }
        if (console is "series-s" or "series-x") Select("console", console);
        if (rayTracing is "on" or "off") Toggle("rayTracing", rayTracing == "on");
        if (up == "off")
        {
            if (!Select("upscaler", "off"))
                Select("upscaler", "native");
            Select("fsr", "off");
            Toggle("dlss", false);
        }
        else if (up.Split('-') is ["dlss" or "fsr", "quality" or "balanced" or "performance"] parts)
        {
            bool dlss = parts[0] == "dlss";
            if (Select("upscaler", parts[0]))
            {
                if (!Select("upscaler_mode", parts[1]))
                {
                    Select("render_scale", parts[1] switch
                    {
                        "quality" => "67",
                        "balanced" => "59",
                        "performance" => "50",
                        _ => "",
                    });
                }
            }
            else if (options.ContainsKey("dlss") && Select("fsr", dlss ? "off" : parts[1]))
                Toggle("dlss", dlss);
        }
        return values.Count == 0 ? null : new(average, goal, values);
    }
}
