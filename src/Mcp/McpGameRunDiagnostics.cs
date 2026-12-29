using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        DateTimeOffset now, string evidenceSource = "launcher-port-log")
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
            if (evidenceReport is { Length: > 0 and <= 112 } && !Sensitive(evidenceReport) &&
                Regex.IsMatch(evidenceReport, @"\A(?:崩溃点：)?[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\+0x[0-9a-fA-F]{1,16}\z") &&
                evidenceSource is "launcher-port-log" or "windows_application_error" or "game_crashes_log")
            {
                latestObject["evidence"] = evidenceReport;
                latestObject["evidenceSource"] = evidenceSource;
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

    // Treat history as an untrusted file even though the normal writer only stores
    // public labels. A corrupted metric must not become a path, token or instruction.
    internal static bool Sensitive(string value) => Regex.IsMatch(value,
        @"(?:sk-|gh[pousr]_|github_pat_|cfat_|vqa_|eyJ|AIza|secret|password|token|[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? Label(string? value, bool repository = false)
    {
        if (value is not { Length: > 0 and <= 160 } || Sensitive(value) ||
            value.Contains("..", StringComparison.Ordinal)) return null;
        string pattern = repository ? @"\A[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)?\z"
            : @"\A[A-Za-z0-9][A-Za-z0-9._+()-]{0,119}\z";
        return Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant) ? value : null;
    }

    internal static JsonObject ProjectRun(PersonalRun run)
    {
        uint code = unchecked((uint)run.ExitCode);
        string phase = run.Forced ? "forced_stop" : run.BeforeWindow ? "before_window" :
            run.ExitCode == 0 ? "normal" : "exited_with_error";
        var output = new JsonObject
        {
            ["runId"] = run.Id.ToString("N"),
            ["repository"] = Label(run.Repo, repository: true),
            ["build"] = Label(run.Build),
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
            static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;
            output["metrics"] = new JsonObject
            {
                ["fps"] = Finite(metrics.Fps),
                ["presentedFps"] = Finite(metrics.Presented),
                ["low1Fps"] = Finite(metrics.Low),
                ["vramGb"] = Finite(metrics.Vram),
                ["memoryGb"] = Finite(metrics.Memory),
                ["stutterPercent"] = Finite(metrics.Stutter),
                ["earlyFps"] = Finite(metrics.Early),
                ["lateFps"] = Finite(metrics.Late),
                ["resolution"] = Label(metrics.Resolution),
                ["upscaler"] = Label(metrics.Upscaler),
                ["frameGeneration"] = Label(metrics.FrameGeneration),
                ["samplingSeconds"] = metrics.SamplingSeconds,
            };
        }
        return output;
    }
}
