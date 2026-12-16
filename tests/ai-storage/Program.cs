using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;

if (!OperatingSystem.IsWindows()) return;
string root = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException("Use workspace runner."), "ai-storage");
string source = Path.Combine(root, "data");
string target = Path.Combine(root, "target");
Directory.CreateDirectory(Path.Combine(source, "ports", "one", "home", "cache"));
LauncherPaths.DataDir = source;
LauncherPaths.DefaultDataDir = Path.Combine(root, "default");
string first = Path.Combine(source, "ports", "one", "port.dll");
File.WriteAllBytes(first, [1, 2, 3]);
File.WriteAllBytes(Path.Combine(source, "ports", "one", "home", "cache", "binary"), [4, 5]);
File.WriteAllBytes(Path.Combine(source, "private-player-name"), [6]);
if (!CreateHardLinkW(Path.Combine(source, "ports", "second.dll"), first, IntPtr.Zero))
    throw new IOException("Hard link fixture requires NTFS.");

int count = 0;
void Check(bool success, string name)
{
    if (!success) throw new InvalidDataException(name);
    count++;
}
async Task<JsonObject> Preview(string? path)
{
    var args = new JsonObject();
    if (path is not null) args["targetDir"] = path;
    var result = await AiStorageTools.ExecuteAsync("preview_data_migration", args, default);
    Check(result.Item1 && !result.Item2.Contains(root, StringComparison.OrdinalIgnoreCase), "preview failure or path leak");
    return JsonNode.Parse(result.Item2)!.AsObject();
}
var tools = new JsonArray();
AiStorageTools.Advertise(tools);
Check(tools.Count == 2, "tool count");
var result = await AiStorageTools.ExecuteAsync("get_storage_summary", new(), default);
var summary = JsonNode.Parse(result.Item2)!;
Check(result.Item1 && summary["estimatedUniqueFileBytes"]!.GetValue<long>() == 6 &&
    summary["duplicateLinks"]!.GetValue<int>() == 1, "deduplicate aliases and nested roots");
Check(summary["drives"]![0]!["categories"]!["shaders"]!.GetValue<int>() == 2 &&
    !result.Item2.Contains("private-player-name") && !result.Item2.Contains(root), "categories and privacy");
var pre = await Preview(target);
Check(pre["estimatedCopyBytes"]!.GetValue<long>() == 9 && pre["suitableForReview"]!.GetValue<bool>() &&
    !pre["changed"]!.GetValue<bool>() && !Directory.Exists(target), "copy cost and no writes");
Check((await Preview(null))["reasons"]!.ToString().Contains("target_not_selected"), "estimate without target");
Check((await Preview(Path.Combine(source, "unsafe")))["reasons"]!.ToString().Contains("overlapping_target"), "nested folder");
Check((await Preview(LauncherPaths.DefaultDataDir))["reasons"]!.ToString().Contains("restore_default_does_not_copy"), "restore default");
Check(!(await Preview(@"\\network\share"))["suitableForReview"]!.GetValue<bool>(), "remote path");
Directory.CreateDirectory(target);
File.WriteAllText(Path.Combine(target, "keep"), "original");
Check((await Preview(target))["reasons"]!.ToString().Contains("target_not_empty") &&
    File.ReadAllText(Path.Combine(target, "keep")) == "original", "avoid collision");
Check(!(await AiStorageTools.ExecuteAsync("get_storage_summary", new() { ["path"] = target }, default)).Item1,
    "no arbitrary folder scans");
Console.WriteLine($"PASS: {count} storage checks");

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DataDir = "";
        internal static string DefaultDataDir = "";
        internal enum DataDirOrigin { Default, Environment }
        internal static DataDirOrigin Origin => DataDirOrigin.Default;
        internal static string? DataDirWarning => null;
        internal static bool IsInside(string root, string path) =>
            Mcp.McpFilePolicy.AtOrBelow(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(root));
    }
}
namespace LauncherVI.Mcp
{
    internal static class McpLauncherFilePolicy { internal static McpFilePolicy Load() => new([]); }
    internal static class McpSaveTools
    {
        internal static Settings ReadSettings() => new();
        internal sealed class Settings
        {
            internal string GameDir => "";
            internal string EffectivePortsDir => Path.Combine(LauncherPaths.DataDir, "ports");
            internal string ShaderRoot => "";
            internal (string Dir, string BackupDir) Saves => ("", "");
            internal Dictionary<string, Port> Installed => new() { ["repo"] = new(Path.Combine(EffectivePortsDir, "one")) };
        }
        internal sealed record Port(string PortDir);
    }
}
