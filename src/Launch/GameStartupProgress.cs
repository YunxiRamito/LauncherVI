using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class GameStartupProgress(double bandStart, TimeProvider clock, string? repo = null, string? language = null)
{
    internal sealed record Update(string? Highlight, bool Pipeline, int Current, int Total,
        int? Minutes, double? Overall, double? Measured);

    private readonly object _gate = new();
    private readonly EngineHookProgress? _engineHook = LauncherPortRegistry.IsEngineHook(repo)
        ? new(new PrecompileText(language)) : null;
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
            if (_engineHook != null && line.Contains("[boot]", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("INFO", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (string marker in StartupHighlights)
            {
                if (!line.Contains(marker, StringComparison.OrdinalIgnoreCase)) continue;
                string caption = line.Length > 90 ? line[..90] + "…" : line;
                return new(caption, false, 0, 0, null, Gate(caption, null), null);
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
