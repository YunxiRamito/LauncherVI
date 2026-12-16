using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

internal static partial class AiKeyBindings
{
    private static (bool, string, string) Fail(string reason) =>
        (false, JsonSerializer.Serialize(new { error = reason, page = "settings/launch-params" }), reason);

    internal static (bool, string, string) Read(JsonObject args)
    {
        string? query = "";
        int offset = 0;
        if (args.Any(p => p.Key is not ("query" or "offset")) ||
            (args.ContainsKey("query") && (args["query"] is not JsonValue q || !q.TryGetValue(out query) ||
                query is null || query.Length > 64 || query.Any(char.IsControl))) ||
            (args.ContainsKey("offset") && (args["offset"] is not JsonValue o || !o.TryGetValue(out offset) || offset < 0)))
            return Fail("invalid_arguments");
        try
        {
            var settings = LauncherSettingsStore.Reload();
            string repo = settings.Ui.SelectedRepo;
            if (!LauncherProtocol.IsSafeRepoId(repo)) return Fail("select_repository");
            var installed = settings.FindInstalled(repo);
            var record = LauncherRuntime.RepositoryCatalog?.Find(repo);
            string selected = settings.Ui.SelectedVersion;
            if (selected.Length == 0) selected = installed?.Version ?? "";
            var version = selected.Length == 0 ? record?.Versions.FirstOrDefault() :
                record?.Versions.FirstOrDefault(v => string.Equals(v.Name, selected, StringComparison.OrdinalIgnoreCase));
            bool sameBuild = installed != null && string.Equals(installed.Version, selected, StringComparison.OrdinalIgnoreCase);
            var profile = LauncherPortProfiles.ResolveForRepo(repo, version, record, sameBuild ? installed?.PortDir : null);
            if (profile?.KeybindSchema is not { } schema) return Fail("no_keybind_schema");
            var spec = profile.Storage.ControlsIni;
            PortIniDocument? ini = null;
            if (sameBuild && spec != null)
            {
                string file = LauncherPortIniStore.ResolveControlsIniPath(profile, installDir: installed?.PortDir);
                if (file.Length > 0 && File.Exists(file)) ini = ReadVerified(file, spec.Delimiter);
            }
            return Project(schema, ini, spec?.KeysSection ?? "", settings.Ui.Language, query, offset);
        }
        catch (Exception ex) when (ex is McpFileFault or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
        {
            return Fail("controls_unavailable");
        }
    }

    private static PortIniDocument ReadVerified(string file, string? delimiter)
    {
        var path = McpLocalPath.Parse(file);
        var policy = McpLauncherFilePolicy.Load();
        if (policy.Blocks(path) || !policy.IsTrusted(path, McpFileOperation.Read, McpFileTargetRole.Target) ||
            !file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
        using var node = McpWindowsFiles.Open(chain.Directory, path.Parts[^1], read: true);
        if (node is null || node.IsDirectory || node.HasStreamsRisk || node.Length > 65536)
            throw new IOException();
        var bytes = new byte[(int)node.Length];
        for (int i = 0; i < bytes.Length;)
        {
            int n = RandomAccess.Read(node.Handle, bytes.AsSpan(i), i);
            if (n == 0) throw new EndOfStreamException();
            i += n;
        }
        return PortIniDocument.Parse(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'),
            string.IsNullOrEmpty(delimiter) ? " = " : delimiter);
    }
}
