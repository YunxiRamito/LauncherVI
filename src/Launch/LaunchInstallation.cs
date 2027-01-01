using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal delegate void InstallFailureReport(string stage, string? detail = null, Exception? error = null,
    string? operation = null, RepositoryDownloadTrace? download = null);

internal sealed class LaunchInstallation(WindowSettings _settingsSession, RepositoryAccess _repositories,
    LauncherUpdateCoordinator _updateCoordinator, ShaderPreflight _shaderPreflight, LauncherText _text,
    Func<string, string, RepositoryVersion?> VersionFor, Func<string?> accessToken)
{
    internal async Task<InstalledPort?> EnsureAsync(LauncherJob job, string repo, string wanted,
        CancellationToken token, Action onDeployment, Func<bool> current,
        LaunchSelectionGuard guard, Func<string, RepositoryProgress> beginProgress,
        Func<IDisposable> beginBatch, Action<string> onDownload, Action verifiedProgress, Action<InstalledPort> adopt,
        Func<InstalledPort, InstalledBuild?, Task<bool>> extras, InstallFailureReport report,
        Func<RepositoryInstallResult, string> describe, Func<string, (string Repo, string Version)?, Task> fail,
        bool select = true)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        var settings = _settingsSession.Current;
        var installed = settings.FindInstalled(repo);
        string targetVersion = wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty;
        var download = new RepositoryDownloadTrace(VersionFor(repo, targetVersion)?.Name);
        // An explicit online download can repair a missing executable even if the port is still registered.
        var decision = InstallPolicy.For(!select || LaunchRequest.Deployment(installed, wanted) is not null,
            VersionFor(repo, targetVersion) is { Retired: true }, installed?.IsAdopted == true);
        if (decision == InstallDecision.Ready) return installed;
        if (decision != InstallDecision.Install)
        {
            using var check = _updateCoordinator.Track("verify", _text.Get("launchVerifying"),
                $"{repo} {targetVersion}", isUpdate: false, canCancel: false, parent: token);
            var verified = await _repositories.Registration.VerifyCurrentAsync(
                _repositories.Current, installed!, repo, targetVersion, token);
            check.Complete(verified is not null, verified is null ? _text.Get("taskCenterVerifyFailed") : null);
            token.ThrowIfCancellationRequested();
            if (!current()) return null;
            if (verified is not null) return verified;
            if (decision == InstallDecision.VerifyOnly)
            {
                const string localInvalid = "已下架版本的本地文件未通过校验，无法启动。请重新选择仓库版本或重新安装。";
                report("deploy-install", localInvalid, operation: "NoVersion", download: download);
                job.Log(localInvalid, "error");
                await fail(localInvalid, null).ConfigureAwait(true);
                return null;
            }
            // A damaged imported executable may still be repaired from the catalog.
            wanted = targetVersion;
        }

        // A same-version repair also follows the deployment / one-click setting.
        onDeployment();
        var progress = beginProgress(_text.Get(LaunchRequest.Deployment(installed, wanted) ?? "launchDeployNow"));
        var deployment = await LaunchDeployment.InstallAsync(job, repo, wanted, settings, guard.Saved, _settingsSession,
            _repositories, _updateCoordinator, _text, download, progress, accessToken,
            beginBatch, onDownload, async error =>
            {
                report("deploy-catalog", error: error,
                    operation: error is OperationCanceledException ? "Timeout" : null, download: download);
                await fail(error.Message, null).ConfigureAwait(true);
            }, error => report("deploy-download", error: error, operation: "Timeout",
                download: download), token, select, current);
        if (deployment is null || !current()) return null;
        var (result, registered, local, deploymentCancelled) = deployment;
        if (!result.Ok)
        {
            if (result.Failure != RepositoryInstallFailure.Settings) token.ThrowIfCancellationRequested();
            string stage = result.Failure is RepositoryInstallFailure.Network or RepositoryInstallFailure.Quota
                or RepositoryInstallFailure.Authorization ? "deploy-download" : "deploy-install";
            if (result.Failure != RepositoryInstallFailure.MirrorQuota)
                report(stage, result.Message, error: result.Cause, operation: result.Failure.ToString(), download: download);
            job.Log(result.Message, "error");
            await fail(describe(result), result.PublicDownload404)
                .ConfigureAwait(true);
            return null;
        }

        if (local) token.ThrowIfCancellationRequested();
        if (!token.IsCancellationRequested && !deploymentCancelled)
        {
            verifiedProgress();
            job.SetProgress(ShaderCompilation.VerifyBandEnd, "校验通过", result.Build?.Directory ?? string.Empty);
        }

        var port = registered ?? throw new IOException("仓库安装登记未完成");
        settings = _settingsSession.Current;
        var target = LaunchTarget.From(port);
        if (!target.Matches(settings.FindInstalled(repo)) ||
            select && (settings.Ui.SelectedRepo, settings.Ui.SelectedVersion) != (repo, port.Version))
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }
        // 更新版本后按契约与本地已有缓存判断是否可直接复用，避免无谓提示重跑着色器。
        bool unsupported = VersionFor(repo, port.Version) is { ShaderCache.Supported: false };
        if (unsupported || _shaderPreflight.HasReusableLocalCache(settings, repo))
        {
            if (!_repositories.Registration.TryMarkCache(port, settings, unsupported))
                job.Log("仓库已安装，着色器状态未保存，下次启动时重新检查", "warn");
            else if (!unsupported)
                job.Log($"本地缓存已有可复用的着色器产物（{_shaderPreflight.PrecompileDirectories(settings, repo).Cache}），升级版本后无需重跑着色器预编译");
        }
        token.ThrowIfCancellationRequested();

        // 装完立刻对齐选择并落盘：即使后续用户取消可选组件安装，主按钮与副标题也与磁盘实际装好的版本保持一致。
        if (!current()) return null;
        if (select)
        {
            guard.Adopt(port.Version);
            adopt(port);
        }

        // 部署登记已完成。取消补装只结束本次启动，保留已安装的端口供下次修复。
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        if (deploymentCancelled)
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }
        if (!await extras(port, local ? null : result.Build).ConfigureAwait(true))
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }

        token.ThrowIfCancellationRequested();
        return current() && target.Matches(_settingsSession.Current.FindInstalled(repo)) ? port : null;
    }
}
