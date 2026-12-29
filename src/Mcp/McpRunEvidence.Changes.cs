using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

internal static partial class McpRunEvidence
{
    private static IEnumerable<PersonalRun> Earlier(PersonalRunHistory history, PersonalRun run) =>
        history.Runs.Where(r => r.Id != run.Id && r.SameRepo(run.Repo) &&
            (run.Ended - r.Ended).TotalSeconds > (run.Seconds ?? 0)).OrderByDescending(r => r.Ended);

    private static PersonalRun? Reference(PersonalRunHistory history, PersonalRun run) =>
        run.Build is null ? null : Earlier(history, run).FirstOrDefault(r => r.Build == run.Build && r.Normal);

    // Distinguish missing measurements from a real comparison. In particular, keep
    // presented frames separate from native frames and never infer settings from FPS.
    private static void Compare(PersonalRunHistory history, PersonalRun run, JsonObject result)
    {
        var differences = new JsonArray();
        result["differences"] = differences;
        if (Reference(history, run) is not { } previous)
        {
            result["available"] = false;
            result["status"] = "insufficient_evidence";
            result["reason"] = run.Build is null ? "unknown_build" : "no_earlier_normal_exit_same_build";
            return;
        }

        var prior = McpGameRunDiagnostics.ProjectRun(previous);
        var current = result["run"]!;
        result["reference"] = prior;
        void Add(string field, JsonNode? before, JsonNode? after)
        {
            if (before is not null && after is not null && !JsonNode.DeepEquals(before, after))
                differences.Add(new JsonObject { ["field"] = field, ["before"] = before.DeepClone(), ["after"] = after.DeepClone() });
        }
        foreach (string field in new[] { "exitCodeHex", "phase", "seconds" }) Add(field, prior[field], current[field]);
        foreach (string field in new[] { "resolution", "upscaler", "frameGeneration", "fps", "presentedFps", "low1Fps", "vramGb", "memoryGb" })
            Add(field, prior["metrics"]?[field], current["metrics"]?[field]);

        result["hint"] = "Reference is an earlier zero exit of this exact build without a forced stop or recorded pre-window exit. It does not prove gameplay. Missing samples are not equal values. Graphics labels may be inferred from launch settings. Differences alone cannot identify the cause.";
    }

    private sealed record Change(DateTimeOffset At, string Kind, string Source, string? Before = null, string? After = null);

    private static void Changes(PersonalRunHistory history, PersonalRun run, string directory,
        JsonObject result, CancellationToken cancellation)
    {
        var window = run.Ended > DateTimeOffset.MinValue.AddDays(7) ? run.Ended.AddDays(-7) : DateTimeOffset.MinValue;
        var reference = Reference(history, run);
        if (reference is not null && reference.Ended > window) window = reference.Ended;
        var changes = new List<Change>();
        if (Earlier(history, run).FirstOrDefault() is { } last && last.Ended >= window &&
            McpGameRunDiagnostics.Label(last.Build) is { } from && run.Build is { } to && from != to)
            changes.Add(new(run.Ended, "observed_build_difference", "run_history", from, to));

        if (reference is { Metrics: { } before } && reference.Ended >= window && run.Metrics is { } after)
        {
            void LabelChange(string kind, string? oldValue, string? newValue)
            {
                if (McpGameRunDiagnostics.Label(oldValue) is { } a && McpGameRunDiagnostics.Label(newValue) is { } b && a != b)
                    changes.Add(new(run.Ended, kind, "run_history", a, b));
            }
            LabelChange("resolution_label", before.Resolution, after.Resolution);
            LabelChange("upscaler_label", before.Upscaler, after.Upscaler);
            LabelChange("frame_generation_label", before.FrameGeneration, after.FrameGeneration);
        }

        string deployments = "not_checked", workshop = "not_checked";
        using (var root = OpenRoot(directory))
        {
            try
            {
                using var builds = Open(root.Directory, "launcher-builds.json", read: true, missingOk: true);
                if (builds is not null && run.Build is not null)
                    deployments = DeploymentChanges(builds, run, window, changes, cancellation);
            }
            catch (Exception e) when (ReadFailure(e))
            { deployments = FailureCode(e) == "access_denied" ? "denied" : "failed"; }
            try
            {
                using var logs = Open(root.Directory, "logs", directoryOnly: true, missingOk: true);
                if (logs is not null) workshop = WorkshopChanges(logs, run, window, changes, cancellation);
            }
            catch (Exception e) when (ReadFailure(e))
            { workshop = FailureCode(e) == "access_denied" ? "denied" : "failed"; }
        }
        bool partial = deployments != "checked" || workshop != "checked" || changes.Count > 12;
        result["since"] = window.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        result["deployments"] = deployments;
        result["workshop"] = workshop;
        result["partial"] = partial;
        result["status"] = changes.Count > 0 ? "confirmed" : partial ? "insufficient_evidence" : "not_found";
        result["changes"] = new JsonArray(changes.Distinct().OrderByDescending(c => c.At).Take(12).Select(c => new JsonObject
        {
            ["at"] = c.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["kind"] = c.Kind, ["source"] = c.Source, ["before"] = c.Before, ["after"] = c.After,
        }).ToArray());
        result["hint"] = "Up to seven days ending at this exit. Run labels are observations at exit, possibly inferred, not proof of changed settings. Verify a saved change with verify_setting_effect. Workshop events are repository-wide, not proof of loading in this build. Log retention is limited; absence cannot rule out changes or manual installs.";
    }

    private static string DeploymentChanges(Node file, PersonalRun run, DateTimeOffset since,
        List<Change> changes, CancellationToken cancellation)
    {
        if (file.Length is 0 or > 2 * 1024 * 1024) return "insufficient_evidence";
        using var stream = new FileStream(file.Handle, FileAccess.Read);
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 24 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() > 512)
            return "insufficient_evidence";
        static string? Field(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object &&
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool complete = true, found = false;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (Field(item, "repo") is not { } repo) { complete = false; continue; }
            if (!run.SameRepo(repo) || Field(item, "version") != run.Build) continue;
            if (string.IsNullOrEmpty(Field(item, "buildId")) || string.IsNullOrEmpty(Field(item, "directory")) ||
                string.IsNullOrEmpty(Field(item, "fileName")) || !Timestamp(Field(item, "installedAt"), out var at, out _))
            { complete = false; continue; }
            found = true;
            if (at > since && at <= run.Ended)
                changes.Add(new(at, "build_registered", "installation_inventory"));
        }
        return !complete ? "insufficient_evidence" : found ? "checked" : "not_found";
    }

    // Match only success records emitted by LauncherWorkshopStore. Never return the
    // raw message, workshop ID, destination directory or a guessed build number.
    private static readonly Regex WorkshopLine = new(
        @"\A(?:\[INFO \] )?\[workshop\] (Enabled|Disabled|Uninstalled|Deployed) mod [A-Za-z0-9_.-]+(?: \([^)]*\))? (?:in|from|->) ([A-Za-z0-9_./-]+)(?: \(.*\))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string WorkshopChanges(Node logs, PersonalRun run, DateTimeOffset since,
        List<Change> changes, CancellationToken cancellation)
    {
        const int limit = 512 * 1024;
        bool any = false, partial = false, reachesStart = false;
        foreach (bool active in new[] { true, false })
        {
            using var file = active ? OpenLauncherLog(logs) : Open(logs, "launcherlog_old.txt", read: true, missingOk: true);
            if (file is null) continue;
            any = true;
            partial |= file.Length > limit;
            using var reader = new StringReader(ReadTail(file, limit, cancellation));
            while (reader.ReadLine() is { } line)
            {
                cancellation.ThrowIfCancellationRequested();
                if (line.Length < 24 || line[23] != ' ' ||
                    !DateTimeOffset.TryParseExact(line.AsSpan(0, 23), "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)) continue;
                if (at <= since) { reachesStart = true; continue; }
                if (at > run.Ended || !line.Contains("[workshop]", StringComparison.Ordinal)) continue;
                if (line.Length > 2048) { partial = true; continue; }
                var match = WorkshopLine.Match(line[24..]);
                if (!match.Success || !run.SameRepo(match.Groups[2].Value)) continue;
                changes.Add(new(at, "mod_" + match.Groups[1].Value.ToLowerInvariant(), "workshop_log"));
            }
        }
        return !any ? "not_checked" : partial || !reachesStart ? "insufficient_evidence" : "checked";
    }
}
