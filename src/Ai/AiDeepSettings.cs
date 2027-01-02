using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

// Bind a request to one existing profile option. Never accept a path, section, launch flag or
// environment name from the model. Discovery and confirmation use the very same validation.
internal static class AiDeepSettings
{
    internal sealed record Request(string Kind, string Key, string? Value, bool Secondary);
    internal sealed record Change(string Key, string Label, string Section, string Before, string After, bool Remove);
    internal sealed record Result(string? Error = null, object? Data = null, Change? Pending = null, string? Current = null);

    internal static void Advertise(JsonArray tools) => tools.Add(new JsonObject
    {
        ["name"] = "configure_game_option",
        ["description"] = "Selected installed port only. Omit value to discover supported graphics keys / choices. fps_display means in-game overlay (on/off), not FPS cap or home estimate. For keybind use exact action from get_key_bindings and a single key. One confirmed change per turn. No retries after refusal.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("kind"),
            ["properties"] = new JsonObject
            {
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("keybind", "fps_display", "graphics") },
                ["key"] = new JsonObject { ["type"] = "string", ["maxLength"] = 80 },
                ["value"] = new JsonObject { ["type"] = "string", ["maxLength"] = 48 },
                ["slot"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("primary", "secondary") }
            }
        }
    });

    internal static Request? Parse(JsonObject args)
    {
        if (args.Any(p => p.Key is not ("kind" or "key" or "value" or "slot") ||
            p.Value is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s) ||
            s.Length > (p.Key == "key" ? 80 : 48) || s.Any(char.IsControl))) return null;
        var kind = args["kind"]?.ToString();
        var key = args["key"]?.ToString().Trim() ?? "";
        var slot = args["slot"]?.ToString();
        var value = args["value"]?.ToString().Trim();
        if (kind is not ("keybind" or "fps_display" or "graphics") ||
            slot != null && (kind != "keybind" || slot is not ("primary" or "secondary")) ||
            kind != "fps_display" && key.Length == 0 && value != null) return null;
        return new(kind, key, value, slot == "secondary");
    }

    private static bool Supported(string profileId, PortProfileOption o, bool overlay)
    {
        if (o.Kind is not ("select" or "toggle") || o.DependsOn != null || o.SpecialRule.Length != 0) return false;
        if (Same(profileId, "wingvin"))
            return !overlay && o.Kind == "select" && o.Target == "cli" && o.DefaultValue == "inherit" &&
                o.CliArgs is ["--set", var assignment] && assignment == o.Key + "={value}" &&
                o.Key is "display.fullscreen" or "display.output" or "display.vsync" or "display.hdr" or
                    "display.upscaler" or "display.frame_generation" or "display.texture_detail" or "display.ray_tracing";
        if (Same(profileId, "coroq"))
            return !overlay && o.Target == "env" && (o.Key, o.TargetKey) is
                ("upscaler", "COROQ_UPSCALER") or ("upscaler_mode", "COROQ_UPSCALER_SCALE") or
                ("frame_rate", "COROQ_FRAME_RATE") or ("texture_detail", "COROQ_TEXTURE_DETAIL") or
                ("reflex", "COROQ_REFLEX") or ("ray_reconstruction", "COROQ_DLSS_RR");
        if (overlay) return o.Target == "env" && (o.Key, o.TargetKey) is
            ("perfOverlay" or "extra_perf_overlay", "LARP_PERF_OVERLAY") or ("fpsLine", "LEONIDA_FPS_LINE");
        if (o.Target == "ini") return o.Kind == "select" && o.TargetKey == o.Key &&
            ((o.Section == "picture" || o.Section == "hdr" && o.Key == "hdr") && o.Key is
                "hdr" or "resolution" or "display_mode" or "frame_rate" or "texture_detail" or "motion_blur" or
                "upscaler" or "upscaler_mode" or "frame_generation" or "scaling_mode" or "taa" or "reflex" or
                "depth_of_field" or "ray_reconstruction"
            || o.Section == "" && o.Key is
                "internal_resolution" or "upscaler" or "render_scale" or "fsr4_model" or "texture_detail" or
                "present" or "fps_cap" or "anti_lag");
        return o.Target == "env" && (o.Key, o.TargetKey) is
            ("resolution", "LARP_RESOLUTION") or ("output", "LEONIDA_OUTPUT" or "VICTORY_OUTPUT") or
            ("vsync", "LARP_VSYNC") or ("hdr", "VICTORY_HDR10") or ("fpsCap", "LEONIDA_FPS_CAP") or
            ("borderless", "VICTORY_BORDERLESS") or ("fullscreen", "LEONIDA_FULLSCREEN") or
            ("ultrawide", "VICTORY_ULTRAWIDE" or "LARP_ULTRAWIDE") or ("dlss", "VICTORY_DLSS") or
            ("fsr", "VICTORY_FSR_4K") or ("performanceMode", "VICTORY_PERFORMANCE_MODE");
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static bool Safe(string s) => s.Length is > 0 and <= 48 &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ' or '.');
    private static string[] Values(PortProfileOption o) => o.Kind == "toggle" ? ["true", "false"] :
        o.Choices.Select(c => c.Value).Where(Safe).Take(24).ToArray();

    internal static PortProfileOption[] Options(PortLaunchProfile profile, Request request) =>
        profile.AllOptions().Where(o => Supported(profile.Id, o, request.Kind == "fps_display") &&
            (request.Key.Length == 0 || Same(o.Key, request.Key))).ToArray();

    internal static Result Graphics(Request request, PortLaunchProfile profile, PortProfileOption[] options,
        IReadOnlyDictionary<string, string> stored, PortIniDocument? ini, string locale)
    {
        if (options.Length == 0) return new(request.Kind == "fps_display" ? "no_fps_display" : "unsupported_option");
        if (request.Value == null && request.Key.Length == 0 && request.Kind == "graphics")
            return new(Data: new { choices = options.DistinctBy(o => o.Key).ToDictionary(o => o.Key, Values) });
        if (options.Length != 1) return new("ambiguous_option");
        var option = options[0];
        var values = Values(option);
        var current = LauncherPortProfiles.ResolveEffectiveValue(profile, option, stored, ini);
        if (option.Kind == "toggle") current = LauncherPortProfiles.IsTruthy(current) ? "true" : "false";
        if (!values.Contains(current, StringComparer.OrdinalIgnoreCase) && !(current == "" && option.DefaultValue == ""))
            return new("unknown_existing_value");
        var info = new { key = option.Key, current, values };
        if (request.Value == null) return new(Data: info, Current: current);
        var desired = request.Value.ToLowerInvariant();
        if (option.Kind == "toggle")
            desired = desired switch { "1" or "on" => "true", "0" or "off" => "false", _ => desired };
        if (option.Key == "extra_perf_overlay")
            desired = desired switch { "true" or "on" => "1", "false" or "off" => "0", _ => desired };
        string? value = values.FirstOrDefault(v => Same(v, desired));
        if (value == null) return new("invalid_choice", info);
        if (Same(current, value)) return new(Data: new { status = "unchanged", option.Key, current });
        var elide = option.Target == "env" || profile.Storage.SettingsIni?.ElideDefault == true ||
            Same(profile.Id, "wingvin") && option.Target == "cli";
        return new(Pending: new(option.Key, option.Label(locale), option.Section, current, value,
            elide && Same(value, option.DefaultValue)));
    }

    private static readonly string[] KeyNames = Enumerable.Range(1, 254)
        .Select(vk => LauncherControlsIni.TokenFromVirtualKey(vk)!)
        .Where(s => !s.StartsWith("0x", StringComparison.Ordinal)).ToArray();

    private static string? Canonical(string key)
    {
        var named = KeyNames.FirstOrDefault(name => Same(name, key));
        if (named != null) return named;
        // Arrow keys take precedence over the mouse-button aliases "left"/"right".
        return LauncherControlsIni.TokenFromMouseButton(key.Replace("_", "")) ?? key.ToLowerInvariant() switch
        {
            "ctrl" or "control" => "Ctrl", "alt" => "Alt", "shift" => "Shift",
            "escape" => "Esc", "return" => "Enter", "spacebar" => "Space", _ => null
        };
    }

    private static bool Overlaps(string token, string desired)
    {
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && token.Length == 4 &&
            byte.TryParse(token.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out byte vk))
            token = vk switch { 1 => "Mouse1", 2 => "Mouse2", 4 => "Mouse3", 5 => "Mouse4", 6 => "Mouse5",
                16 => "Shift", 17 => "Ctrl", 18 => "Alt", _ => LauncherControlsIni.TokenFromVirtualKey(vk) ?? token };
        var existing = Canonical(token) ?? token;
        return Same(existing, desired) || new[] { "Ctrl", "Alt", "Shift" }.Any(mod =>
            existing == mod && desired.EndsWith(mod, StringComparison.Ordinal) ||
            desired == mod && existing.EndsWith(mod, StringComparison.Ordinal));
    }

    internal static Result Binding(Request request, PortLaunchProfile profile, PortIniDocument ini, string locale)
    {
        if (profile.KeybindSchema is not { } schema || profile.Storage.ControlsIni is not { } spec)
            return new("no_keybind_schema");
        var actions = schema.Groups.SelectMany(g => g.Actions).ToArray();
        var matches = actions.Where(a => Same(a.Key, request.Key) || a.Labels.Values.Any(l => Same(l, request.Key))).ToArray();
        if (matches.Length != 1 || !Safe(matches[0].Key)) return new("use_exact_action_from_get_key_bindings");
        var target = matches[0];
        string Section(PortKeybindAction a) => a.Section.Length > 0 ? a.Section : spec.KeysSection;
        string[] Tokens(PortKeybindAction a)
        {
            var defaults = schema.DualSlot && a.DefaultSecondary.Length > 0
                ? $"{a.DefaultBinding}, {a.DefaultSecondary}" : a.DefaultBinding;
            return (ini.Get(Section(a), a.Key) ?? defaults).Split(',', StringSplitOptions.TrimEntries)
                .Select(LauncherControlsIni.NormalizeToken).ToArray();
        }
        string section = Section(target);
        var tokens = Tokens(target);
        if (section.Length > 0 && !Safe(section) || tokens.Length > 8 ||
            tokens.Any(t => t.Length > 0 && !Safe(t))) return new("unknown_existing_value");
        if (request.Secondary && (!schema.DualSlot || tokens[0].Length == 0)) return new("secondary_unavailable");
        var before = string.Join(", ", tokens);
        if (request.Value == null) return new(Data: new { key = target.Key, current = before, dualSlot = schema.DualSlot }, Current: before);
        if (Canonical(request.Value) is not { } desired || desired is "Esc" or "Backspace" or "Delete")
            return new("invalid_binding");
        int slot = request.Secondary ? 1 : 0;
        if (Same(tokens.ElementAtOrDefault(slot) ?? "", desired)) return new(Data: new { status = "unchanged", key = target.Key });
        // Even a single-slot profile can store comma-separated alternate bindings. Preserve them.
        if (tokens.Where((_, index) => index != slot).Any(t => Overlaps(t, desired))) return new("binding_conflict");
        foreach (var other in actions.Where(a => a != target))
            if (Same(Section(other), section) && Same(other.Key, target.Key) || Tokens(other).Any(t => Overlaps(t, desired)))
                return new("binding_conflict", new { action = other.Label(locale) });
        if (ini.GetSection(section).Any(pair => !Same(pair.Key, target.Key) &&
            pair.Value.Split(',', StringSplitOptions.TrimEntries).Any(t => Overlaps(t, desired)))) return new("binding_conflict");
        if (slot == tokens.Length) tokens = [.. tokens, desired];
        else tokens[slot] = desired;
        return new(Pending: new(target.Key, target.Label(locale), section, before, string.Join(", ", tokens), false));
    }
}
