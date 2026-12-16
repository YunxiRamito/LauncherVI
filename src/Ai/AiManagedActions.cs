using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// GUI-only tools. A request carries identifiers, never a model-provided filesystem path.
internal sealed record AiManagedAction(string Id, bool? Enabled = null, string? Repo = null, string? Version = null, bool IsRollback = false, bool IsShaderCleanup = false, bool IsExtraInstall = false)
{
    internal const string InstallExtra = "install_extra";
    internal bool IsRestore => !IsRollback && !IsShaderCleanup && !IsExtraInstall && Enabled is null;
    internal static bool IsKnown(string name) => name is "restore_save_backup" or "set_mod_enabled" or "restore_settings_backup" or InstallExtra;

    internal static bool Allowed(LauncherAiSettings settings) =>
        settings.AllowLauncherTools && settings.FileAccessMode != McpFileAccessMode.ReadOnly;

    internal static bool ExtraAllowed(LauncherAiSettings settings) =>
        settings.Mode == AiServiceMode.Official && settings.AllowExtraInstall && Allowed(settings);

    internal static AiManagedAction? Extra(string? repo, string? build, string? extraId)
    {
        if (repo is null || repo.Any(char.IsControl) || !LauncherProtocol.IsSafeRepoId(repo) ||
            build is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(build[0]) ||
            build.EndsWith('.') || build.Contains("..", StringComparison.Ordinal) ||
            build.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '+')) ||
            extraId != "mingw-runtime") return null;
        return new(extraId, Repo: repo, Version: build, IsExtraInstall: true);
    }

    internal static string ExtraOutcome(string? outcome) => outcome switch
    {
        "completed" or "unchanged" or "cancelled" or "busy" or "target_changed" or "game_running" or
            "invalid_extra" or "install_failed" or "gui_unavailable" => outcome,
        _ => "operation_failed"
    };

    internal JsonObject ExtraDefinition()
    {
        static JsonObject Only(string value) => new() { ["type"] = "string", ["enum"] = new JsonArray(value) };
        return new JsonObject
        {
            ["name"] = InstallExtra,
            ["description"] = "Request a local MinGW runtime repair for the selected build only. Use only for missing or damaged runtime files. Requires separate native user confirmation. Never retry in the same turn, including after a refusal.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["required"] = new JsonArray("repo", "build", "extraId"),
                ["properties"] = new JsonObject { ["repo"] = Only(Repo!), ["build"] = Only(Version!), ["extraId"] = Only(Id) }
            }
        };
    }

    internal static void AdvertiseOldShaders(JsonArray tools, bool writable)
    {
        var fields = new JsonObject { ["repoId"] = Type("string"), ["version"] = Type("string") };
        if (writable) fields["previewId"] = Type("string");
        tools.Add(Tool("manage_old_shader_cache",
            "List old shader caches of the selected repository. Specify a version to preview only that version. Never use manage_shader_cache to clean an old version. " +
            (writable ? "Pass the exact repoId, version and previewId together to request native confirmation. Never retry a refusal." :
                "Read-only. Deletion is unavailable."), fields, new JsonArray("repoId")));
    }

    internal static void AdvertiseLocalMods(JsonArray tools)
    {
        tools.Add(Tool("scan_local_mods",
            "Preview a local Mod folder or .dll/.zip after native consent. Omit path to let the user pick a folder. Defaults to the selected deployed repo. Report conflicts and skipped items. Layout checks do not establish runtime compatibility or trust.",
            new JsonObject { ["path"] = Type("string"), ["targetRepo"] = Type("string"), ["targetVersion"] = Type("string") },
            new JsonArray()));
        tools.Add(Tool("import_local_mods",
            "Import selected ready items from the latest scan_local_mods preview. No overwrite. Requires game closed and native confirmation. Never retry a refusal. For saves use scan_saves_directory and import_saves_from_directory separately.",
            new JsonObject { ["scanId"] = Type("string"), ["itemIds"] = new JsonObject {
                ["type"] = "array", ["items"] = Type("string"), ["minItems"] = 1, ["maxItems"] = 16, ["uniqueItems"] = true } },
            new JsonArray("scanId", "itemIds")));
    }

    private static JsonObject Type(string type) => new() { ["type"] = type };
    private static JsonObject Tool(string name, string description, JsonObject properties, JsonArray required) => new()
    {
        ["name"] = name, ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false
        }
    };

    internal static void Advertise(JsonArray tools)
    {
        tools.Add(Tool("restore_save_backup",
            "Restore an existing saves.backups[].name from list_saves_and_mods into active saves after native confirmation and safety backup. Never pass a path. Game must be closed. Do not retry a declined operation.",
            new JsonObject { ["backupName"] = Type("string") }, new JsonArray("backupName")));
        tools.Add(Tool("set_mod_enabled",
            "Enable or disable an installed managed mod after native confirmation. Use workshopItems[].id from list_saves_and_mods, adding targetRepo and targetVersion to disambiguate. Game must be closed. Do not retry a declined operation.",
            new JsonObject { ["modId"] = Type("string"), ["enabled"] = Type("boolean"),
                ["targetRepo"] = Type("string"), ["targetVersion"] = Type("string") }, new JsonArray("modId", "enabled")));
        tools.Add(Tool("restore_settings_backup",
            "Restore only changed safe global graphics or appearance fields from one local rolling backup after confirmation. First list_settings_backups. Never restores accounts, commands, plugins, install data, paths or network settings.",
            new JsonObject { ["scope"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("settings", "appearance") } },
            new JsonArray("scope")));
    }

    internal static AiManagedAction? Parse(string name, JsonObject args)
    {
        string? Field(string key) => args[key] is JsonValue node && node.TryGetValue<string>(out var value)
            && !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && !value.Any(char.IsControl) ? value : null;
        if (name == InstallExtra)
            return args.Count == 3 ? Extra(Field("repo"), Field("build"), Field("extraId")) : null;
        if (name == "manage_shader_cache" && args.Count == 3 && Field("action") == "clear_repo" &&
            args["dryRun"] is JsonValue dry && dry.TryGetValue<bool>(out var preview) && !preview &&
            Field("repoId") is { } repo && LauncherProtocol.IsSafeRepoId(repo))
            return new("clear_repo", Repo: repo.ToLowerInvariant(), IsShaderCleanup: true);
        if (name == "restore_settings_backup" && args.Count == 1 && Field("scope") is { } scope && scope is "settings" or "appearance")
            return new(scope, IsRollback: true);
        if (name == "restore_save_backup" && args.Count == 1 && Field("backupName") is { } file &&
            file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && file.IndexOfAny(['/', '\\', ':']) < 0 &&
            file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            return new(file);
        if (name != "set_mod_enabled" || args.Any(k => k.Key is not ("modId" or "enabled" or "targetRepo" or "targetVersion"))
            || Field("modId") is not { } id || args["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out bool enabled)
            || args.ContainsKey("targetRepo") && Field("targetRepo") is null
            || args.ContainsKey("targetVersion") && Field("targetVersion") is null)
            return null;
        return new(id, enabled, Field("targetRepo"), Field("targetVersion"));
    }

    internal bool Matches(string kind, string id, string repo, string version) =>
        Enabled is not null && string.Equals(kind, "mod", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(id, Id, StringComparison.OrdinalIgnoreCase) &&
        (Repo is null || string.Equals(repo, Repo, StringComparison.OrdinalIgnoreCase)) &&
        (Version is null || string.Equals(version, Version, StringComparison.OrdinalIgnoreCase));
}
