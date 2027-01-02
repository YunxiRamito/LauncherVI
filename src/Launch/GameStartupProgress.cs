using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class GameStartupProgress(double bandStart, TimeProvider clock, string? repo = null, string? language = null)
{
    internal sealed record Update(string? Highlight, bool Pipeline, int Current, int Total,
        int? Minutes, double? Overall, double? Measured, bool NativePreparation = false);

    private readonly object _gate = new();
    private readonly EngineHookProgress? _engineHook = LauncherPortRegistry.IsEngineHook(repo)
        ? new(new PrecompileText(language)) : null;
    private readonly bool _darner = string.Equals(repo, "TrustNo1/Darner", StringComparison.OrdinalIgnoreCase);
    private bool _darnerStep;
    private string? _lastKey;
    private long _changedAt;
    private int _peak;

    private static readonly string[] StartupHighlights =
    [
        "D3D12 device ready",
        "running without DLSS",
        "no NVIDIA files",
        "Shaders preloaded in",
        "Starting the game",
        "error:",
        "cannot",
        "failed",
    ];

    internal Update? Read(string line)
    {
        lock (_gate)
        {
            if (_darner && (line.StartsWith("step ", StringComparison.Ordinal) || line == "steps done"))
                return DarnerProgress(line);
            // The wrapper and its workers can interleave unrelated logs. Keep
            // the measured card until the step ends, unless preparation fails.
            if (_darnerStep && !line.StartsWith("failed:", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("error:", StringComparison.OrdinalIgnoreCase)) return null;
            if (_engineHook != null && line.Contains("[boot]", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("INFO", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (string marker in StartupHighlights)
            {
                if (!line.Contains(marker, StringComparison.OrdinalIgnoreCase)) continue;
                string caption = line.Length > 90 ? line[..90] + "…" : line;
                bool preparation = _darnerStep;
                _darnerStep = false;
                return new(caption, false, 0, 0, null, Gate(caption, null), null, NativePreparation: preparation);
            }
            if (_engineHook != null)
            {
                if (_engineHook.Read(line) is not { } stage) return null;
                return new(stage.Note, false, 0, 0, null, Gate(stage.Note, stage.Percent), stage.Percent);
            }
            if (LauncherPrecompileParsing.ParseLarpQueued(line) is { } queued)
            {
                _peak = Math.Max(_peak, queued.Queued);
                return new(null, true, 0, _peak, null, Gate($"larp-pipeline 0/{_peak}", null), 0);
            }
            if (LauncherPrecompileParsing.ParseLarpBeingMade(line) is { } remaining)
            {
                _peak = Math.Max(_peak, remaining);
                if (_peak > 0)
                {
                    int done = _peak - remaining;
                    double percent = done * 100.0 / _peak;
                    return new(null, true, done, _peak, null, Gate($"larp-pipeline {done}/{_peak}", percent), percent);
                }
            }
            if (LauncherPrecompileParsing.ParsePipelines(line) is { } pipeline)
                return new(null, true, pipeline.Done, pipeline.Total, pipeline.MinutesLeft,
                    Gate($"pipeline {pipeline.Done}/{pipeline.Total}", pipeline.Percent),
                    LaunchProgressPresentation.StagePercent(pipeline.Done, pipeline.Total));

            var progress = LauncherPrecompileParsing.ParseProgress(line);
            var counts = LauncherPrecompileParsing.ParseCounts(line);
            if (progress == null && counts == null) return null;
            string key = counts is { } pair ? $"{pair.Current}/{pair.Total}" : "starting";
            return new(null, false, counts?.Current ?? 0, counts?.Total ?? 0, null,
                Gate(key, progress?.Percent),
                counts is { } c ? LaunchProgressPresentation.StagePercent(c.Current, c.Total) : null);
        }
    }

    // Darner forwards the native preparation window's stdout. A finished step
    // can be followed by another step, a retry or a user cancellation.
    private Update? DarnerProgress(string line)
    {
        var text = new PrecompileText(language);
        if (line == "steps done")
        {
            if (!_darnerStep) return null;
            _darnerStep = false;
            return new(text.Pick("Darner 正在准备启动", "Darner 正在準備啟動",
                "Preparing to start Darner", "Darner の起動を準備中"), false, 0, 0, null, null, null, NativePreparation: true);
        }
        if (DarnerPreparationStep.Parse(line) is not { } step) return null;
        var (pipeline, done, work, current, total) = step;
        _darnerStep = true;
        string caption = pipeline
            ? text.Pick("Darner 正在预热图形管线", "Darner 正在預熱圖形管線",
                "Warming up Darner pipelines", "Darner のパイプラインを準備中")
            : text.Pick("Darner 正在编译着色器", "Darner 正在編譯著色器",
                "Compiling Darner shaders", "Darner のシェーダーをコンパイル中");
        if (total > 0) caption += $" · {current}/{total}";
        double? percent = LaunchProgressPresentation.StagePercent(done, work);
        return new(caption, pipeline, current, total, null, Gate(line, percent), percent, NativePreparation: true);
    }

    private double? Gate(string key, double? percent)
    {
        long now = clock.GetTimestamp();
        if (_lastKey != key)
        {
            _lastKey = key;
            _changedAt = now;
        }
        else if (clock.GetElapsedTime(_changedAt, now).TotalSeconds > 4) return null;
        return percent is double value ? bandStart + Math.Clamp(value, 0, 100) * (99 - bandStart) / 100 : bandStart + 1;
    }
}
