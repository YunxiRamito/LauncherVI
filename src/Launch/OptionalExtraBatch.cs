using System.IO;
using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class OptionalExtraBatch(LauncherUpdateCoordinator coordinator, LaunchExtraChoices choices,
    LauncherText text, Func<LauncherSettings> read, InstalledPort installed, RepositoryVersion version,
    VersionContractContext context)
{
    internal DeploymentMods? Mods { get; private set; }
    internal List<string> Installed { get; } = [];

    internal async Task<List<PendingRepositoryExtra>> ScanAsync(LauncherSettings settings,
        IReadOnlyDictionary<string, string> resolved, InstalledBuild? build, LauncherJob? job, CancellationToken token,
        Func<bool> active, bool deploying = false)
    {
        string repo = installed.Repo;
        var detectedDone = new List<(string Id, string State)>();
        var staleLegacySkips = new List<string>();
        var pending = new List<PendingRepositoryExtra>();
        var gpus = await Task.Run(() => LauncherGpuInventory.Detect(), token);
        PortIniDocument? darnerSettings = null;
        if (RepositoryExtras.HasDarnerSdkChoices(repo, version.Name))
        {
            darnerSettings = await Task.Run(() =>
                LauncherPortProfiles.ResolveForRepo(repo, version, portDir: installed.PortDir) is { Id: "darner" } profile
                    ? LauncherPortIniStore.LoadSettings(profile, context.DataDir, installed.PortDir)
                    : new PortIniDocument(), token);
        }

        foreach (RepositoryExtra extra in version.Extras)
        {
            token.ThrowIfCancellationRequested();
            if (!active()) return [];
            if (extra.Required || RepositoryExtras.ShouldSkipForWindows(extra)) continue;
            // An offline repository snapshot may still advertise the former Workshop component.
            if (extra.Id.Equals(LauncherWorkshopStore.EmotesExtra, StringComparison.OrdinalIgnoreCase)) continue;

            // 契约说这个档位用不着（dlss = off、fgType = off 之类），那就别下。
            bool? sdkDefault = RepositoryExtras.DarnerSdkDefault(extra, darnerSettings, gpus);
            if (sdkDefault is null && extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (sdkDefault is null && RepositoryExtras.ShouldSkipForGpu(extra, resolved, gpus, out string gpuSkipReason))
            {
                job?.Log($"可选文件 {extra.Id}：{gpuSkipReason}", "debug");
                continue;
            }

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
            {
                job?.Log($"可选文件 {extra.Id}：契约的 target 展开为空（{extra.Target}），跳过", "warn");
                continue;
            }

            string state = choices.ExtraState(settings, repo, extra.Id);
            bool isSeedExtra = RepositoryExtras.IsPipelineSeedExtra(extra);
            if (await RepositoryExtras.IsOptionalInstalledForLaunchAsync(state, target, extra, installed.PortDir, token))
            {
                job?.Log($"可选文件 {extra.Id}：已就绪（{target}）", "debug");
                if (!extra.IsMod) Installed.Add(Localized(extra.Titles, extra.Id));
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
                job?.Log($"可选文件 {extra.Id}：已清除旧版跳过/失败退避标记，重新加入本次组件勾选清单", "info");
            }

            if (choices.Skipped(repo, extra.Id))
            {
                job?.Log($"可选文件 {extra.Id}：本次启动已暂时跳过或刚尝试失败，不再重复提示", "debug");
                continue;
            }

            string extraTitle = Localized(extra.Titles, extra.Id);
            string extraBody = Localized(extra.Bodies, string.Empty);
            long extraBytes = RepositoryExtras.ExtraSizeBytes(extra);
            if (extra.Source is { } source && DownloadPackageCache.Contains(source.Sha256, source.SizeBytes))
            {
                extraBody = text.Get("modsFromCache") + " · " + extraBody;
                extraBytes = 0;
            }
            pending.Add(new PendingRepositoryExtra(extra, target, isSeedExtra, extraTitle, extraBody, extraBytes)
                { InitiallyChecked = sdkDefault ?? true });
        }

        token.ThrowIfCancellationRequested();
        if (!active()) return [];
        if (job != null && staleLegacySkips.Count > 0)
            choices.ClearExtraStates(repo, staleLegacySkips);
        if (!active()) return [];
        if (job != null && detectedDone.Count > 0)
            choices.MarkExtraStates(repo, detectedDone);

        if (!active()) return [];
        if (build != null && (job == null || choices.TryScanWorkshop(settings, build, deploying, pending.Count > 0)))
            Mods = await LaunchExtraQueue.IncludeWorkshopAsync(pending,
                staged => DeploymentMods.AddChoicesAsync(coordinator, settings, build, text, staged, token), active,
                error => LauncherLog.Write("workshop", $"Optional choices unavailable ({error.GetType().Name})"), token);
        return pending;
    }

    internal async Task<bool> TargetsValidAsync(IReadOnlyList<PendingRepositoryExtra> selected, CancellationToken token)
    {
        var required = version.Extras.Where(item => item.Required)
            .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context))).ToArray();
        var files = selected.Where(item => item.Extra.Source is { Files.Count: > 0 })
            .Select(item => (item.Extra, item.Target)).ToArray();
        return !version.InvalidRequiredExtras && (files.Length == 0 ||
            await RepositoryExtras.FileTargetsValidAsync(required, files, installed.PortDir, token));
    }

    internal async Task<(string? Hint, string? Warnings)> InstallAsync(LauncherJob job,
        IReadOnlyList<PendingRepositoryExtra> selected, IReadOnlyDictionary<string, string> environment,
        Func<bool> current, Action<string> status, CancellationToken token)
    {
        var downloads = new LaunchExtraDownloads(coordinator, choices, text, read, current);
        var hint = await downloads.InstallAsync(job, installed.Repo, installed, installed.ExePath,
            selected.Where(item => item.ModId == null).Select(item => (item.Extra, item.Target, item.Title)), environment, token);
        token.ThrowIfCancellationRequested();
        if (!current() || hint != null || Mods == null || !selected.Any(item => item.ModId != null)) return (hint, null);
        return (null, await Mods.ApplyAsync(selected, status, token));
    }

    /// <summary>四语文案：按当前语言，退回简中，再退回给定兜底。</summary>
    private string Localized(IReadOnlyDictionary<string, string> map, string fallback)
    {
        foreach (string key in new[] { text.Language, "zh-CN", "en", "ja", "zh-Hant", "zh-TW" })
        {
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return fallback;
    }
}
