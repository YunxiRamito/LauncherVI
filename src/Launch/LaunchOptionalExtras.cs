using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed record LaunchExtraPrompt(string BuildLabel, IReadOnlyList<PendingRepositoryExtra> Items,
    IReadOnlyList<string> TransferNotes);

internal sealed class LaunchOptionalExtras(
    LauncherUpdateCoordinator updates, LaunchExtraChoices choices, Func<LauncherSettings> read,
    LauncherText strings, Func<IReadOnlyDictionary<string, string>, string, string> localized,
    Func<bool> current, Func<LaunchExtraPrompt, CancellationToken, Task<RepositoryExtrasSelection?>> choose,
    Func<IDisposable> batch, Action<string> hintChanged, Action<string> stage, Action stop,
    Func<string, Task> warn, Action<IReadOnlyList<ModMigrationSummary>> report)
{
    internal async Task<bool> EnsureAsync(int generation, LauncherJob job, InstalledPort installed, string repo,
        RepositoryVersion version, VersionContractContext context, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyDictionary<string, string> contractEnvironment, CancellationToken token, InstalledBuild? deployment)
    {
        if (!current()) return false;
        token.ThrowIfCancellationRequested();
        var prompt = deployment is null ? null : choices.Interrupted.Begin(repo, installed.Version,
            installed.PortDir, installed.Exe, LaunchExtraChoices.Identity(deployment), generation);
        bool Active()
        {
            token.ThrowIfCancellationRequested();
            return current() && (prompt is null || choices.Interrupted.Current(prompt));
        }
        choices.Begin(generation);

        var settings = read();
        string exe = Path.Combine(installed.PortDir, installed.Exe);

        var detectedDone = new List<(string Id, string State)>();
        var staleLegacySkips = new List<string>();
        var pending = new List<PendingRepositoryExtra>();
        var gpus = LauncherGpuInventory.Detect();

        foreach (RepositoryExtra extra in version.Extras)
        {
            token.ThrowIfCancellationRequested();
            if (extra.Required || RepositoryExtras.ShouldSkipForWindows(extra)) continue;
            // An offline repository snapshot may still advertise the former Workshop component.
            if (extra.Id.Equals(LauncherWorkshopStore.EmotesExtra, StringComparison.OrdinalIgnoreCase)) continue;

            // 契约说这个档位用不着（dlss = off、fgType = off 之类），那就别下。
            if (extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (RepositoryExtras.ShouldSkipForGpu(extra, resolved, gpus, out string gpuSkipReason))
            {
                job.Log($"可选文件 {extra.Id}：{gpuSkipReason}", "debug");
                continue;
            }

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
            {
                job.Log($"可选文件 {extra.Id}：契约的 target 展开为空（{extra.Target}），跳过", "warn");
                continue;
            }

            string state = choices.ExtraState(settings, repo, extra.Id);
            bool isSeedExtra = RepositoryExtras.IsPipelineSeedExtra(extra);
            bool ready = await RepositoryExtras.IsOptionalInstalledForLaunchAsync(state, target, extra, installed.PortDir, token);
            if (!Active()) return false;
            if (ready)
            {
                job.Log($"可选文件 {extra.Id}：已就绪（{target}）", "debug");
                if (!isSeedExtra && extra.Source is not { Files.Count: > 0 }
                    && !RepositoryExtras.IsSettledState(state, target, extra.Marker))
                    detectedDone.Add((extra.Id, RepositoryExtras.DoneState));
                continue;
            }

            // 兼容旧版：旧版点过「不再提示」会留下 extra.<id>=skip，旧版下载偶发失败会留下 failed@ 30 分钟退避；
            // 自动清掉这些历史标记，允许玩家重新点击启动时立刻重试补全必选/可选组件。
            if (RepositoryExtras.IsSkipState(state)
                || state.StartsWith("failed@", StringComparison.OrdinalIgnoreCase))
            {
                staleLegacySkips.Add(extra.Id);
                job.Log($"可选文件 {extra.Id}：已清除旧版跳过/失败退避标记，重新加入本次组件勾选清单", "info");
            }

            if (choices.Skipped(repo, extra.Id))
            {
                job.Log($"可选文件 {extra.Id}：本次启动已暂时跳过或刚尝试失败，不再重复提示", "debug");
                continue;
            }

            string extraTitle = localized(extra.Titles, extra.Id);
            string extraBody = localized(extra.Bodies, string.Empty);
            long extraBytes = RepositoryExtras.ExtraSizeBytes(extra);
            if (extra.Source is { } source && DownloadPackageCache.Contains(source.Sha256, source.SizeBytes))
            {
                extraBody = strings.Get("modsFromCache") + " · " + extraBody;
                extraBytes = 0;
            }
            pending.Add(new PendingRepositoryExtra(extra, target, isSeedExtra, extraTitle, extraBody, extraBytes));
        }

        if (staleLegacySkips.Count > 0)
            choices.ClearExtraStates(repo, staleLegacySkips);
        if (detectedDone.Count > 0)
            choices.MarkExtraStates(repo, detectedDone);

        var mods = deployment == null ? null :
            await DeploymentMods.AddChoicesAsync(updates, read(), deployment, strings, pending, token);
        if (!Active()) return false;
        if (pending.Count == 0)
        {
            choices.Interrupted.Finish(prompt, interrupted: false);
            return true;
        }

        IReadOnlyList<PendingRepositoryExtra>? selectedMods = null;
        IReadOnlyList<PendingRepositoryExtra> toInstall = [];
        IReadOnlyList<PendingRepositoryExtra>? rememberSelected = null;
        IReadOnlyList<PendingRepositoryExtra>? rememberUnselected = null;
        bool rememberChoice = string.Equals(choices.ProfileValue(settings, repo, RepositoryExtras.RememberKey), "1",
            StringComparison.OrdinalIgnoreCase);
        if (rememberChoice)
        {
            // 记住过就直接沿用上次的勾选，不再弹清单：明确勾过的装，明确取消的跳过，
            // 契约后来新增的条目按类别默认（组件装、Mod 不装）。
            HashSet<string> chosen = RepositoryExtras.ParseIdList(choices.ProfileValue(settings, repo, RepositoryExtras.ChosenKey));
            HashSet<string> unchosen = RepositoryExtras.ParseIdList(choices.ProfileValue(settings, repo, RepositoryExtras.UnchosenKey));
            var remembered = new List<PendingRepositoryExtra>(pending.Count);
            foreach (PendingRepositoryExtra item in pending)
            {
                bool install = RequiredExtraPolicy.ShouldInstall(chosen, unchosen, item.Extra.Id,
                    item.Extra.IsMod, item.DefaultMigration);
                if (install)
                    remembered.Add(item);
                else
                    choices.Skip(repo, item.Extra.Id);
            }
            toInstall = remembered;
            job.Log($"可选组件：沿用记住的勾选（装 {remembered.Count} / 跳过 {pending.Count - remembered.Count}），不再弹窗", "info");
        }
        else
        {
            RepositoryExtrasSelection? selection;
            var request = new LaunchExtraPrompt($"{repo} · {installed.Version}", pending, mods?.TransferNotes ?? []);
            try { selection = await choose(request, token); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                if (!Active()) return false;
                LauncherLog.Write("extras", $"可选组件弹窗未能打开：{error.Message}");
                selection = null;
            }
            if (!Active()) return false;
            if (selection is null || selection.Action == RepositoryExtrasDialogAction.Interrupted)
            {
                choices.Interrupted.Finish(prompt, interrupted: true);
                job.Log($"{request.BuildLabel} 可选组件选择未完成，未应用本次选择", "warn");
                foreach (var item in pending) choices.Skip(repo, item.Extra.Id);
                return true;
            }
            if (selection.Action == RepositoryExtrasDialogAction.SkipAllTemporary)
            {
                choices.Interrupted.Finish(prompt, interrupted: false);
                job.Log($"{request.BuildLabel} 暂时跳过 {pending.Count} 项可选组件", "info");
                foreach (PendingRepositoryExtra item in pending)
                {
                    choices.Skip(repo, item.Extra.Id);
                    job.Log($"可选文件 {item.Extra.Id}：用户选择暂时跳过，本次继续启动", "info");
                }
                return true;
            }

            if (selection.Unselected.Count > 0)
            {
                foreach (PendingRepositoryExtra item in selection.Unselected)
                {
                    choices.Skip(repo, item.Extra.Id);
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

        choices.Interrupted.Finish(prompt, interrupted: false);
        prompt = null;
        if (mods != null)
        {
            var selected = toInstall;
            toInstall = selected.Where(p => p.ModId == null).ToList();
            if (selected.Any(p => p.ModId != null))
            {
                // Install repository runtimes before adding workshop files (especially SDL).
                selectedMods = selected;
            }
        }
        if (toInstall.Count > 0)
        {
            var requiredTargets = version.Extras.Where(item => item.Required)
                .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context)))
                .ToArray();
            var optionalFileTargets = toInstall
                .Where(item => item.Extra.Source is { Files.Count: > 0 })
                .Select(item => (Extra: item.Extra, Target: item.Target))
                .ToArray();
            bool valid = optionalFileTargets.Length == 0 ||
                await RepositoryExtras.FileTargetsValidAsync(requiredTargets, optionalFileTargets, installed.PortDir, token);
            if (!Active()) return false;
            if (!valid)
            {
                job.Log("可选文件目标与必需文件目标冲突，已停止安装以避免覆盖文件", "error");
                if (rememberChoice)
                {
                    bool cleared = choices.ClearRememberedExtraChoice(repo);
                    job.Log(cleared
                        ? "已清除这组记住的勾选，下次启动会重新询问可选组件"
                        : "当前会话已清除这组记住的勾选，但无法保存清除结果；请在设置里恢复询问后重试",
                        "warn");
                }
                return false;
            }
        }

        if (rememberSelected is not null && rememberUnselected is not null)
        {
            if (choices.RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
            else
                job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
        }

        if (toInstall.Count == 0 && selectedMods is null) return true;
        using var unifiedBatch = batch();
        var downloads = new LaunchExtraDownloads(updates, choices, strings, read, current);
        string? hint = await downloads.InstallAsync(job, repo, installed, exe,
            toInstall.Select(item => (item.Extra, item.Target, localized(item.Extra.Titles, item.Extra.Id))),
            contractEnvironment, token);
        if (!Active()) return false;
        if (hint is not null) hintChanged(hint);

        if (mods != null && selectedMods != null)
        {
            try
            {
                var warnings = await mods.ApplyAsync(selectedMods, message =>
                {
                    if (current()) stage(message);
                    job.Log(message);
                }, token);
                if (warnings != null && Active())
                {
                    job.Log(warnings, "warn");
                    await warn(warnings);
                }
            }
            finally
            {
                try { if (current()) stop(); }
                finally { report(mods.Transfers); }
            }
        }
        else if (current()) stop();
        return Active();
    }
}
