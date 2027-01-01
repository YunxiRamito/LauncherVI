namespace LauncherVI.Engine;

internal sealed class ShaderMaintenance(Func<LauncherSettings, IReadOnlyList<string>> roots,
    Func<LauncherSettings, string> saves)
{
    internal bool Clearing { get; private set; }

    internal readonly record struct Outcome(string Status, string? MessageKey = null,
        LauncherShaderCleanup.Result? Cleanup = null, bool Saved = false);

    internal async Task<Outcome> ClearAsync(LauncherPortOperation ports, Func<LauncherSettings> read,
        Func<Func<LauncherSettings, bool>, Action<LauncherSettings, LauncherSettings>, bool> commit,
        string? expectedRepo, Func<bool> allowed, Func<bool> inUse, Action<bool> showBusy,
        Func<ShaderCleanupPlan, Task<bool>> confirm, CancellationToken token)
    {
        Outcome changed = new("target_changed", "aiActionFailed");
        Outcome busy = new("operation_failed", "shaderCleanupBusy");
        bool Authorized() => !token.IsCancellationRequested && allowed();
        using var lease = ports.TryEnter();
        if (lease == null || Clearing || Active || inUse()) return busy;
        var settings = read();
        string repo = settings.Ui.SelectedRepo;
        if (expectedRepo != null && !string.Equals(expectedRepo, repo, StringComparison.OrdinalIgnoreCase))
            return changed;
        if (!Authorized()) return new("cancelled");
        if (string.IsNullOrWhiteSpace(repo)) return new("operation_failed", "precompileNoRepo");
        if (repo.Equals(LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase))
            return new("operation_failed", "precompileLocalUnsupported");

        Clearing = true;
        try
        {
            showBusy(true);
            var plan = await ShaderCleanupPlan.CreateAsync(settings);
            if (!Authorized()) return new("cancelled");
            if (settings != read() || plan.Active.Repo != repo) return changed;
            if (!await confirm(plan) || !Authorized()) return new("cancelled");
            if (inUse() || Active) return busy;
            bool Current() => Authorized() && !inUse() && !Active;
            if (await plan.ClearIfCurrentAsync(settings, read, Current) is not { } result) return changed;
            bool saved = plan.InvalidateMarks(commit);
            LauncherLog.Write("precompile", $"{repo}: shader cleanup files={result.Files} bytes={result.Bytes} failed={result.Failed}");
            string status = !saved || result.Failed != 0 ? "operation_failed" :
                result.Files == 0 ? "unchanged" : "completed";
            return new(status, Cleanup: result, Saved: saved);
        }
        finally
        {
            Clearing = false;
            showBusy(false);
        }
    }

    private int _active;
    internal bool Active => Volatile.Read(ref _active) != 0;

    internal async Task<bool> RunAsync(string trigger, LauncherSettings settings, Func<bool> busy,
        Func<bool> portBusy, CancellationToken stop)
    {
        if (stop.IsCancellationRequested || !settings.Precompile.AutoPruneCache || busy() ||
            Interlocked.Exchange(ref _active, 1) != 0) return false;
        try
        {
            int limitGb = Math.Clamp(settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : settings.Precompile.AutoPruneMaxGb, 1, 200);
            string[] protect = [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.GameDir,
                settings.EffectivePortsDir, LauncherPaths.SaveRootDir,
                .. (string.IsNullOrWhiteSpace(settings.Ui.SelectedRepo) ? [] : new[] { saves(settings) }),
                .. settings.Installed.Values.Select(port => port.PortDir)];
            var snapshot = new LauncherSettings { ShaderRoot = settings.ShaderRoot };
            foreach (var (repo, port) in settings.Installed)
                snapshot.Installed[repo] = new InstalledPort { Version = port.Version };
            var paths = await Task.Run(() => roots(snapshot), stop);
            if (stop.IsCancellationRequested || busy()) return false;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            bool Interrupted() => cancel.IsCancellationRequested || portBusy();
            var pruning = Task.Run(() => LauncherShaderCleanup.PruneOldest(paths, limitGb * 1024L * 1024 * 1024,
                protect, Interrupted), stop);
            try
            {
                while (!pruning.IsCompleted && !cancel.IsCancellationRequested)
                {
                    if (await Task.WhenAny(pruning, Task.Delay(50, stop)) == pruning) break;
                    if (!stop.IsCancellationRequested && busy()) cancel.Cancel();
                }
            }
            finally
            {
                if (!pruning.IsCompleted) cancel.Cancel();
                await pruning;
            }
            var result = await pruning;
            if (result.Files == 0 && result.Failed == 0) return false;
            LauncherLog.Write("precompile",
                $"自动清理旧着色器（{trigger}，上限 {limitGb} GB）：清理 {result.Files} 个文件，释放 {LauncherPaths.FormatBytes(result.FreedBytes)}，剩余 {LauncherPaths.FormatBytes(result.RemainingBytes)}（前 {LauncherPaths.FormatBytes(result.TotalBeforeBytes)}，失败 {result.Failed}）");
            return !stop.IsCancellationRequested;
        }
        finally { Volatile.Write(ref _active, 0); }
    }
}
