using System.Globalization;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchMemory(LauncherJob job, LauncherText text, Func<CancellationToken, string?, Task> clean,
    Action<string> warn, Func<SystemMemoryHeadroom?> readMemory)
{
    internal static async Task CleanAsync(MemoryCleanupMode mode, CancellationToken token, Action starting, Action resume)
    {
        bool started = false;
        var result = await LauncherMemoryCleanup.BeforeGameAsync(mode, token, onStarting: () =>
        {
            started = true;
            starting();
        });
        token.ThrowIfCancellationRequested();
        if (!started) return;
        LauncherLog.Write("launch", $"System memory cleanup (working sets + standby list): {result}");
        resume();
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _cleaned;
    private bool _warned;

    internal Task CheckBeforeCompileAsync(CancellationToken token) => PrepareAsync(false, null, token);
    internal Task BeforeGameAsync(string nextStageText, CancellationToken token) => PrepareAsync(true, nextStageText, token);

    private async Task PrepareAsync(bool launch, string? nextStageText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _gate.WaitAsync(token).ConfigureAwait(true);
        try
        {
            await PrepareCoreAsync(launch, nextStageText, token).ConfigureAwait(true);
        }
        finally { _gate.Release(); }
    }

    private async Task PrepareCoreAsync(bool launch, string? nextStageText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (launch && !_cleaned)
        {
            await clean(token, nextStageText).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            _cleaned = true;
        }
        if (_warned) return;
        var sample = readMemory();
        token.ThrowIfCancellationRequested();
        var level = LauncherMemoryCleanup.EvaluateMemoryHeadroom(sample);
        if (level == MemoryHeadroomLevel.Healthy || sample is not { } mem)
            return;
        string stageLabel = launch ? "launch" : "precompile";
        string availPhys = LauncherMemoryCleanup.FormatGiB(mem.AvailablePhysicalBytes);
        string availCommit = LauncherMemoryCleanup.FormatGiB(mem.AvailablePageFileBytes);
        string totalPhys = LauncherMemoryCleanup.FormatGiB(mem.TotalPhysicalBytes);
        string formatKey = level == MemoryHeadroomLevel.Critical
            ? "memoryLowCriticalFormat"
            : "memoryLowWarningFormat";
        string detail = string.Format(CultureInfo.CurrentCulture, text.Get(formatKey), availPhys, availCommit);
        job.Log($"[{stageLabel}] {detail}（总物理内存 {totalPhys} GiB）", "warn");
        LauncherLog.Write("launch",
            $"Low memory headroom ({level}) before {stageLabel}: availPhys={availPhys} GiB, availCommit={availCommit} GiB, totalPhys={totalPhys} GiB");
        token.ThrowIfCancellationRequested();
        _warned = true;
        warn(detail);
    }

}
