using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// One in-memory receipt per conversation. No paths, raw snapshots or model-supplied
// replacement values survive the call. A rolling backup alone is never proof of ownership.
internal sealed class AiSettingsUndo
{
    internal sealed record Pending(string Session, bool Appearance, JsonObject? Requested, string? Original, long Generation);
    internal sealed record Plan(string Session, bool Appearance, string Repo, bool PerRepo,
        JsonObject Previous, JsonObject Applied, string Original, string Current)
    {
        internal bool Matches(JsonObject live) => Fingerprint(live) == Current;

        internal JsonObject? Restore(JsonObject live)
        {
            if (!Matches(live)) return null;
            var result = (JsonObject)live.DeepClone();
            var target = Target(result, Appearance, Repo, PerRepo);
            var profile = Appearance || Repo.Length == 0 ? null : ByRepo(result["ui"]?["launchProfiles"], Repo);
            foreach (var (key, value) in Previous)
            {
                target[key] = value!.DeepClone();
                if (profile is null) continue;
                // Mirror only the corresponding fields written by SyncParamsToLaunchProfile.
                // A divergent old profile value fails the final whole-document check.
                foreach (var pair in profile.ToArray())
                {
                    string field = pair.Key.ToLowerInvariant() switch
                    {
                        "resolution" => "res", "fsrquality" => "dlss", _ => pair.Key
                    };
                    if (field.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                        pair.Value?.GetValue<string>() == Applied[key]!.ToString())
                        profile[pair.Key] = value.ToString();
                }
            }
            return Fingerprint(result) == Original ? result : null;
        }
    }

    private Plan? _last;
    private readonly object _gate = new();
    private long _generation;
    internal Func<bool, bool, JsonObject>? Read { get; set; }
    internal Func<Plan, CancellationToken, Task<string>>? Confirm { get; set; }
    internal void Clear()
    {
        lock (_gate)
        {
            _generation++;
            Volatile.Write(ref _last, null);
        }
    }
    internal bool Available(string session) => Confirm is not null && Volatile.Read(ref _last)?.Session == session;
    internal Plan? CurrentPlan(string session)
    {
        var plan = Volatile.Read(ref _last);
        return plan is not null && plan.Session == session ? plan : null;
    }
    internal void ClearIfCurrent(Plan plan) => Interlocked.CompareExchange(ref _last, null, plan);
    internal bool IsCurrent(Plan plan) => ReferenceEquals(Volatile.Read(ref _last), plan);
    internal static string Fingerprint(JsonObject data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    internal static JsonObject Definition() => new()
    {
        ["name"] = "undo_ai_settings",
        ["description"] = "Undo the last verified graphics or appearance edit in this conversation after native confirmation. Never retry or substitute a backup after cancellation or a conflict.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false
        }
    };

    internal Pending? Begin(string session, string tool, JsonObject args)
    {
        if (tool is not ("update_repo_config" or "update_settings") || Read is not { } read) return null;
        bool appearance = tool == "update_settings";
        long generation;
        lock (_gate) generation = ++_generation;
        var skipped = new Pending(session, appearance, null, null, generation);
        try
        {
            if (args[appearance ? "appearance" : "launchParams"] is not JsonObject fields || fields.Count == 0 ||
                args.Any(p => appearance ? p.Key != "appearance" : p.Key is not ("repoId" or "launchParams"))) return skipped;
            var requested = new JsonObject();
            foreach (var (name, value) in fields)
            {
                string key = name switch { "vsync" => "vSync", "backdrop" => "material", _ => name };
                bool safe = appearance ? key is "theme" or "windowStyle" or "material" or "motionEffects"
                    : key is "fps" or "res" or "dlss" or "rayTracing" or "textureQuality" or "vSync";
                if (!safe || value is not JsonValue || value.ToString().Length > 32 || requested.ContainsKey(key))
                    return skipped;
                requested[key] = value.DeepClone();
            }
            return new(session, appearance, requested, Fingerprint(read(appearance, false)), generation);
        }
        catch (Exception) { return skipped; } // Recording must never prevent the original tool from running.
    }

    private static JsonObject? ByRepo(JsonNode? map, string repo) =>
        (map as JsonObject)?.SingleOrDefault(p => p.Key.Equals(repo, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;

    private static JsonObject Target(JsonObject root, bool appearance, string repo, bool perRepo) =>
        appearance ? root : (perRepo ? ByRepo(root["repoParams"], repo) : root["params"] as JsonObject)
            ?? throw new InvalidDataException();

    internal void Complete(Pending? pending, bool success, JsonObject? receipt)
    {
        if (pending is null || !success) return;
        lock (_gate)
        {
            if (pending.Generation != _generation) return;
            // A subsequent unsupported write must not leave an older edit selectable.
            Volatile.Write(ref _last, null);
        }
        try
        {
            if (pending is not { Requested: { } requested, Original: { } original } || Read is not { } read ||
                receipt?["persistedVerified"]?.GetValue<bool>() != true) return;
            bool appearance = pending.Appearance;
            string repo = appearance ? "" : receipt["targetRepoId"]!.GetValue<string>();
            bool perRepo = !appearance && receipt["usingRepoOverride"]!.GetValue<bool>();
            if (repo.Length > 0 && (!LauncherProtocol.IsSafeRepoId(repo) || repo.Any(char.IsControl))) return;
            var backup = read(appearance, true);
            if (Fingerprint(backup) != original) return;
            var live = read(appearance, false);
            JsonObject View(JsonObject root) => appearance ? root
                : new JsonObject { ["params"] = Target(root, false, repo, perRepo).DeepClone() };
            string scope = appearance ? "appearance" : "settings";
            var before = View(backup);
            var after = View(live);
            // Validate both sides with the existing settings backup allowlist.
            var previous = new AiSettingsBackup(scope, after, before).Changes;
            var applied = new AiSettingsBackup(scope, before, after).Changes;
            if (previous.Count == 0 || previous.Count != applied.Count || previous.Any(p =>
                requested[p.Key] is not { } expected || applied[p.Key] is not { } actual ||
                !actual.ToString().Equals(expected.ToString().Trim(),
                    appearance ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) return;
            var plan = new Plan(pending.Session, appearance, repo, perRepo, previous, applied, original, Fingerprint(live));
            if (plan.Restore(live) is null) return;
            lock (_gate)
                if (pending.Generation == _generation) Volatile.Write(ref _last, plan);
        }
        catch (Exception) { /* Missing backup, malformed or changing file: no receipt. */ }
    }

    internal async Task<(bool Ok, string ResultJson, string Summary)> ExecuteAsync(
        string session, JsonObject args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (args.Count != 0 || Volatile.Read(ref _last) is not { } plan || session != plan.Session || Confirm is not { } confirm)
            return (false, """{"ok":false,"error":"undo_unavailable"}""", "没有可撤销的设置修改");
        string status = await confirm(plan, ct).ConfigureAwait(false);
        if (status is "completed" or "target_changed") Interlocked.CompareExchange(ref _last, null, plan);
        bool ok = status == "completed";
        var response = new JsonObject { ["ok"] = ok, [ok ? "status" : "error"] = status };
        return (ok, response.ToJsonString(), status switch
        {
            "completed" => "已撤销设置修改", "cancelled" => "已取消", "game_running" => "请先关闭游戏",
            "target_changed" => "设置已变化，未撤销", _ => "未能确认撤销结果"
        });
    }
}
