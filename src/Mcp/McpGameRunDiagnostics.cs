using System.Globalization;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

/// <summary>
/// Projects the consent-free personal run history into a bounded, model-safe
/// diagnostic summary. It intentionally contains no paths, command lines,
/// process ids, account data or raw log text.
/// </summary>
internal static class McpGameRunDiagnostics
{
    private const int RecentLimit = 5;

    internal static JsonObject Build(PersonalRunHistory history, string? evidenceReport,
        DateTimeOffset now)
    {
        var runs = history.Runs
            .OrderByDescending(run => run.Ended)
            .Take(RecentLimit)
            .Select(ProjectRun)
            .ToArray();
        var result = new JsonObject
        {
            ["ok"] = true,
            ["available"] = runs.Length > 0,
            ["historyLimit"] = PersonalRunHistory.Limit,
            ["recentRuns"] = new JsonArray(runs),
            ["capturedAt"] = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["hint"] = runs.Length == 0
                ? "没有可用的本机运行记录。请从启动器启动一次游戏后再检查。"
                : "运行记录只说明启动器观察到的进程结果，不能单独证明游戏已进入画面或 Mod 已加载。"
        };

        if (history.Runs.OrderByDescending(run => run.Ended).FirstOrDefault() is { } latest)
        {
            var latestObject = ProjectRun(latest);
            if (!string.IsNullOrWhiteSpace(evidenceReport))
            {
                latestObject["evidence"] = evidenceReport;
                latestObject["evidenceSource"] = "launcher-port-log";
            }
            else
            {
                latestObject["evidence"] = null;
                latestObject["evidenceSource"] = "none-for-this-run";
            }
            result["latestRun"] = latestObject;
        }

        return result;
    }

    private static JsonObject ProjectRun(PersonalRun run)
    {
        uint code = unchecked((uint)run.ExitCode);
        string phase = run.Forced ? "forced_stop" : run.BeforeWindow ? "before_window" :
            run.ExitCode == 0 ? "normal" : "exited_with_error";
        var output = new JsonObject
        {
            ["runId"] = run.Id.ToString("N"),
            ["repository"] = run.Repo,
            ["build"] = run.Build,
            ["endedAt"] = run.Ended.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["seconds"] = run.Seconds,
            ["exitCode"] = run.ExitCode,
            ["exitCodeHex"] = $"0x{code:X8}",
            ["phase"] = phase,
            ["forced"] = run.Forced,
            ["beforeWindow"] = run.BeforeWindow,
        };
        if (run.Metrics is { } metrics)
        {
            output["metrics"] = new JsonObject
            {
                ["fps"] = metrics.Fps,
                ["presentedFps"] = metrics.Presented,
                ["low1Fps"] = metrics.Low,
                ["vramGb"] = metrics.Vram,
                ["memoryGb"] = metrics.Memory,
                ["stutterPercent"] = metrics.Stutter,
                ["earlyFps"] = metrics.Early,
                ["lateFps"] = metrics.Late,
                ["resolution"] = metrics.Resolution,
                ["upscaler"] = metrics.Upscaler,
                ["frameGeneration"] = metrics.FrameGeneration,
                ["samplingSeconds"] = metrics.SamplingSeconds,
            };
        }
        return output;
    }
}
