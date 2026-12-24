using System.IO;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

// Reuse the launcher's manifests, but keep this optional check inside the selected
// tree. The normal launch preflight may also inspect sibling folders or change roots.
internal static class McpGameAssets
{
    internal static JsonObject Inspect(string directory, string executable, bool? requiresGame, bool disabled,
        Func<McpLocalPath, bool> blocked, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        JsonObject Result(string state) => new() { ["state"] = state, ["requiredByContract"] = requiresGame };
        if (requiresGame == false) return Result("not_applicable");
        if (disabled) return Result("check_disabled");
        if (!string.IsNullOrWhiteSpace(executable) &&
            !string.Equals(executable, LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase))
            return Result("custom_layout");
        if (string.IsNullOrWhiteSpace(directory)) return Result("unset");

        bool Present(Node dir, string file)
        {
            ct.ThrowIfCancellationRequested();
            using var entry = Open(dir, file, missingOk: true);
            return entry is { IsDirectory: false };
        }

        JsonObject Describe(Node dir, bool nested)
        {
            var archives = LauncherGameAssets.Archives.Where(name => !Present(dir, name)).ToArray();
            var dlls = LauncherGameAssets.TitleDlls.Where(name => !Present(dir, name)).ToArray();
            var summary = Result(nested ? "nested" : archives.Length == LauncherGameAssets.Archives.Length
                ? "archives_empty" : archives.Length > 0 ? "archives_partial" : dlls.Length > 0 ? "dll_missing" : "present");
            summary["missingArchives"] = new JsonArray(archives.Select(name => JsonValue.Create(name)).ToArray());
            summary["missingTitleDlls"] = new JsonArray(dlls.Select(name => JsonValue.Create(name)).ToArray());
            return summary;
        }

        try
        {
            var root = McpLocalPath.Parse(directory.Trim().Replace('/', '\\').TrimEnd('\\'));
            if (blocked(root)) return Result("blocked");
            using var chain = new Chain(root, root.Parts.Length);
            JsonObject current = Present(chain.Directory, LauncherGameAssets.ScarlettExecutable)
                ? Describe(chain.Directory, false) : Result("executable_missing");
            bool locateExe = current["state"]!.ToString() == "executable_missing";
            if (!locateExe && current["state"]!.ToString() != "archives_empty") return current;

            // Pin all ancestors and open children relative to their parent. Only
            // fixed manifest names can leave the process, never enumerated names.
            int remaining = 64;
            bool incomplete = false;
            JsonObject? candidate = null;
            int matches = 0;
            void Visit(Node parent, string path, int depth)
            {
                foreach (var subdir in Directory.EnumerateDirectories(path))
                {
                    ct.ThrowIfCancellationRequested();
                    if (--remaining < 0) { incomplete = true; return; }
                    try
                    {
                        var child = McpLocalPath.Parse(subdir);
                        if (blocked(child)) { incomplete = true; continue; }
                        using var node = Open(parent, child.Leaf, directoryOnly: true)!;
                        if (locateExe && Present(node, LauncherGameAssets.ScarlettExecutable))
                        {
                            candidate = Describe(node, true);
                            matches++;
                        }
                        else if (!locateExe && LauncherGameAssets.Archives.All(name => Present(node, name)))
                        {
                            candidate = current.DeepClone().AsObject();
                            candidate["state"] = "archives_nested";
                            matches++;
                        }
                        if (matches > 1) return;
                        if (depth < 2) Visit(node, subdir, depth + 1);
                        if (remaining < 0 || matches > 1) return;
                    }
                    catch (McpFileFault) { incomplete = true; }
                }
            }
            Visit(chain.Directory, root.Value, 1);
            ct.ThrowIfCancellationRequested();
            if (matches > 1) return Result("ambiguous");
            if (incomplete) current["scanIncomplete"] = true;
            return incomplete ? current : candidate ?? current;
        }
        catch (McpFileFault fault)
        {
            return Result(fault.Code switch
            {
                "invalid_path" or "not_found" or "wrong_type" => "invalid_directory",
                "unsafe_path" or "unsupported_filesystem" => "blocked",
                _ => "unavailable"
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Result("unavailable");
        }
    }
}
