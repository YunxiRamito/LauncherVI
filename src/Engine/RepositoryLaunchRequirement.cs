using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

// A version check alone cannot establish support for a new launch protocol.
// Unknown declarations remain visible but must never fall through to the default CLI.
internal sealed record RepositoryLaunchRequirement(string Minimum, string Contract, bool Allowed)
{
    internal static readonly Version Current = typeof(RepositoryVersion).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
    internal static readonly RepositoryLaunchRequirement Legacy = new("", "", true);
    private static readonly Version NativeMinimum = new(1, 1, 0, 1);
    private static readonly Version EngineHookMinimum = LauncherEngineHook.MinimumVersion;
    internal bool AllowsLegacyFallback => Allowed && Contract.Length == 0;

    internal static RepositoryLaunchRequirement Read(string repo, JsonObject item, Version? current = null)
    {
        bool hasMinimum = item.TryGetPropertyValue("minLauncherVersion", out var minimum);
        bool hasContract = item.TryGetPropertyValue("launchContract", out var contract);
        if (!hasMinimum && !hasContract) return Legacy;

        static string Value(JsonNode? node) =>
            node is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
        string label = Value(minimum);
        string protocol = Value(contract);
        Version? required = hasMinimum ? Parse(label) : null;
        if (hasMinimum && required is null)
            return new("", protocol, false);
        bool native = LauncherPortRegistry.IsNerrNative(repo, Value(item["name"]));
        bool engineHook = LauncherPortRegistry.IsEngineHook(repo);
        bool supported = !hasContract ? (!native && !engineHook) : protocol switch
        {
            "standard-v1" => !native && !engineHook && HasStandardEntry(item),
            "nerr-native-v1" => native && required >= NativeMinimum && HasStandardEntry(item) && HasNativeCommands(item),
            "enginehook-v1" => engineHook && required >= EngineHookMinimum && HasStandardEntry(item) && HasEngineHookCommands(item),
            _ => false,
        };
        return new(label, protocol, supported && (required is null || (current ?? Current) >= required));
    }

    private static Version? Parse(string value)
    {
        if (value.Length is < 5 or > 23) return null;
        var parts = value.Split('.');
        if (parts.Length is not (3 or 4) || parts.Any(p => p.Length is 0 or > 5 ||
            (p.Length > 1 && p[0] == '0') || !p.All(char.IsAsciiDigit) || !ushort.TryParse(p, out _)))
            return null;
        return Version.Parse(parts.Length == 3 ? value + ".0" : value);
    }

    private static bool Is(JsonNode? node, string expected) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text == expected;

    // A declared v1 entry must match the executable verified at install time.
    private static bool HasStandardEntry(JsonObject item)
    {
        if (item["executable"] is not JsonObject exe || exe["entryPoint"] is not JsonValue entry ||
            !entry.TryGetValue<string>(out var file) || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            file.Length <= 4 || file.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            item["launch"] is not JsonObject launch || !Is(launch["workingDirectory"], "{installDir}") ||
            !Is(launch["executable"], "{installDir}/" + file)) return false;
        if (item["builds"] is JsonArray builds && builds.Any(b => b is not JsonObject build ||
            build["executable"] is not JsonObject asset || !Is(asset["entryPoint"], file))) return false;
        return item["shaderCache"] is not JsonObject cache || cache["precompile"] is null ||
            (cache["precompile"] is JsonObject prepare && Is(prepare["workingDirectory"], "{installDir}"));
    }

    private static bool HasNativeCommands(JsonObject item)
    {
        return item["executable"] is JsonObject exe && Is(exe["entryPoint"], "Nerr.exe") &&
            item["launch"] is JsonObject play && play["arguments"] is JsonArray { Count: 1 } args &&
            Is(args[0], "--play") && item["shaderCache"] is JsonObject cache &&
            Is(cache["defaultPath"], "{cacheDir}/nerr-native") && cache["precompile"] is JsonObject prepare &&
            prepare["arguments"] is JsonArray { Count: 1 } switches && Is(switches[0], "--prepare");
    }

    private static bool HasEngineHookCommands(JsonObject item)
    {
        static bool DeclaresForbiddenDataDir(JsonObject spec) =>
            spec["environment"] is JsonObject env
            && env.Any(pair => string.Equals(pair.Key, LauncherEngineHook.DataDirEnvVar, StringComparison.OrdinalIgnoreCase));

        return item["executable"] is JsonObject exe && Is(exe["entryPoint"], "enginehook.exe")
            && item["launch"] is JsonObject play && play["arguments"] is JsonArray { Count: 2 } args
            && Is(args[0], "play") && Is(args[1], "{gameDir}/game_scarlett_master.exe")
            && !DeclaresForbiddenDataDir(play)
            && item["shaderCache"] is JsonObject cache
            && Is(cache["environmentVariable"], LauncherEngineHook.CacheDirEnvVar)
            && Is(cache["defaultPath"], "{cacheDir}")
            && cache["precompile"] is JsonObject prepare
            && prepare["arguments"] is JsonArray { Count: 2 } switches
            && Is(switches[0], "prewarm") && Is(switches[1], "{gameDir}/game_scarlett_master.exe")
            && !DeclaresForbiddenDataDir(prepare);
    }

    internal string Label(string language)
    {
        if (Allowed) return "";
        string update = language switch
        {
            "en" or "en-US" => "Launcher update required",
            "ja" or "ja-JP" => "ランチャーの更新が必要です",
            "zh-TW" or "zh-Hant" => "需要更新啟動器",
            _ => "需要更新启动器",
        };
        return Minimum.Length > 0 && Parse(Minimum) > Current ? $"{update} · ≥ {Minimum}" : update;
    }
}
