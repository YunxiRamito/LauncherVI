using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

internal static partial class LauncherSettingsStore
{
    private const string SnapshotFile = "settings.before-v2.json";
    private static string UpgradeFile => Path.Combine(LauncherPaths.DataDir, SnapshotFile);
    private static readonly JsonNodeOptions IgnoreCase = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] GraphicsKeys =
    [
        "res", "dlss", "framegen", "fgType", "fps", "rayTracing", "textureQuality",
        "vSync", "seriesS", "overrideGameSettings", "framegenReady"
    ];

    // Called with both settings locks held, before the first whole-document replacement.
    // Never snapshot the raw settings file. Arguments, environment, profiles, remote URLs,
    // account data, consent, pending save operations and unknown properties remain private.
    static partial void ProtectUpgrade(string previous)
    {
        try { CreateUpgradeSnapshot(previous); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // JsonObject materializes nested keys lazily, so duplicate keys can
            // surface while projecting or verifying, after a successful parse.
            throw new JsonException("Invalid upgrade settings.", error);
        }
    }

    private static void CreateUpgradeSnapshot(string previous)
    {
        var root = ParseObject(previous);
        if (root["launcherGeneration"] is JsonValue generation && generation.TryGetValue<int>(out int v) &&
            v >= LauncherSettings.CurrentGeneration)
            return; // Reset() may have provided a fresh model for a current document.
        if (File.Exists(UpgradeFile))
        {
            ReadSnapshot(); // Do not replace an earlier restore point, even after an interrupted write.
            return;
        }

        var safe = Project(root);
        var envelope = new JsonObject { ["format"] = 1, ["digest"] = Digest(safe), ["settings"] = safe };
        string temporary = UpgradeFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, envelope, Json);
                output.Flush(flushToDisk: true);
            }
            if (!JsonNode.DeepEquals(ReadSnapshot(temporary), safe))
                throw new IOException("Upgrade snapshot verification failed.");
            File.Move(temporary, UpgradeFile, overwrite: false);
            LauncherLog.Write("settings", "已创建 2.0 升级前设置恢复点。");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static JsonObject ParseObject(string json) =>
        JsonNode.Parse(json, IgnoreCase, new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
        ?? throw new JsonException();

    private static string Digest(JsonObject data) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToJsonString())));

    private static JsonObject ReadSnapshot(string? path = null)
    {
        path ??= UpgradeFile;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected settings link.");
        var doc = ParseObject(File.ReadAllText(path));
        if (doc["format"] is not JsonValue format || !format.TryGetValue<int>(out int v) || v != 1 ||
            doc["settings"] is not JsonObject data || doc["digest"] is not JsonValue digest ||
            !digest.TryGetValue<string>(out var expected) || expected != Digest(data) ||
            !JsonNode.DeepEquals(Project(data), data))
            throw new JsonException("Invalid upgrade settings.");
        _ = data.Deserialize<LauncherSettings>(Json) ?? throw new JsonException();
        return data;
    }

    private static JsonObject SelectValues(JsonObject source, params string[] keys)
    {
        var result = new JsonObject();
        foreach (string key in keys)
            if (source[key] is JsonValue value) result[key] = value.DeepClone();
        return result;
    }

    private static JsonObject Project(JsonObject source)
    {
        var data = SelectValues(source, "gameDir", "gameExe", "deployRoot", "shaderRoot");
        if (source["ui"] is JsonObject ui)
            data["ui"] = SelectValues(ui, "selectedRepo", "selectedVersion", "language", "scale", "logMode");
        if (source["params"] is JsonObject graphics)
            data["params"] = SelectValues(graphics, GraphicsKeys);
        if (source["precompile"] is JsonObject precompile)
            data["precompile"] = SelectValues(precompile, "onLaunch", "cacheMode", "jobs", "mode");
        if (source["notifications"] is JsonObject notifications)
            data["notifications"] = SelectValues(notifications, "volume");
        foreach (string field in new[] { "installed", "repoParams" })
        {
            if (source[field] is not JsonObject map) continue;
            var entries = new JsonObject(IgnoreCase);
            foreach (var (key, node) in map)
            {
                if (node is not JsonObject item) continue;
                entries[key] = field == "repoParams" ? SelectValues(item, GraphicsKeys) :
                    SelectValues(item, "repo", "version", "portDir", "exe", "sizeBytes", "deployedAt", "adapterId", "source");
            }
            data[field] = entries;
        }
        return data;
    }

    // Preview contains no callback. Never hold the settings mutex while waiting for a human.
    internal sealed record UpgradePreview(string? Revision, string SnapshotDigest, string? Language);

    internal static UpgradePreview PreviewUpgradeRestore()
    {
        var snapshot = ReadSnapshot();
        string? revision = ReadRevision();
        if (revision is not null)
        {
            var current = JsonSerializer.Deserialize<LauncherSettings>(revision, Json) ?? throw new JsonException();
            if (current.LauncherGeneration > LauncherSettings.CurrentGeneration)
                throw new JsonException("Settings were written by a newer launcher.");
        }
        return new(revision, Digest(snapshot), snapshot["ui"]?["language"]?.GetValue<string>());
    }

    internal static bool RestoreUpgrade(UpgradePreview preview, Func<InstalledPort, bool> stillInstalled)
    {
        return TryReplaceSettings(() =>
        {
            var snapshot = ReadSnapshot();
            if (preview.SnapshotDigest != Digest(snapshot) || preview.Revision != ReadRevision()) return false;

            var live = preview.Revision is null ? new JsonObject(IgnoreCase) : ParseObject(preview.Revision);
            // Migrate before applying the user's choices. Otherwise a restored document
            // without defaultsVersion would immediately reset onLaunch and cacheMode.
            var before = (live.Deserialize<LauncherSettings>(Json) ?? throw new JsonException()).Normalize();
            var precompile = live["precompile"] as JsonObject;
            if (precompile is null || (precompile["defaultsVersion"]?.GetValue<int>() ?? 0) < before.Precompile.DefaultsVersion)
            {
                var migrated = JsonSerializer.SerializeToNode(before.Precompile, Json)!.AsObject();
                if (precompile is null) live["precompile"] = migrated;
                else Merge(precompile, migrated);
            }
            var installed = snapshot["installed"]?.Deserialize<Dictionary<string, InstalledPort>>(Json);
            snapshot.Remove("installed");
            Merge(live, snapshot);
            var after = (live.Deserialize<LauncherSettings>(Json) ?? throw new JsonException()).Normalize();
            if ((!string.Equals(before.ShaderRoot, after.ShaderRoot, StringComparison.OrdinalIgnoreCase) ||
                 before.Precompile.CacheMode != after.Precompile.CacheMode) && live["precompile"] is JsonObject cache)
            {
                cache.Remove("compiled");
                cache.Remove("pipelineWarm");
            }
            if (installed is not null)
            {
                var current = live["installed"] as JsonObject ?? new JsonObject(IgnoreCase);
                foreach (var (repo, entry) in installed)
                {
                    // Never displace an updated registration or resurrect an uninstalled build.
                    if (current.ContainsKey(repo) || entry.Repo != repo || !stillInstalled(entry)) continue;
                    current[repo] = JsonSerializer.SerializeToNode(entry, Json);
                }
                if (live["installed"] is null) live["installed"] = current;
            }
            live["launcherGeneration"] = LauncherSettings.CurrentGeneration;
            var text = live.ToJsonString(Json);
            _ = JsonSerializer.Deserialize<LauncherSettings>(text, Json) ?? throw new JsonException();
            if (ReadRevision() != preview.Revision) return false;
            if (text != preview.Revision) LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, text);
            return true;
        });
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (name, value) in source)
        {
            if (value is JsonObject leaves && target[name] is JsonObject existing)
                Merge(existing, leaves);
            else
                target[name] = value?.DeepClone();
        }
    }
}
