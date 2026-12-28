// Deterministic boundary doubles. The production orchestrator and tool definitions are linked unchanged;
// no provider traffic, user settings, GUI dispatch or real MCP writes are performed by these checks.
using System.Text.Json.Nodes;
using LauncherVI.Ai;

namespace LauncherVI
{
    internal static class LauncherBuildInfo { internal const string DisplayVersion = "test"; }
}
namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string? TestDataDir { get; set; }
        internal static string DataDir => TestDataDir ?? throw new InvalidOperationException("Use an isolated settings path.");
    }
    internal sealed record AiCheckUi(string Language = "en", string SelectedRepo = "test/repo", string SelectedVersion = "test");
    internal sealed record AiCheckSettings { internal AiCheckUi Ui { get; } = new(); }
    internal static class LauncherSettingsStore { internal static AiCheckSettings ReadSnapshot() => new(); }
}
namespace LauncherVI.Mcp
{
    internal static class McpFileTools { internal const int MaxTextBytes = 64 * 1024; }
    internal static class McpLocalPath { internal const int MaxLength = 1024; }
    internal sealed record McpToolResult(JsonObject Payload, bool IsError = false);
    internal static class McpToolExecutor
    {
        internal static JsonObject CrashEvidence(JsonObject args, CancellationToken cancellation) =>
            throw new InvalidOperationException("Unexpected real crash diagnostics in an AI snapshot test.");
        internal static Func<JsonObject, McpToolResult>? ImportSaveTest { get; set; }
        internal static Func<JsonObject, McpToolResult>? ScanSaveTest { get; set; }
        internal static Func<McpToolResult>? SaveInventoryTest { get; set; }
        internal static Task<McpToolResult> ExecuteAsync(string name, JsonObject args, McpFileSession session, CancellationToken ct)
        {
            if (name == "list_saves_and_mods" && SaveInventoryTest is { } inventory) return Task.FromResult(inventory());
            if (name == "scan_saves_directory" && ScanSaveTest is { } scan) return Task.FromResult(scan(args));
            if (session.Mode == McpFileAccessMode.ReadOnly && !McpToolDefinitions.IsReadOnlyCall(name, args))
                return Task.FromResult(new McpToolResult(new JsonObject { ["ok"] = false, ["error"] = "read_only" }, IsError: true));
            if (name == "import_saves_from_directory" && ImportSaveTest is { } import) return Task.FromResult(import(args));
            throw new InvalidOperationException("Unexpected real MCP execution in an AI snapshot test.");
        }
    }
}
namespace LauncherVI.Ai
{
    internal static class AiDataMigration
    {
        internal static void Advertise(JsonArray tools) => tools.Add(new JsonObject
        {
            ["name"] = "migrate_launcher_data", ["description"] = "test", ["inputSchema"] = new JsonObject { ["type"] = "object" }
        });
    }
    internal static class AiDeepSettings
    {
        internal static void Advertise(JsonArray tools) => tools.Add(new JsonObject
        {
            ["name"] = "configure_game_option", ["description"] = "test", ["inputSchema"] = new JsonObject { ["type"] = "object" }
        });
    }
    internal static class AiV2Actions
    {
        internal static void Advertise(JsonArray tools) => tools.Add(new JsonObject
        {
            ["name"] = "get_playability_ranking", ["description"] = "test", ["inputSchema"] = new JsonObject { ["type"] = "object" }
        });
        internal static Task<(bool, string, string)> ExecuteAsync(string name, JsonObject args, CancellationToken ct)
            => Task.FromResult((true, """{"ok":true,"rankings":[]}""", "ok"));
    }
    internal static class AiOfficialSkillBundleUpdater
    {
        internal static string CachedSkillsRoot => Path.Combine(AppContext.BaseDirectory, "__test_skills_cache__");
        internal static void CheckForUpdatesNoOp() { }
    }

    internal static class AiProtocolClient
    {
        internal static AiChatOrchestrator.StreamTurnDelegate? StreamHandler { get; set; }
        internal static JsonObject? SentContext { get; private set; }
        internal static string? SentEffort { get; private set; }
        internal static string? SentPrompt { get; private set; }
        internal static async Task StreamOfficialChatAsync(IReadOnlyList<AiChatMessage> messages, JsonArray? tools,
            JsonObject? context, string? sessionId, Action<AiStreamEvent> callback, CancellationToken ct, string? reasoningEffort = null)
        {
            SentEffort = reasoningEffort;
            SentContext = context;
            // Scenario handlers supply the payload. The official transport also emits a terminal frame.
            bool toolsSent = false;
            await (StreamHandler ?? throw new InvalidOperationException("No test stream configured"))(messages, tools, evt =>
            {
                toolsSent |= evt.Kind == AiStreamEventKind.ToolCalls;
                callback(evt);
            }, ct);
            callback(new(AiStreamEventKind.Done, FinishReason: toolsSent ? "tool_calls" : "stop"));
        }
        internal static Task StreamCustomChatAsync(LauncherAiSettings settings, string key, string systemPrompt,
            IReadOnlyList<AiChatMessage> messages, JsonArray? tools, Action<AiStreamEvent> callback, CancellationToken ct, IReadOnlyList<AiComposerAttachment>? attachments = null, string? reasoningEffort = null)
        {
            SentEffort = reasoningEffort;
            SentPrompt = systemPrompt;
            return (StreamHandler ?? throw new InvalidOperationException("No test stream configured"))(messages, tools, callback, ct);
        }
        internal static IReadOnlyList<AiWebsiteToolDef> WebsiteTools { get; set; } = [];
        internal static Task<IReadOnlyList<AiWebsiteToolDef>> ListWebsiteMcpToolsAsync(CancellationToken ct) =>
            Task.FromResult(WebsiteTools);
        internal static Task<string> CallWebsiteMcpAsync(string name, JsonObject args, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected website MCP request in a snapshot test.");
    }
}
