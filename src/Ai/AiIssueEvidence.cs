using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// Optional, user-selected evidence for an Issue draft. This is deliberately a
// small projection of read-only launcher data. It is never the raw transcript,
// a full log, an attachment, a credential, or an arbitrary file read.
internal static class AiIssueEvidence
{
    internal const int MaxChars = 4000;

    internal static bool Allowed(LauncherAiSettings expected) => expected.AllowLauncherTools &&
        LauncherAiSettingsStore.TryLoad(out var live) && live == expected;

    internal static async Task<string> CollectAsync(LauncherAiSettings expected, CancellationToken token,
        AiInvestigationState? incident = null, bool localExport = false)
    {
        var session = new McpFileSession(McpFileAccessMode.ReadOnly);
        async Task<JsonNode> Read(string tool, JsonObject args)
        {
            token.ThrowIfCancellationRequested();
            if (!Allowed(expected)) throw new UnauthorizedAccessException();
            var result = await McpToolExecutor.ExecuteAsync(tool, args, session, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!Allowed(expected)) throw new UnauthorizedAccessException();
            if (result.IsError) throw new InvalidOperationException($"{tool} failed");
            return result.Payload;
        }

        var hardware = await Read("get_local_hardware", new()).ConfigureAwait(false);
        // A player may click a previous reply after changing the selected build.
        // Only the explicit local export needs the current log tails and settings.
        if (!localExport)
            return Project(hardware, LauncherBuildInfo.DisplayVersion, incident);
        var diagnostics = await Read("get_diagnostics", new() { ["logLines"] = 40 }).ConfigureAwait(false);
        var settings = await Read("get_all_settings", new()).ConfigureAwait(false);
        return AiReplyPresentation.Limit(AiReplyPresentation.Draft(
            AiDiagnosticReport.Compose(hardware, diagnostics, settings, LauncherBuildInfo.DisplayVersion)), MaxChars);
    }

    internal static string Project(JsonNode hardware, string version,
        AiInvestigationState? incident = null)
    {
        var report = AiDiagnosticReport.Hardware(hardware, version);
        if (incident is { Report: true, Code: int code, Repo: { } repo, Version: { } build } &&
            AiDiagnosticEvidence.BindTarget(new AiErrorContext("", "", code, "game_crash", repo) { Version = build },
                "inspect_game_directory", new()) != null)
        {
            report["affectedBuild"] = repo + " " + build;
            report["exitCode"] = $"0x{code:X8}";
            if (incident.FaultLocation is { } location && AiDialogEvidence.Location(location) != null)
                report["faultLocation"] = location;
        }
        string safe = AiReplyPresentation.Draft(report.ToJsonString());
        return AiReplyPresentation.Limit(safe, MaxChars);
    }
}
