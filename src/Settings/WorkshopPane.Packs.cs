using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal enum PackManageAction { Manage, Configure, Update, Repair, Activate, Online }

public sealed partial class WorkshopPane
{
    private string PackText(string cn, string tw, string en, string ja) =>
        LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);

    private bool MatchesPackSearch(PackComponent component, string query) =>
        $"{component.Group} {component.Id} {component.LocalizedTitle(_language)} {component.Replaces}"
            .Contains(query, StringComparison.OrdinalIgnoreCase);

    // Returns true only after a successful pack installation or update.
    private async Task<bool> ManagePackAsync(WorkshopItem item, WorkshopModConflict? conflict = null,
        Func<bool>? stillCurrent = null, WorkshopInstalledRecord? requestedInstall = null,
        PackManageAction action = PackManageAction.Manage, Action<string>? reportActivation = null,
        OnlinePackRequest? online = null)
    {
        string key = ItemKey(item.Kind, item.Id);
        if (!_states.TryGetValue(key, out var state)) _states[key] = state = new RowState();
        if (state.Busy || state.CheckingConflicts || XamlRoot is not { } root || item.Pack is null) return false;
        int generation = _cardGeneration;
        string category = _kindFilter, query = _searchQuery;
        bool Current() => !_lifetime.IsCancellationRequested && XamlRoot == root &&
            (stillCurrent?.Invoke() ?? (IsWorkshopPageActive && _items.Contains(item) &&
                category == _kindFilter && query == _searchQuery && (generation == _cardGeneration || state.Busy)));
        if (!Current()) return false;
        if (conflict is null && requestedInstall is null) SoundRequested?.Invoke(this, "selected");
        state.CheckingConflicts = true;
        var login = LauncherAccountClient.CurrentSession;
        bool checkedLicense = false;
        bool checkedInDialog = false;
        bool activationAttempted = false;
        if (state.IsError) state.Message = string.Empty;
        state.IsError = false;
        try
        {
            // A management row points to one precise installation. Never fall back to the
            // first compatible directory if the original selection disappeared during refresh.
            var (inventory, builds, updates) = await Task.Run(() =>
            {
                var records = ReadUpdateInventory();
                var deployed = LauncherWorkshopStore.LoadDeployedBuilds();
                var available = LauncherWorkshopStore.FindModUpdates([item], records, deployed);
                return (records, deployed, available);
            }, online?.Token ?? _lifetime);
            if (!Current()) return false;
            var records = inventory.Where(r => r.Kind == "mod" && r.SourceType == "workshop" &&
                r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) && r.PackComponents is { Count: > 0 }).ToArray();
            WorkshopInstalledRecord? Installed(ModTargetBuild build) =>
                records.SingleOrDefault(r => LauncherWorkshopStore.MatchesPackTarget(r, build));
            bool Supported(ModTargetBuild build) =>
                item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, build) &&
                (!item.Pack.IsUrsa || LauncherWorkshopStore.SupportsUrsaPackTarget(item.Pack, build));
            string? block = InstallationBlock(item);
            int UpdateCount(ModTargetBuild build) => block is null
                ? updates.FirstOrDefault(u => u.Build == build)?.ComponentUpdates.Count ?? 0 : 0;
            bool CanManage(ModTargetBuild build) => Supported(build) &&
                (Installed(build) is not { } existing || MatchesPackLayout(item.Pack, build, existing));
            ModTargetBuild? target;
            if (online is not null)
            {
                action = PackManageAction.Online;
                target = LauncherWorkshopStore.OnlinePackTarget(item, builds, online.Repo, online.Version, online.Directory);
                if (target is null || !CanManage(target))
                {
                    await PackNoticeAsync(block ?? PackText(
                        "服务器指定的游戏版本或安装位置不适用于此联机客户端。未更改已有组件。",
                        "伺服器指定的遊戲版本或安裝位置不適用於此連線用戶端。未變更現有元件。",
                        "The server’s game version or installation is incompatible with this online client. Existing components are unchanged.",
                        "サーバー指定のゲームバージョンまたはインストール先にこのクライアントは対応していません。既存の構成は変更していません。"), Current);
                    return false;
                }
            }
            else if (requestedInstall is not null)
            {
                target = builds.SingleOrDefault(b => LauncherWorkshopStore.MatchesPackTarget(requestedInstall, b));
                if (target is null || Installed(target) is not { } live ||
                    !SamePackSelection(requestedInstall, live))
                {
                    await PackNoticeAsync(PackChangedMessage, Current);
                    return false;
                }
            }
            else
            {
                var targets = builds.Where(build => conflict is not null
                    ? build == conflict.Build && Installed(build) is { } owner && SameOwner(owner, conflict)
                    : action == PackManageAction.Update ? UpdateCount(build) > 0
                    : Installed(build) is not null || (block is null && Supported(build)))
                    .OrderByDescending(b => action == PackManageAction.Update && UpdateCount(b) > 0)
                    .ThenByDescending(b => Installed(b) is { Enabled: true } && CanManage(b))
                    .ThenByDescending(b => Installed(b) is not null).ToArray();
                if (targets.Length == 0 && conflict is not null) return false;
                if (targets.Length == 0 && action is PackManageAction.Update or PackManageAction.Configure)
                {
                    await PackNoticeAsync(block ?? PackChangedMessage, Current);
                    return false;
                }
                target = targets.Length == 1 ? targets[0] :
                    await SelectPackBuildAsync(item, targets, Installed, CanManage, UpdateCount, Current);
            }
            if (target is null || !Current()) return false;
            var previous = Installed(target);
            // A newer catalogue can require a newer launcher. Its package, target
            // profile and dependency graph must never be applied to the old install.
            bool keepInstalled = previous is not null && action is (PackManageAction.Manage or PackManageAction.Configure);
            bool versionBlocked = !LauncherVersionRequirement.Allows(item.MinLauncherVersion);
            bool localOnly = conflict is null && keepInstalled && previous is { Enabled: true } &&
                (versionBlocked || block is null && CanManage(target) && WorkshopPackPlanner.ChangesUrsaLayout(item.Pack, previous)) &&
                LauncherWorkshopStore.ValidPackInventory(previous);
            if (conflict is not null || !CanManage(target))
                block = PackText("此构建仅支持卸载。", "此版本僅支援解除安裝。",
                    "Only uninstallation is available for this build.", "このビルドでは削除のみ可能です。");
            if (previous is { Enabled: false })
                block = PackText("请先在模组管理中启用此模组包。", "請先在模組管理中啟用此模組包。",
                    "Enable this pack in Mods before editing it.", "変更するには先に Mod 管理でパックを有効にしてください。");
            if (localOnly && versionBlocked)
                block = PackText("可配置已安装的组件。", "可設定已安裝的元件。",
                    "You can configure installed components. ", "導入済みの構成は設定できます。") +
                    InstalledModVersionNotice(item.MinLauncherVersion);
            if (online is not null && block is not null)
            {
                await PackNoticeAsync(block, Current);
                return false;
            }
            if (action == PackManageAction.Activate)
            {
                if (previous is not { Enabled: true } || !CanShowPackActivation(item) || block is not null)
                {
                    await PackNoticeAsync(block ?? PackChangedMessage, Current);
                    return false;
                }
                checkedLicense = true;
                activationAttempted = true;
                await ActivatePackAsync(item, previous, state, login, Current, reportActivation);
                return false;
            }
            PackChoice? choice;
            if (action == PackManageAction.Repair)
            {
                if (block is not null || previous is null)
                {
                    await PackNoticeAsync(block ?? PackChangedMessage, Current);
                    return false;
                }
                choice = await ConfirmPackRepairAsync(item, target, previous, Current);
            }
            else
            {
                Task<UrsaActivation.Result> CheckLicense(CancellationToken token)
                {
                    if (!Current() || previous is not { Enabled: true } || block is not null ||
                        online is not null || InstallationBlock(item) is not null)
                        return Task.FromResult(new UrsaActivation.Result(UrsaActivation.Outcome.Changed));
                    checkedInDialog = true;
                    return CheckPackLicenseAsync(item, previous, login, Current, token);
                }
                choice = await ChoosePackComponentsAsync(item, target, previous, block, Current,
                    previous is null && online is null ? PackManageAction.Manage : action, localOnly, keepInstalled,
                    CheckLicense);
            }
            if (choice is null || !Current()) return false;
            if (online is not null && choice.Uninstall) return false;
            if (choice.Uninstall && previous is not null)
            {
                var approved = await WorkshopDependencyDialog.ConfirmAsync(XamlRoot, DialogTheme, _language, [previous], true);
                if (approved is null || !Current()) return false;
                string language = _language;
                state.Busy = true;
                state.Message = T("workshopUninstall", "卸载");
                RenderList();
                var removed = await Task.Run(() => LauncherWorkshopStore.UninstallModRecord(previous,
                    language: language, approvedDependents: approved), _lifetime);
                state.IsError = !removed.Ok;
                state.Message = removed.Message;
            }
            else if (localOnly && previous is not null)
            {
                state.Busy = true;
                state.Message = PackText("正在保存配置…", "正在儲存設定…", "Saving settings…", "設定を保存中…");
                RenderList();
                string language = _language;
                var saved = await Task.Run(() => LauncherWorkshopStore.ConfigureInstalledPack(previous, target,
                    choice.Selected, choice.Pinned, language, _lifetime), _lifetime);
                state.IsError = !saved.Ok;
                state.Message = saved.Message;
            }
            else
            {
                if (block is not null || InstallationBlock(item) is not null)
                {
                    await PackNoticeAsync(InstallationBlock(item) ?? block ?? CatalogReadOnlyMessage, Current);
                    return false;
                }
                var licenses = PackLicenses;
                var result = await ApplyPackAsync(item, target, previous, choice, state, keepInstalled, online?.Token ?? default);
                if (online is null && result is { Ok: true, Record: { } installed } &&
                    UrsaActivation.ShouldActivate(item, installed, previous, choice.Repair))
                {
                    activationAttempted = true;
                    await ActivatePackAsync(item, installed, state, login, Current, reportActivation, licenses);
                }
                return result.Ok;
            }
        }
        catch (OperationCanceledException)
        {
            state.Message = T("consoleStateCancelled", "已取消");
            state.IsError = false;
        }
        catch (Exception)
        {
            state.Message = PackText("无法完成操作，请刷新工坊后重试。", "無法完成操作，請重新整理工坊後重試。",
                "Could not complete this action. Refresh the workshop and try again.",
                "操作を完了できません。ワークショップを更新して再試行してください。");
            state.IsError = true;
        }
        finally
        {
            bool applied = state.Busy && !checkedLicense;
            state.Busy = state.CheckingConflicts = false;
            state.ProgressBar = null;
            state.Activity = null;
            if (!_lifetime.IsCancellationRequested && (applied || state.IsError || checkedLicense || checkedInDialog))
            {
                if (applied || checkedLicense || checkedInDialog)
                {
                    ReloadLocalState();
                    _installNotifications.ModsChanged();
                    if (applied) await RecountModUpdatesAsync();
                }
                RenderList();
                if ((requestedInstall is not null || online is not null) && !activationAttempted && state.IsError && Current())
                    await PackNoticeAsync(state.Message, Current);
            }
        }
        return false;
    }

    private async Task<ModTargetBuild?> SelectPackBuildAsync(WorkshopItem item, ModTargetBuild[] targets,
        Func<ModTargetBuild, WorkshopInstalledRecord?> installed, Func<ModTargetBuild, bool> canManage,
        Func<ModTargetBuild, int> updateCount, Func<bool> current)
    {
        var body = new StackPanel { Spacing = 8 };
        if (targets.Length == 0)
        {
            body.Children.Add(LauncherDialog.Text(T("workshopModNoReposBody", "请先部署适配的仓库。"), DialogTheme));
            if (item.TargetRepos.Count > 0)
                body.Children.Add(LauncherDialog.Text(string.Join(" / ", item.TargetRepos), DialogTheme));
            var empty = WorkshopForm("WorkshopPackNoTargets", item.LocalizedTitle(_language), body,
                T("workshopModGoDeployRepo", "前往部署仓库"));
            if (await LauncherDialog.TryShowSerializedAsync(empty, "workshop", current) == ContentDialogResult.Primary &&
                current()) OpenRepositoryPickerRequested?.Invoke(item.TargetRepos.FirstOrDefault());
            return null;
        }
        string label = PackText("安装位置", "安裝位置", "Installation target", "インストール先");
        string TargetName(ModTargetBuild build)
        {
            string name = string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            if (installed(build) is not { } record) return name;
            if (!canManage(build)) return name + " · " + PackText("仅可卸载", "僅可解除安裝", "Uninstall only", "削除のみ");
            if (!record.Enabled) return name + " · " + PackText("已禁用", "已停用", "Disabled", "無効");
            int count = updateCount(build);
            return name + " · " + (count == 0 ? T("workshopModRepoInstalled", "已安装")
                : string.Format(PackText("{0} 个组件可更新", "{0} 個元件可更新", "Updates: {0}", "更新 {0} 件"), count));
        }
        var picker = new LauncherComboBox
        {
            Header = label, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = targets.Select(TargetName).ToArray(),
            SelectedIndex = 0, MaxDropDownHeight = 280
        };
        AutomationProperties.SetAutomationId(picker, "WorkshopPackTarget");
        AutomationProperties.SetName(picker, label);
        picker.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(picker, _rounded);
        var path = LauncherDialog.Text(targets[0].Directory, DialogTheme);
        picker.SelectionChanged += (_, _) => path.Text = picker.SelectedIndex >= 0 ? targets[picker.SelectedIndex].Directory : "";
        body.Children.Add(picker);
        body.Children.Add(path);
        var dialog = WorkshopForm("WorkshopPackTargets", item.LocalizedTitle(_language), body,
            PackText("下一步", "下一步", "Next", "次へ"));
        return await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current) == ContentDialogResult.Primary &&
            picker.SelectedIndex >= 0 ? targets[picker.SelectedIndex] : null;
    }

    private sealed record PackChoice(string[] Selected, string[] Pinned, string[] Skipped, bool Uninstall,
        string[]? Repair = null, bool RepairOnly = false);

    private async Task<PackChoice?> ConfirmPackRepairAsync(WorkshopItem item, ModTargetBuild build,
        WorkshopInstalledRecord installed, Func<bool> current, string? componentId = null)
    {
        var language = _language;
        WorkshopPackPlan? plan;
        var unavailable = new List<string>();
        try
        {
            plan = await Task.Run(() =>
            {
                var catalog = item.Pack!.Components.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
                var missing = new List<string>();
                foreach (var part in installed.PackComponents!)
                {
                    if (componentId is not null && !componentId.Equals(part.Id, StringComparison.OrdinalIgnoreCase) ||
                        !LauncherWorkshopStore.NeedsPackRepair(installed, part)) continue;
                    if (catalog.TryGetValue(part.Id, out var source) &&
                        string.Equals(source.Sha256, part.Sha256, StringComparison.OrdinalIgnoreCase))
                        missing.Add(part.Id);
                    else
                        unavailable.Add(source?.LocalizedTitle(language) ?? part.Id);
                }
                return missing.Count == 0 ? null : WorkshopPackPlanner.PlanRepair(item.Pack, installed, missing, language);
            }, _lifetime);
        }
        catch (InvalidOperationException error)
        {
            await PackNoticeAsync(error.Message, current);
            return null;
        }
        if (!current()) return null;
        string skipped = PackText("原版本已下架或变更，以下组件保持原状。", "原版本已下架或變更，以下元件維持原狀。",
            "The original files are no longer available. These components will be left unchanged.",
            "元のファイルの配布が終了または変更されたため、次の項目は変更しません。") +
            "\n" + string.Join(" / ", unavailable);
        if (plan is null)
        {
            await PackNoticeAsync(unavailable.Count > 0 ? skipped + "\n" + PackText(
                "请在「管理组件」中检查更新。", "請在「管理元件」中檢查更新。",
                "Check for updates in Manage components.", "「構成を管理」で更新を確認してください。") :
                PackText("未发现缺失的组件文件。", "未發現遺失的元件檔案。",
                    "No component files are missing.", "不足しているファイルはありません。"), current);
            return null;
        }
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text($"{item.LocalizedTitle(language)} · {build.Repo} · {build.Version}\n{build.Directory}", DialogTheme));
        body.Children.Add(LauncherDialog.Text(PackText("仅补回缺失文件，保留其他组件及更新偏好。",
            "僅補回遺失檔案，保留其他元件及更新偏好。",
            "Restore missing files only. Keep all other components and update preferences.",
            "不足ファイルのみ復元します。ほかの構成と更新設定は変更しません。"), DialogTheme));
        var versions = installed.PackComponents!.ToDictionary(c => c.Id, c => c.Version, StringComparer.OrdinalIgnoreCase);
        if (item.Pack is { Layout: "ursa-v1" } pack && CanShowPackActivation(item) &&
            plan.Downloads.Any(part => part.Id == pack.Components[0].Id))
            body.Children.Add(LauncherDialog.Text(WorkshopPackActivation.Notice(pack, language), DialogTheme));
        foreach (var part in plan.Downloads)
            body.Children.Add(LauncherDialog.Text($"{part.LocalizedTitle(language)} · v{versions[part.Id]} · {LauncherPaths.FormatBytes(part.SizeBytes)}", DialogTheme));
        if (unavailable.Count > 0) body.Children.Add(LauncherDialog.Text(skipped, DialogTheme));
        string size = LauncherPaths.FormatBytes(plan.Downloads.Sum(c => c.SizeBytes));
        var dialog = WorkshopForm("WorkshopPackRepair", PackText("修复缺失组件", "修復遺失元件",
            "Repair missing components", "不足ファイルを修復"), body, $"{T("modsBulkRepair", "修复")} · {size}");
        return await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current) == ContentDialogResult.Primary
            ? new([], [], [], false, plan.Downloads.Select(c => c.Id).ToArray(), RepairOnly: true) : null;
    }

    private async Task<WorkshopOperationResult> ApplyPackAsync(WorkshopItem item, ModTargetBuild build, WorkshopInstalledRecord? previous,
        PackChoice choice, RowState state, bool keepInstalled, CancellationToken cancellation)
    {
        string name = item.LocalizedTitle(_language);
        using var transfer = StartTransfer();
        using var task = _updateTracker.Track("mod", name, build.Repo, build.Repo,
            isUpdate: previous is not null);
        using var gate = task.BindDownload();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token, task.Token, cancellation);
        void ReportBytes(long received, long total)
        {
            task.ReportBytes(received, total);
            if (total > 0) ReportRowProgress(state, (double)received / total);
        }
        state.Busy = true;
        state.IsError = false;
        state.Progress = 0;
        state.LastProgressUiTick = 0;
        state.ProgressDispatchPending = 0;
        state.Message = PackText("正在应用组件选择…", "正在套用元件選擇…", "Applying component selection…", "構成を適用中…");
        state.Activity = transfer;
        transfer.Stage(name);
        task.ReportStatus(state.Message);
        RenderList();
        try
        {
            var result = await LauncherWorkshopStore.InstallPackAsync(item, build, previous, choice.Selected,
                choice.Pinned, _language, linked.Token, choice.Skipped, choice.Repair, choice.RepairOnly,
                keepInstalled && !choice.RepairOnly, ReportBytes);
            state.IsError = !result.Ok;
            state.Message = result.Message;
            if (result.Ok && result.DownloadedComponentCount > 0)
                _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, item.Kind, CancellationToken.None);
            task.Complete(result.Ok, state.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            task.Cancelled(T("consoleStateCancelled", "已取消"));
            throw;
        }
        catch
        {
            task.Complete(false, PackText("安装失败", "安裝失敗", "Installation failed", "インストール失敗"));
            throw;
        }
    }
}
