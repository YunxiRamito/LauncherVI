using System.Globalization;
using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class LaunchExtraDownloads(LauncherUpdateCoordinator coordinator, LaunchExtraChoices choices,
    LauncherText strings, Func<LauncherSettings> settings, Func<bool> current)
{
    internal async Task<string?> InstallAsync(LauncherJob job, string repo, InstalledPort installed, string exe,
        IEnumerable<(RepositoryExtra Extra, string Target, string Title)> selected,
        IReadOnlyDictionary<string, string> contractEnvironment, CancellationToken token)
    {
        var queuedExtras = LaunchExtraQueue.Register(coordinator, repo, selected, strings.Get("updatesQueued"), token);
        string? lastFailureHint = null;
        string? quotaHint = null;
        var extraTasks = queuedExtras.Select(async entry =>
        {
            var (extra, target, extraTask) = entry;
            using var extraHandleScope = extraTask;
            using var downloadScope = extraTask.BindDownload();
            using var extraCts = CancellationTokenSource.CreateLinkedTokenSource(token, extraTask.Token);
            bool Active()
            {
                extraCts.Token.ThrowIfCancellationRequested();
                if (current()) return true;
                extraTask.Cancelled(strings.Get("consoleStateCancelled"));
                return false;
            }
            IDisposable? slot = null;
            try
            {
                slot = await coordinator.AcquireSlotAsync(extraCts.Token).ConfigureAwait(true);
                if (!Active()) return;
                job.Log($"可选文件 {extra.Id}：开始安装到 {target} —— {choices.DescribeExtra(extra)}");
                extraTask.ReportStatus(strings.Get("workshopDownloading"));

                if (!Active()) return;
                bool failed = extra.Source is { Files.Count: > 0 } && !choices.ClearExtraStates(repo, [extra.Id]);
                if (!Active()) return;
                var outcome = failed
                    ? new RepositoryExtraInstallOutcome(false, "无法清除旧的组件安装记录")
                    : await RepositoryExtras.EnsureAsync(extra, target, exe, installed.PortDir,
                        contractEnvironment,
                        (line, level) => job.Log(line, level),
                        (text, percent) =>
                        {
                            string localized = RepositoryExtras.LocalizeProgress(text, strings.Get);
                            extraTask.ReportStatus(localized, percent);
                        },
                        extraCts.Token, repo, installed.Version, settings().Ui.LogMode).ConfigureAwait(true);

                string status = outcome.Ok ? strings.Get("updatesDone") : outcome.Message;
                if (!Active()) return;
                if (outcome.Ok)
                {
                    choices.MarkExtraState(repo, extra.Id, RepositoryExtras.InstalledState(extra, target));
                    if (!Active()) return;
                    extraTask.Complete(true, status);
                    job.Log($"可选文件 {extra.Id}：装好了 —— {outcome.Message}");
                    return;
                }

                choices.Skip(repo, extra.Id);
                if (!Active()) return;
                extraTask.Complete(false, status);
                job.Log($"可选文件 {extra.Id}：安装失败 —— {outcome.Message}", "error");
                if (outcome.MirrorQuota)
                {
                    Interlocked.CompareExchange(ref quotaHint, LauncherConnectionText.Get(strings.Language, "quotaRefused"), null);
                    return;
                }
                string hint = outcome.NeedsProxy
                    ? string.Format(CultureInfo.CurrentCulture, strings.Get("extraInstallNoProxyFormat"), extra.Id)
                    : string.Format(CultureInfo.CurrentCulture, strings.Get("extraInstallFailedFormat"), extra.Id);
                Interlocked.CompareExchange(ref lastFailureHint, hint, null);
            }
            catch (OperationCanceledException) when (extraTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                extraTask.Cancelled(strings.Get("consoleStateCancelled"));
                Interlocked.CompareExchange(ref lastFailureHint, strings.Get("consoleStateCancelled"), null);
                job.Log($"可选文件 {extra.Id}：已单独取消", "warn");
            }
            finally
            {
                slot?.Dispose();
            }
        }).ToArray();

        await Task.WhenAll(extraTasks).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        return quotaHint ?? lastFailureHint;
    }
}
