using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchOptionalExtras(
    LauncherUpdateCoordinator updates, LaunchExtraChoices choices, Func<LauncherSettings> read,
    LauncherText strings,
    Func<bool> current, Func<IReadOnlyList<PendingRepositoryExtra>, string, CancellationToken, Task<RepositoryExtrasSelection?>> choose,
    Func<IDisposable> batch, Action<string> hintChanged, Action<string> stage, Action stop,
    Func<string, Task> warn, Action<IReadOnlyList<ModMigrationSummary>> report)
{
    internal static bool FirstUse(LauncherSettings settings, InstalledPort installed) => !installed.IsAdopted &&
        !string.Equals(installed.PortDir, settings.Stats.LastLaunchedDirectory(installed.Repo), StringComparison.OrdinalIgnoreCase);

    internal async Task<bool> EnsureAsync(int generation, LauncherJob job, InstalledPort installed, string repo,
        RepositoryVersion version, VersionContractContext context, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyDictionary<string, string> contractEnvironment, CancellationToken token, InstalledBuild? deployment)
    {
        bool Active()
        {
            token.ThrowIfCancellationRequested();
            return current();
        }
        if (!Active()) return false;
        choices.Begin(generation);

        var settings = read();
        var build = deployment ?? await Task.Run(() => LauncherInstalledBuilds.Load().FirstOrDefault(item =>
            LauncherRepositoryInstall.Same(item.Repo, repo) && LauncherRepositoryInstall.Same(item.Version, installed.Version)
            && LauncherRepositoryInstall.Same(item.Directory, installed.PortDir)), token);
        if (!Active()) return false;
        var scope = choices.ForBuild(installed.Version, build?.BuildId ?? "", deployment is null);
        var options = new OptionalExtraBatch(updates, scope, strings, read, installed, version, context);
        var pending = await options.ScanAsync(settings, resolved, build, job, token, current, deploying: deployment != null);
        if (!Active()) return false;
        if (pending.Count == 0) return true;
        IReadOnlyList<PendingRepositoryExtra> toInstall;
        IReadOnlyList<PendingRepositoryExtra>? rememberSelected = null;
        IReadOnlyList<PendingRepositoryExtra>? rememberUnselected = null;
        var chosen = scope.Restore(settings, repo, pending, strings.Language);
        if (chosen != null)
        {
            toInstall = pending.Where(item => chosen.Contains(item.Extra.Id)).ToArray();
            foreach (var item in pending.Where(item => !chosen.Contains(item.Extra.Id))) scope.Skip(repo, item.Extra.Id);
            job.Log($"可选组件：沿用 {installed.Version} {build?.BuildId} 的勾选（装 {toInstall.Count} / 跳过 {pending.Count - toInstall.Count}）");
        }
        else
        {
            RepositoryExtrasSelection? selection;
            try { selection = await choose(pending, $"{repo} · {version.DisplayName} {build?.BuildId}", token); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                if (!Active()) return false;
                LauncherLog.Write("extras", $"可选组件弹窗未能打开：{error.Message}");
                job.Log($"可选组件弹窗未能打开（{error.Message}），本次暂时跳过安装", "warn");
                foreach (var item in pending) scope.Skip(repo, item.Extra.Id);
                return true;
            }
            if (!Active()) return false;
            if (selection is null) return true;
            if (selection.Action == RepositoryExtrasDialogAction.SkipAllTemporary)
            {
                foreach (PendingRepositoryExtra item in pending)
                {
                    scope.Skip(repo, item.Extra.Id);
                    job.Log($"可选文件 {item.Extra.Id}：用户选择暂时跳过，本次继续启动", "info");
                }
                return true;
            }

            if (selection.Unselected.Count > 0)
            {
                foreach (PendingRepositoryExtra item in selection.Unselected)
                {
                    scope.Skip(repo, item.Extra.Id);
                    job.Log($"可选文件 {item.Extra.Id}：用户取消勾选，本次跳过安装", "info");
                }
            }

            toInstall = selection.Selected;

            if (selection.RememberChoice)
            {
                rememberSelected = selection.Selected;
                rememberUnselected = selection.Unselected;
            }
        }

        if (!await options.TargetsValidAsync(toInstall, token))
        {
            if (!Active()) return false;
            job.Log("可选文件目标与必需文件目标冲突，已停止安装以避免覆盖文件", "error");
            if (chosen != null && !scope.ClearRememberedExtraChoice(repo))
                job.Log("无法清除冲突选择，请在仓库设置里重新应用", "warn");
            return false;
        }
        if (!Active()) return false;
        if (rememberSelected is not null && rememberUnselected is not null)
        {
            if (scope.RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
            else
                job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
        }

        if (!Active()) return false;
        if (toInstall.Count == 0) return true;
        using var unifiedBatch = batch();
        try
        {
            var (hint, warnings) = await options.InstallAsync(job, toInstall, contractEnvironment, current, message =>
            {
                if (current()) stage(message);
                job.Log(message);
            }, token);
            if (!Active()) return false;
            if (hint != null) hintChanged(hint);
            if (warnings != null && Active())
            {
                job.Log(warnings, "warn");
                await warn(warnings);
            }
            return Active();
        }
        finally
        {
            try { if (current()) stop(); }
            finally { if (options.Mods is { Transfers.Count: > 0 } mods) report(mods.Transfers); }
        }
    }
}
