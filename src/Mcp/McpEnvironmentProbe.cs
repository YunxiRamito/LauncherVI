using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

// All names crossing the model boundary are fixed constants. Inventory paths and
// directory entries never become model-supplied file tool arguments.
internal static class McpEnvironmentProbe
{
    internal static JsonObject Result(string state, string? reason = null) => new()
    {
        ["ok"] = state is "inspected" or "matched" or "mismatch" or "partial" or "not_found",
        ["state"] = state, ["reason"] = reason
    };

    internal static Chain Pin(string directory, bool fixedAssetNamesOnly = false)
    {
        var path = McpLocalPath.Parse(directory.Replace('/', '\\').TrimEnd('\\'));
        if ((!fixedAssetNamesOnly && path.Parts.Length < 2) || McpLauncherFilePolicy.IsBroadRoot(path) ||
            McpLauncherFilePolicy.ProtectedPaths().Blocks(path))
            throw new McpFileFault("unsafe_path", "Blocked directory.");
        return new Chain(path, path.Parts.Length);
    }

    internal static byte[] Read(Node file, int limit, CancellationToken ct, bool tail = false)
    {
        if (!tail && file.Length > limit) throw new InvalidDataException();
        var bytes = new byte[(int)Math.Min(limit, file.Length)];
        int position = 0;
        while (position < bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            int count = RandomAccess.Read(file.Handle, bytes.AsSpan(position),
                file.Length - bytes.Length + position);
            if (count == 0) throw new EndOfStreamException();
            position += count;
        }
        if (file.HasStreamsRisk) throw new InvalidDataException();
        return bytes;
    }

    internal static JsonObject DirectorySummary(string directory, CancellationToken ct)
    {
        using var root = Pin(directory, fixedAssetNamesOnly: true);
        int empty = 0;
        bool Present(string leaf)
        {
            ct.ThrowIfCancellationRequested();
            using var file = Open(root.Directory, leaf, missingOk: true);
            if (file is null || file.IsDirectory) return false;
            if (file.Length == 0) empty++;
            return true;
        }
        JsonArray Missing(string[] names) => new(names.Where(n => !Present(n)).Select(n => JsonValue.Create(n)).ToArray());
        var result = Result("inspected");
        result["scope"] = "configured_game_directory_presence_only";
        result["executablePresent"] = Present(LauncherGameAssets.ScarlettExecutable);
        result["missingArchives"] = Missing(LauncherGameAssets.Archives);
        result["missingTitleDlls"] = Missing(LauncherGameAssets.TitleDlls);
        result["emptyFiles"] = empty;
        return result;
    }

    // The official build contract describes the port executable only. Archive
    // presence, file sizes, or a self-supplied checksum cannot attest game data.
    internal static JsonObject Verify(Node root, string fileName, long size, string digest, CancellationToken ct)
    {
        JsonObject Report(string state, string? reason = null)
        {
            var result = Result(state, reason);
            result["scope"] = "port_executable_only";
            result["gameArchives"] = "not_checked";
            return result;
        }
        ct.ThrowIfCancellationRequested();
        if (!McpLocalPath.SafeName(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            size <= 0 || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            return Report("not_checked", "no_trusted_manifest");
        using var file = Open(root, fileName, read: true, missingOk: true);
        if (file is null) return Report("mismatch", "missing_executable");
        if (file.Length != size) return Report("mismatch", "size_mismatch");
        if (size > 512L * 1024 * 1024) return Report("not_checked", "size_limit");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (long offset = 0; offset < size;)
        {
            ct.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(file.Handle, buffer.AsSpan(0, (int)Math.Min(size - offset, buffer.Length)), offset);
            if (read == 0) throw new EndOfStreamException();
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        if (file.HasStreamsRisk) return Report("blocked", "unsafe_path");
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase)
            ? Report("matched") : Report("mismatch", "sha256_mismatch");
    }

    internal sealed record Inventory(JsonObject Summary, HashSet<string>? Paths);
    internal sealed record Window(DateTimeOffset Start, DateTimeOffset End);

    // A timestamp and an explicit success marker must appear on the same line.
    // Untimed or unrelated "loaded" messages cannot be attributed to a run.
    private static readonly Regex Loaded = new(
        @"^\[?(?<time>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2}))\]?\s+(?:\[(?:info|vise)\]\s*){0,2}(?:successfully\s+)?loaded\s+(?:plugin|mod|script)\s*[:= ]\s*\S",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static JsonObject Mods(Node root, string directory, Inventory inventory, Window? run, CancellationToken ct)
    {
        var policy = McpLauncherFilePolicy.ProtectedPaths();
        int candidates = 0, unmanaged = 0, loaders = 0, markers = 0, logs = 0, remaining = 2048;
        bool partial = false, logPartial = false;
        void Logs(Node folder)
        {
            if (run is null) return;
            foreach (string name in new[] { "vise.log", "vise_core.log" })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var log = Open(folder, name, read: true, missingOk: true);
                    if (log is null) continue;
                    logs++;
                    const int limit = 64 * 1024;
                    var lines = Encoding.UTF8.GetString(Read(log, limit, ct, tail: true)).Split('\n');
                    if (log.Length > limit) logPartial = true;
                    foreach (string line in lines.Skip(log.Length > limit ? 1 : 0))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (line.Length > 1024) { logPartial = true; continue; }
                        Match match = Loaded.Match(line);
                        if (match.Success && DateTimeOffset.TryParse(match.Groups["time"].Value,
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp) &&
                            stamp >= run.Start && stamp <= run.End) markers++;
                    }
                }
                catch (Exception e) when (e is McpFileFault or IOException or InvalidDataException)
                { logPartial = true; }
            }
        }

        void Visit(Node folder, string prefix, bool loaderRoot)
        {
            if (loaderRoot) Logs(folder);
            if (remaining <= 0) { partial = true; return; }
            var entries = Enumerate(folder, Math.Min(512, remaining), ct);
            remaining -= entries.Names.Count;
            partial |= entries.Truncated;
            foreach (string name in entries.Names)
            {
                ct.ThrowIfCancellationRequested();
                if (!McpLocalPath.SafeName(name)) continue;
                string lower = name.ToLowerInvariant();
                bool loader = loaderRoot && lower is "winmm.dll" or "dinput8.dll" or "vise_core.dll" or
                    "version.dll" or "dxgi.dll" or "xinput1_4.dll" or "vicehook.dll";
                bool binary = loader || lower.EndsWith(".asi", StringComparison.Ordinal) ||
                    lower.EndsWith(".luau", StringComparison.Ordinal) || lower.EndsWith(".lua", StringComparison.Ordinal) ||
                    (!loaderRoot && lower.EndsWith(".dll", StringComparison.Ordinal));
                if (!binary) continue;
                try
                {
                    var path = Path.Combine(directory, prefix, name);
                    if (policy.Blocks(McpLocalPath.Parse(path))) { partial = true; continue; }
                    using var file = Open(folder, name);
                    if (file is not { IsDirectory: false }) continue;
                    // A graphics wrapper or a bundled loader is not itself evidence of a user plugin.
                    if (loader) { loaders++; continue; }
                    candidates++;
                    if (inventory.Paths is not null && !inventory.Paths.Contains(path)) unmanaged++;
                }
                catch (McpFileFault) { partial = true; }
            }
        }

        void Child(Node parent, string prefix, string leaf, Action<Node, string> inspect)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var child = Open(parent, leaf, directoryOnly: true, missingOk: true);
                if (child is not null) inspect(child, Path.Combine(prefix, leaf));
            }
            catch (McpFileFault) { partial = true; if (run is not null) logPartial = true; }
        }
        void Loader(Node folder, string prefix)
        {
            Visit(folder, prefix, true);
            if (run is not null) Child(folder, prefix, "logs", (n, _) => Logs(n));
            foreach (string leaf in new[] { "plugins", "scripts", "mods" })
                Child(folder, prefix, leaf, (n, p) => Visit(n, p, false));
        }

        Loader(root, "");
        Child(root, "", "DLL_Loader", (n, p) => Child(n, p, "dlls", (d, q) => Visit(d, q, false)));
        Child(root, "", "bin", (bin, p) =>
        {
            Loader(bin, p);
            Child(bin, p, "vise", Loader);
        });
        var result = Result(partial || logPartial || inventory.Paths is null ? "partial" : "inspected");
        result["scope"] = "known_port_plugin_locations_only";
        result["workshop"] = inventory.Summary.DeepClone();
        result["pluginCandidates"] = new JsonObject
        {
            ["state"] = partial ? "partial" : candidates > 0 ? "inspected" : "not_found",
            ["count"] = candidates, ["unregistered"] = inventory.Paths is null ? null : unmanaged,
            ["possibleLoaderFiles"] = loaders,
            ["scanIncomplete"] = partial
        };
        result["loadEvidence"] = new JsonObject
        {
            ["state"] = run is null ? "not_checked" : markers > 0 ? "marker_found" :
                logPartial ? "partial" : logs == 0 ? "not_found" : "no_matching_marker",
            ["markers"] = markers, ["scanIncomplete"] = logPartial,
            ["provesCause"] = false
        };
        return result;
    }
}
