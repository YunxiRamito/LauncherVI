using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class LaunchExtraChoices(Func<string, Action<Dictionary<string, string>>, bool> editExtras)
{
    // 本次启动流程内用户选择「暂时跳过」或取消勾选（未勾选「不再提示」）的组件：
    // 仅在同一次 deploy+launch 流程的多次 EnsureExtrasAsync 之间免于重复弹窗，
    // 不写盘为 failed@ 退避，下一次启动仍会按提示文案重新询问。
    private int _extrasTempSkipGeneration = -1;
    internal InterruptedExtras Interrupted { get; private init; } = new();
    private readonly HashSet<string> _extrasTempSkippedInLaunch = new(StringComparer.OrdinalIgnoreCase);

    // Port updates have independent skip lists. Only interrupted prompts cross into a later launch.
    internal LaunchExtraChoices ForPortUpdate() => new(editExtras) { Interrupted = Interrupted };

    internal static InterruptedExtras.Build Identity(InstalledBuild build) =>
        new(build.BuildId, build.InstalledAt, build.Sha256);

    internal async Task<InstalledBuild?> ResumeAsync(InstalledPort port, int generation, CancellationToken token)
    {
        var target = LaunchTarget.From(port);
        var prior = Interrupted.Retry(target.Repo, target.Version, target.Directory, target.Executable, generation);
        if (prior is null || port.IsAdopted) return null;
        var live = await Task.Run(() => LauncherInstalledBuilds.Find(target.Repo, target.Version, prior.Target.Id), token);
        token.ThrowIfCancellationRequested();
        if (!Interrupted.Current(prior) || !target.Matches(port) || live is null ||
            Identity(live) != prior.Target || !LauncherWorkshopRegistry.SameNormalizedPath(live.Directory, target.Directory) ||
            !live.FileName.Equals(target.Executable, StringComparison.OrdinalIgnoreCase)) return null;
        return live;
    }

    internal Task<string> InstallManagedAsync(LauncherPortOperation ports, LauncherSettings settings,
        RepositoryCatalog? catalog, string repo, string build, string extraId, Func<bool> busy,
        Func<bool> active, Func<ManagedExtraPlan?> selected,
        Func<ManagedExtraPlan, Func<bool>, CancellationToken, Task<bool>> confirm, Action quota, CancellationToken token) =>
        ManagedExtraRequest.RunAsync(ports, repo, build, extraId, busy, active, selected,
            () => (settings.EffectivePortsDir, settings.FindInstalled(repo)?.Exe),
            async () =>
            {
                var local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(
                    catalog, settings, repo, build, token);
                return (local?.Directory, local?.FileName);
            }, confirm, ManagedExtraInstaller.InstallAsync,
            plan =>
            {
                if (ExtraState(settings, repo, extraId) != plan.InstalledState)
                    MarkExtraState(repo, extraId, plan.InstalledState);
            }, quota, token);

    internal string TempExtraSkipKey(string repo, string id) => $"{repo}\0{id}";

    /// <summary>
    /// 一条 extras 的结算状态键（存在这个仓库的配置档里）：<c>skip</c> / <c>done</c> /
    /// <c>failed@&lt;秒&gt;</c>。语义全在 <see cref="RepositoryExtras"/> 里，这里只负责读写，
    /// 不认任何具体 id。
    /// </summary>
    internal string ExtraStateKey(string id) => RepositoryExtras.StateKey(id);

    internal string ExtraState(LauncherSettings settings, string repo, string id) =>
        settings.LaunchProfileFor(repo).TryGetValue(ExtraStateKey(id), out string? state)
            ? state ?? string.Empty
            : string.Empty;

    /// <summary>配置档里的任意键（记住勾选这类非单项状态用它读写）。</summary>
    internal string ProfileValue(LauncherSettings settings, string repo, string key) =>
        settings.LaunchProfileFor(repo).TryGetValue(key, out string? value) ? value ?? string.Empty : string.Empty;

    /// <summary>把「记住我的选择」连同这次的勾选一起写进仓库配置档。</summary>
    internal bool RememberExtraChoice(string repo, IReadOnlyList<PendingRepositoryExtra> selected,
        IReadOnlyList<PendingRepositoryExtra> unselected) =>
        editExtras(repo, values =>
            RequiredExtraPolicy.MergeChoices(values, selected.Select(item => item.Extra.Id),
                unselected.Select(item => item.Extra.Id)));

    internal bool ClearRememberedExtraChoice(string repo) =>
        editExtras(repo, values =>
        {
            values.Remove(RepositoryExtras.RememberKey);
            values.Remove(RepositoryExtras.ChosenKey);
            values.Remove(RepositoryExtras.UnchosenKey);
        });

    internal void MarkExtraState(string repo, string id, string state) =>
        MarkExtraStates(repo, [(id, state)]);

    internal void MarkExtraStates(string repo, IEnumerable<(string Id, string State)> updates)
    {
        if (!editExtras(repo, values =>
        {
            foreach ((string id, string state) in updates)
                values[ExtraStateKey(id)] = state;
        }))
            LauncherLog.Write("launch", "未能保存组件状态，下次启动时重新检查。");
    }

    internal bool ClearExtraStates(string repo, IEnumerable<string> onlyIds) =>
        editExtras(repo, values => RepositoryExtras.RemoveExtraStates(values, onlyIds));

    /// <summary>日志里写清楚这条 extras 走哪条路装，省得用户以为又在让端口裸连。</summary>
    internal string DescribeExtra(RepositoryExtra extra)
    {
        if (extra.Source is { IsUsable: true } source)
        {
            var urls = new List<string>();
            if (source.Files.Count > 0)
            {
                foreach (RepositoryExtraFile file in source.Files)
                    urls.Add(file.Url);
            }
            else
            {
                urls.Add(source.Url);
            }
            var shown = urls.Select(url => url.Length > 72 ? url[..72] + "…" : url);
            return $"启动器下载（{string.Join("、", shown)}）";
        }

        return extra.Command.Count > 0
            ? $"端口自己的下载命令 {string.Join(' ', extra.Command)}"
            : "契约没有可用的安装方式";
    }


    internal void Begin(int generation)
    {
        if (_extrasTempSkipGeneration != generation)
        {
            _extrasTempSkipGeneration = generation;
            _extrasTempSkippedInLaunch.Clear();
        }
    }

    internal void Skip(string repo, string id) => _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, id));
    internal bool Skipped(string repo, string id) => _extrasTempSkippedInLaunch.Contains(TempExtraSkipKey(repo, id));
}
