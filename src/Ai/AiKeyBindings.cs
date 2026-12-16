using System.IO;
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
            var settings = LauncherRuntime.Settings;
            string repo = settings.Ui.SelectedRepo;
            if (!LauncherProtocol.IsSafeRepoId(repo)) return Fail("select_repository");
            var installed = settings.FindInstalled(repo);
            var record = LauncherRuntime.RepositoryCatalog?.Find(repo);
            string selected = settings.Ui.SelectedVersion;
            if (selected.Length == 0) selected = installed?.Version ?? "";
            var version = selected.Length == 0 ? record?.Versions.FirstOrDefault() :
                record?.Versions.FirstOrDefault(v => string.Equals(v.Name, selected, StringComparison.OrdinalIgnoreCase));
            bool sameBuild = installed != null && McpLocalPath.SafeName(installed.Version) &&
                string.Equals(installed.Version, selected, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(installed.PortDir);
            var profile = LauncherPortProfiles.ResolveForRepo(repo, version, record, sameBuild ? installed?.PortDir : null);
            if (profile?.KeybindSchema is not { } schema) return Fail("no_keybind_schema");
            var spec = profile.Storage.ControlsIni;
            PortIniDocument? ini = null;
            if (sameBuild && installed != null && spec != null)
            {
                string file = AiProfileFile.Resolve(profile, bindings: true, LauncherPaths.DataDir, installed.PortDir);
                if (McpLauncherFilePolicy.Load().Blocks(McpLocalPath.Parse(file))) return Fail("controls_unavailable");
                ini = AiProfileFile.Read(file).Parse();
            }
            return Project(schema, ini, spec?.KeysSection ?? "", settings.Ui.Language, query, offset);
        }
        catch (Exception ex) when (ex is McpFileFault or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
        {
            return Fail("controls_unavailable");
        }
    }
}
