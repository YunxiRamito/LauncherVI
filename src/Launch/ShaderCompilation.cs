using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal static class ShaderCompilation
{
    internal const double VerifyBandEnd = 30;
    internal const double ShaderBandEnd = 95;

    internal static async Task<PrecompileOutcome> RunAsync(LauncherJob job, OperationReports reports, LauncherAdapter? adapter,
        LauncherSettings settings, InstalledPort installed, WindowSettings access, RepositoryVersion? version, RepositoryCatalog? catalog,
        GameDirectoryAccess gamePaths, LaunchSettingsWrites writes, LauncherUpdateCoordinator updates,
        string title, Func<bool> visible, Action<string> captionChanged, Func<PrecompileProgress, string> present,
        Func<PrecompilePlan, GpuAdapter?, CancellationToken, Task> prepareHeap,
        Func<LauncherPrecompile.PrecompileRunResult, Task> fail, CancellationToken token)
    {
        string repo = installed.Repo;
        var completion = new PrecompileCommit(access, settings, installed);
        bool current() => visible() && completion.Current;
        token.ThrowIfCancellationRequested();
        if (!current()) return PrecompileOutcome.Aborted;
        job.SetProgress(VerifyBandEnd, "编译着色器");

        var warmup = ShaderWarmup.Prepare(job, adapter, settings, installed, version,
            catalog, gamePaths, writes, out string? caption);
        if (warmup is null)
        {
            if (caption is not null) captionChanged(caption);
            return PrecompileOutcome.Skipped;
        }
        var contract = warmup.Contract;
        double band = ShaderBandEnd - VerifyBandEnd;
        var stageStartedAt = DateTime.UtcNow;

        using var shaderTask = updates.Track("shader", title,
            $"{repo} {installed.Version}", isUpdate: false, parent: token);
        using var shaderCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, shaderTask.Token);
        token = shaderCancellation.Token;
        using var session = new ShaderSession(current, token);
        var progress = new Progress<PrecompileProgress>(value =>
        {
            if (!session.Active) return;
            double percent = VerifyBandEnd + band * Math.Clamp(value.Percent, 0, 100) / 100;
            string text = present(value);
            if (!session.Active) return;
            shaderTask.ReportStatus(text, value.Percent);
            job.SetProgress(percent, "编译着色器", text);

        });

        if (contract is not null && LauncherLarpLaunch.IsPackage(contract.Exe))
        {
            var larpGpu = LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect());
            await prepareHeap(contract, larpGpu, token)
                .ConfigureAwait(true);
        }

        // 日志模式：预编译进程自己开命令行窗口，输出直接给它，不再拉到启动器面板里。
        var precompileResult = await warmup.RunAsync(job, adapter, settings, installed, stageStartedAt,
            gamePaths, completion, progress, session, token).ConfigureAwait(true);
        session.Check();
        var outcome = ShaderOutcome.Resolve(precompileResult.Ok, contract?.RequireBeforeLaunch == true, token);
        if (!precompileResult.Ok)
        {
            string error = precompileResult.Error;
            shaderTask.Complete(false, error);
            if (token.IsCancellationRequested)
                return PrecompileOutcome.Aborted;
            // 预编译是优化而不是启动前置条件：默认记 warn 并继续启动游戏，不把「已预热」写进状态；
            // 只有契约显式声明 requireBeforeLaunch=true 时才拦住启动。
            if (outcome == PrecompileOutcome.Aborted)
            {
                await fail(precompileResult);
                return PrecompileOutcome.Aborted;
            }
            // An optional compiler failure does not consume a subsequent launch failure.
            if (session.Active)
                reports.ReportLaunchFailure("precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, repo: repo,
                    operation: "Optional",
                    elapsedSeconds: (DateTime.UtcNow - stageStartedAt).TotalSeconds);
            job.Log($"预编译未完成（{error}），本次跳过预编译并继续启动游戏（下次启动会自动重试）", "warn");
        }
        else shaderTask.Complete();
        return outcome;
    }
}
