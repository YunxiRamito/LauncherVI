using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

internal static partial class McpToolExecutor
{
    private static async Task<McpToolResult> ActiveContextAsync(JsonObject args, CancellationToken token)
    {
        int wait = 0;
        if (args.ContainsKey("waitMs") && (!TryGetInt(args, "waitMs", out wait) || wait is < 0 or > 5000))
            return McpToolResult.Fail("invalid_wait", "waitMs must be between 0 and 5000.");
        LauncherJob? tracked = null;
        if (args.ContainsKey("jobId") || wait > 0)
        {
            if (!TryGetString(args, "jobId", out var id) || id.Length is 0 or > 96)
                return McpToolResult.Fail("invalid_job", "Use a jobId returned by get_active_context.");
            tracked = LauncherRuntime.Jobs.Get(id);
            if (tracked is null)
                return McpToolResult.Fail("job_not_found", "This process has no record of that job.");
            long deadline = Environment.TickCount64 + wait;
            while (tracked.IsRunning)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                await Task.Delay((int)Math.Min(remaining, 125), token).ConfigureAwait(false);
            }
        }

        var settings = LauncherSettingsStore.Load(persistMigration: false);
        string repo = settings.Ui.SelectedRepo;
        string version = settings.Ui.SelectedVersion;
        var port = settings.FindInstalled(repo);
        bool installed = !string.IsNullOrWhiteSpace(version) && LauncherInstalledBuilds.IsVersionInstalled(repo, version);
        bool registered = port is not null && !string.IsNullOrWhiteSpace(port.Exe) &&
            !string.IsNullOrWhiteSpace(port.PortDir) && File.Exists(Path.Combine(port.PortDir, port.Exe));
        var jobs = new JsonArray();
        foreach (var job in tracked is null ? LauncherRuntime.Jobs.Recent() : new[] { tracked })
        {
            var snapshot = job.Snapshot();
            jobs.Add(new JsonObject
            {
                ["jobId"] = snapshot.Id, ["kind"] = snapshot.Kind,
                ["repoId"] = LauncherProtocol.IsSafeRepoId(snapshot.Repo) ? snapshot.Repo : null,
                ["state"] = snapshot.State.ToString().ToLowerInvariant(),
                ["progressPercent"] = snapshot.Progress.Percent is >= 0 and <= 100 ? snapshot.Progress.Percent : null,
                ["startedUtc"] = snapshot.StartedAt.ToUniversalTime().ToString("O")
            });
        }
        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true, ["localTime"] = DateTimeOffset.Now.ToString("O"),
            ["repoId"] = repo, ["version"] = version,
            ["installedVersion"] = installed ? version : registered ? port!.Version : null,
            ["selectedVersionInstalled"] = installed || (registered && string.Equals(port!.Version, version, StringComparison.OrdinalIgnoreCase)),
            ["launchParamsSource"] = settings.HasRepoParamsOverride(repo) ? "override" : "global",
            ["jobs"] = jobs, ["jobScope"] = "current_process", ["ui"] = null
        });
    }
}
