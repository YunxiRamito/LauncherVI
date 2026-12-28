using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// Optional, user-selected evidence for an Issue draft. This is deliberately a
// small projection of read-only launcher data. It is never the raw transcript,
// a full log, an attachment, a credential, or an arbitrary file read.
internal static class AiIssueEvidence
{
    internal const int MaxChars = 4000;

    internal static async Task<string> CollectAsync(CancellationToken token)
    {
        var session = new McpFileSession(McpFileAccessMode.ReadOnly);
        async Task<JsonNode> Read(string tool, JsonObject args)
        {
            var result = await McpToolExecutor.ExecuteAsync(tool, args, session, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.IsError) throw new InvalidOperationException($"{tool} failed");
            return result.Payload;
        }

        var hardware = await Read("get_local_hardware", new()).ConfigureAwait(false);
        var diagnostics = await Read("get_diagnostics", new() { ["logLines"] = 40 }).ConfigureAwait(false);
        var settings = await Read("get_all_settings", new()).ConfigureAwait(false);
        return Project(hardware, diagnostics, settings, LauncherBuildInfo.DisplayVersion);
    }

    internal static string Project(JsonNode hardware, JsonNode diagnostics, JsonNode settings, string version)
    {
        string report = AiDiagnosticReport.Compose(hardware, diagnostics, settings, version);
        string safe = AiReplyPresentation.Draft(report);
        return AiReplyPresentation.Limit(safe, MaxChars);
    }
}
