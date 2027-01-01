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
        Func<LauncherPrecompile.PrecompileRunResult, Task> fail, Action<Action?> showSkip, CancellationToken token)
    {
        string repo = installed.Repo;
        var words = PrecompileText.FromSettings(settings.Ui.Language);
        var completion = new PrecompileCommit(access, settings, installed);
        bool current() => visible() && completion.Current;
        token.ThrowIfCancellationRequested();
        if (!current()) return PrecompileOutcome.Aborted;
        job.SetProgress(VerifyBandEnd, title);
        if (token.IsCancellationRequested || !current()) return PrecompileOutcome.Aborted;

        var warmup = ShaderWarmup.Prepare(job, adapter, settings, installed, version,
            catalog, gamePaths, writes, out string? caption, out string? blockError);
        token.ThrowIfCancellationRequested();
        if (!current()) return PrecompileOutcome.Aborted;
        if (warmup is null)
        {
            if (blockError is not null)
            {
                await fail(new(false, blockError, string.Empty, null));
                return PrecompileOutcome.Aborted;
            }
            if (caption is not null) captionChanged(caption);
            return PrecompileOutcome.Skipped;
        }
        var contract = warmup.Contract;
        double band = ShaderBandEnd - VerifyBandEnd;
        var stageStartedAt = DateTime.UtcNow;

        using var shaderTask = updates.Track("shader", title,
            $"{repo} {installed.Version}", isUpdate: false, parent: token);
        bool required = ShaderWarmup.RequiresContract(version, installed) || contract?.RequireBeforeLaunch == true;
        using var shaderCancellation = new ShaderCancellation(token, shaderTask.Token, required);
        token = shaderCancellation.Token;
        LauncherPrecompile.PrecompileRunResult precompileResult;
        // Stop accepting queued progress before showing an error or notifying task observers.
        using (var session = new ShaderSession(current, token))
        {
            var progress = new Progress<PrecompileProgress>(value =>
            {
                if (!session.Active) return;
                double percent = VerifyBandEnd + band * Math.Clamp(value.Percent, 0, 100) / 100;
                string text = present(value);
                if (!session.Active) return;
                shaderTask.ReportStatus(text, value.Percent);
                if (session.Active) job.SetProgress(percent, value.Weighted ? words.Preparing : title, text);
            });

            if (contract is not null && LauncherLarpLaunch.IsPackage(contract.Exe))
            {
                var larpGpu = LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect());
                await prepareHeap(contract, larpGpu, token)
                    .ConfigureAwait(true);
            }

            session.Check();
            try
            {
                if (!required) showSkip(shaderCancellation.Skip);
                precompileResult = await warmup.RunAsync(job, adapter, settings, installed, stageStartedAt,
                    gamePaths, completion, progress, session, token).ConfigureAwait(true);
                session.Check();
            }
            catch (OperationCanceledException) when (shaderCancellation.CanContinue && current())
            {
                string skipped = words.Pick("已跳过本次预编译", "已跳過本次預先編譯",
                    "Precompilation skipped for this launch", "今回の事前コンパイルをスキップしました");
                if (!shaderTask.TrySkip(skipped) || !shaderCancellation.CanContinue || !current()) throw;
                job.Log(skipped);
                captionChanged(skipped);
                return PrecompileOutcome.SkippedByUser;
            }
            finally
            {
                if (!required) showSkip(null);
            }
        }
        if (precompileResult.Cancelled)
        {
            shaderTask.Cancelled(precompileResult.Error);
            job.Finish(LauncherJobState.Cancelled);
            return PrecompileOutcome.Aborted;
        }
        var outcome = ShaderOutcome.Resolve(precompileResult.Ok, contract?.RequireBeforeLaunch == true, token);
        if (!precompileResult.Ok)
        {
            string error = precompileResult.Error;
            shaderTask.Complete(false, error);
            if (token.IsCancellationRequested || !current())
                return PrecompileOutcome.Aborted;
            // 预编译是优化而不是启动前置条件：默认记 warn 并继续启动游戏，不把「已预热」写进状态；
            // 只有契约显式声明 requireBeforeLaunch=true 时才拦住启动。
            if (outcome == PrecompileOutcome.Aborted)
            {
                await fail(precompileResult);
                return PrecompileOutcome.Aborted;
            }
            // An optional compiler failure does not consume a subsequent launch failure.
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
