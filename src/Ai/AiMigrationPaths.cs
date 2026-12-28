using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

internal static class AiMigrationPaths
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private static AiDataMigration.Refused Invalid() => new("invalid_migration_config");

    internal static byte[]? Rewrite(string fileName, byte[] input, string source, string target)
    {
        bool settings = fileName.Equals("settings.json", StringComparison.OrdinalIgnoreCase);
        bool builds = fileName.Equals("launcher-builds.json", StringComparison.OrdinalIgnoreCase);
        if (!settings && !builds && !fileName.Equals("workshop-installed.json", StringComparison.OrdinalIgnoreCase))
            return null;

        bool changed = false;
        try
        {
            ReadOnlySpan<byte> bytes = input;
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            var root = JsonNode.Parse(bytes, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { MaxDepth = settings ? 32 : 64 }) ?? throw Invalid();
            if (settings)
            {
                var config = root.AsObject();
                Fields(config, "gameDir", "gameExe", "deployRoot", "shaderRoot");
                Fields(config["precompile"], "cacheDir");
                Fields(config["build"], "targetDir");
                Fields(config["saves"], "dir", "backupDir");
                Fields(config["ui"], "customRepositoryExecutable");
                Entries(config["installed"], "portDir", "buildTargetDir", "exe");
                Entries(config["clones"], "dir");
                Entries(config["launch"]?["silentOverrides"], "exe");
            }
            else if (builds)
            {
                foreach (var build in root.AsArray())
                {
                    Fields(build, "directory", "fileName");
                    Entries(build?["extras"], "target");
                }
            }
            else
            {
                var records = root as JsonArray ?? root["records"]?.AsArray() ?? throw Invalid();
                foreach (var record in records)
                {
                    if (record is null) continue;
                    Fields(record, "installedPath", "configPath");
                    foreach (string field in new[] { "files", "disabledFiles", "proxyFiles" })
                    {
                        if (record[field]?.AsArray() is not { } list) continue;
                        for (int i = 0; i < list.Count; i++)
                            if (Move(list[i]?.GetValue<string>()) is string path) list[i] = path;
                    }
                    if (record["fileHashes"]?.AsObject() is not { } hashes) continue;
                    foreach (var pair in hashes.ToArray())
                    {
                        if (Move(pair.Key) is not string newKey) continue;
                        if (hashes.ContainsKey(newKey)) throw Invalid();
                        hashes.Remove(pair.Key);
                        hashes.Add(newKey, pair.Value);
                    }
                }
            }

            return changed ? JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson) : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or McpFileFault)
        {
            throw Invalid();
        }

        void Entries(JsonNode? node, params string[] fields)
        {
            if (node is null) return;
            foreach (var entry in node.AsObject()) Fields(entry.Value, fields);
        }

        void Fields(JsonNode? node, params string[] fields)
        {
            if (node is null) return;
            var obj = node.AsObject();
            foreach (var field in fields)
                if (Move(obj[field]?.GetValue<string>()) is string path) obj[field] = path;
        }

        string? Move(string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            var path = value.Replace('/', '\\').TrimEnd('\\');
            if (!Inside(path, source)) return null;
            // Inventory excludes the running installation when it sits under DataDir.
            if (Inside(path, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))) return null;
            var relocated = target + path[source.Length..];
            McpLocalPath.Parse(relocated);
            changed = true;
            return relocated;
        }

        static bool Inside(string path, string root) =>
            path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
