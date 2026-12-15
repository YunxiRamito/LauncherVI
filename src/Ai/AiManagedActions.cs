using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// GUI-only tools. A request carries identifiers, never a model-provided filesystem path.
internal sealed record AiManagedAction(string Id, bool? Enabled = null, string? Repo = null, string? Version = null, bool IsRollback = false, bool IsShaderCleanup = false)
{
    internal bool IsRestore => !IsRollback && !IsShaderCleanup && Enabled is null;
    internal static bool IsKnown(string name) => name is "restore_save_backup" or "set_mod_enabled" or "restore_settings_backup";

    internal static bool Allowed(LauncherAiSettings settings) =>
        settings.AllowLauncherTools && settings.FileAccessMode != McpFileAccessMode.ReadOnly;

    internal static void Advertise(JsonArray tools)
    {
        static JsonObject Type(string type) => new() { ["type"] = type };
        static JsonObject Tool(string name, string description, JsonObject properties, JsonArray required) => new()
        {
            ["name"] = name, ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false
            }
        };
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
