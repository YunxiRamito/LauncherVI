using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private string PackChangedMessage => T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");

    private sealed record OnlinePackRequest(string Repo, string Version, string Directory, CancellationToken Token);

    internal async Task<bool> ManageOnlinePackAsync(string repo, string version, string directory,
        Func<bool> current, CancellationToken token)
    {
        if (XamlRoot is not { } root) return false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
        bool Current() => !request.IsCancellationRequested && XamlRoot == root && current();
        if (!Current()) return false;
        try
        {
            if (WorkshopOffline)
            {
                await PackNoticeAsync(CatalogReadOnlyMessage, Current);
                return false;
            }
            // First installs have no workshop inventory. Require a live catalog even in that case.
            int expected = _modCheckGeneration + 1;
            await RecountModUpdatesAsync(refresh: true, cancellation: request.Token, interactive: true, requireCatalog: true);
            if (!Current()) return false;
            if (expected != _modCheckGeneration)
            {
                await PackNoticeAsync(PackChangedMessage, Current);
                return false;
            }
            if (_modUpdateCatalog?.SingleOrDefault(LauncherWorkshopStore.IsOnlinePack) is not { } item)
            {
                await PackNoticeAsync(PackText(
                    "工坊暂未提供此服务器所需的 Ursa 联机客户端。单机组件未更改。",
                    "工坊暫未提供此伺服器所需的 Ursa 連線用戶端。單機元件未變更。",
                    "The workshop does not currently offer the Ursa online client for this server. Single-player components are unchanged.",
                    "このサーバーに必要な Ursa オンラインクライアントは現在配布されていません。シングルプレイ用の構成は変更していません。"), Current);
                return false;
            }
            return await ManagePackAsync(item, stillCurrent: Current,
                online: new(repo, version, directory, request.Token)) && Current();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        catch (Exception)
        {
            await PackNoticeAsync(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"), Current);
            return false;
        }
    }

    private async Task PackNoticeAsync(string message, Func<bool> current)
    {
        if (!current()) return;
        var dialog = WorkshopForm("WorkshopPackNotice", PackText("模组包", "模組包", "Mod pack", "Mod パック"),
            new StackPanel { Children = { LauncherDialog.Text(message, DialogTheme) } }, null);
        await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current);
    }

    private static bool SamePackSelection(WorkshopInstalledRecord selected, WorkshopInstalledRecord live) =>
        selected.Id.Equals(live.Id, StringComparison.OrdinalIgnoreCase) &&
        selected.Enabled == live.Enabled && selected.InstalledAt == live.InstalledAt &&
        selected.Version == live.Version && selected.Sha256 == live.Sha256 &&
        selected.PackLayout == live.PackLayout && selected.PackTargetPrefix == live.PackTargetPrefix &&
        LauncherWorkshopStore.ModInstallId(selected) == LauncherWorkshopStore.ModInstallId(live) &&
        LauncherWorkshopRegistry.SameNormalizedPath(selected.InstalledPath, live.InstalledPath);

    private static bool MatchesPackLayout(WorkshopPack pack, ModTargetBuild build, WorkshopInstalledRecord installed) =>
        installed.PackLayout == pack.Layout &&
        (!pack.IsUrsa || (installed.PackTargetPrefix is null or "" or "bin" &&
            LauncherWorkshopRegistry.SameNormalizedPath(
                LauncherWorkshopStore.UrsaInstallDirectory(pack, build), UrsaLicenseSession.InstalledUrsaDirectory(installed))));

    // The installed tab can be the first page opened. Resolve its record against a
    // verified live catalog without navigating away from this build or resetting filters.
    internal async Task ManageInstalledPackAsync(WorkshopInstalledRecord selected, PackManageAction action,
        Func<bool> pageActive, Action<string> reportActivation)
    {
        if (XamlRoot is not { } root || selected.PackComponents is not { Count: > 0 }) return;
        bool Current() => !_lifetime.IsCancellationRequested && XamlRoot == root && pageActive();
        if (!Current()) return;
        try
        {
            if (WorkshopOffline)
            {
                await PackNoticeAsync(CatalogReadOnlyMessage, Current);
                return;
            }
            if (action == PackManageAction.Update || _modUpdateCatalog is null ||
                !_modUpdateCatalog.Any(item => IsPack(item, selected)))
            {
                int expected = _modCheckGeneration + 1;
                await RecountModUpdatesAsync(refresh: true, cancellation: _lifetime, interactive: true);
                if (!Current()) return;
                if (expected != _modCheckGeneration)
                {
                    await PackNoticeAsync(PackChangedMessage, Current);
                    return;
                }
            }
            if (_modUpdateCatalog?.SingleOrDefault(item => IsPack(item, selected)) is not { } item)
            {
                await PackNoticeAsync(PackText(
                    "目录中已找不到此模组包。已安装的组件会保留，可以在 Mod 管理中卸载。",
                    "目錄中已找不到此模組包。已安裝的元件會保留，可以在 Mod 管理中解除安裝。",
                    "This pack is no longer listed. Installed components are kept. You can uninstall it in Mods.",
                    "このパックは配布終了です。導入済みの構成は保持され、Mod 管理から削除できます。"), Current);
                return;
            }
            await ManagePackAsync(item, stillCurrent: Current, requestedInstall: selected, action: action,
                reportActivation: reportActivation);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            await PackNoticeAsync(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"), Current);
        }

        static bool IsPack(WorkshopItem item, WorkshopInstalledRecord installed) =>
            item.Kind == "mod" && item.Pack is not null &&
            item.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase);
    }

    // Mixed batches are routed before acquiring an update lease. A pack is always
    // reviewed per installation and can never enter the ordinary ZIP transaction.
    private async Task<IReadOnlyList<WorkshopModUpdate>> ChooseUpdateRouteAsync(
        IReadOnlyList<WorkshopModUpdate> updates, Func<bool> current, Action<string>? reportActivation)
    {
        var packs = updates.Where(u => u.Item.Pack is not null).ToArray();
        if (packs.Length == 0) return updates;
        var ordinary = updates.Where(u => u.Item.Pack is null).ToArray();
        int index = 0;
        if (packs.Length > 1 || ordinary.Length > 0)
        {
            var labels = new List<string>();
            if (ordinary.Length > 0)
                labels.Add(string.Format(PackText("普通 Mod · {0} 份安装", "一般 Mod · {0} 份安裝",
                    "Standard mods · {0} installs", "通常の Mod · {0} 件"), ordinary.Length));
            labels.AddRange(packs.Select(p => string.Join(" · ", new[] { p.Item.LocalizedTitle(_language),
                p.Build.Repo, p.Build.Version, p.Build.BuildId }.Where(value => !string.IsNullOrWhiteSpace(value)))));
            string label = PackText("选择更新对象", "選擇更新對象", "Choose what to review", "更新対象を選択");
            var picker = new LauncherComboBox
            {
                Header = label, ItemsSource = labels, SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 280
            };
            AutomationProperties.SetAutomationId(picker, "WorkshopPackUpdateTarget");
            AutomationProperties.SetName(picker, label);
            picker.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(picker, _rounded);
            var detail = LauncherDialog.Text("", DialogTheme);
            int PackIndex() => picker.SelectedIndex - (ordinary.Length > 0 ? 1 : 0);
            void UpdateDetail()
            {
                int selected = PackIndex();
                detail.Text = selected < 0 ? "" : packs[selected].Build.Directory + "\n" +
                    string.Join(" · ", packs[selected].ComponentUpdates.Select(c => c.LocalizedTitle(_language)));
                detail.Visibility = selected < 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            picker.SelectionChanged += (_, _) => UpdateDetail();
            UpdateDetail();
            var body = new StackPanel { Spacing = 10, Children = {
                LauncherDialog.Text(PackText(
                    "普通 Mod 可批量更新。模组包需按安装位置逐个确认组件。",
                    "一般 Mod 可批次更新。模組包需依安裝位置逐一確認元件。",
                    "Standard mods can be updated together. Review each pack installation separately.",
                    "通常の Mod は一括更新できます。パックはインストール先ごとに構成を確認してください。"), DialogTheme),
                picker, detail } };
            var dialog = WorkshopForm("WorkshopPackUpdateRoutes", T("workshopModUpdateTitle", "模组更新"),
                body, PackText("下一步", "下一步", "Next", "次へ"));
            dialog.Resources["ContentDialogMaxWidth"] = 640d;
            body.Width = Math.Clamp(dialog.XamlRoot.Size.Width - 112, 180, 560);
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current) != ContentDialogResult.Primary ||
                !current() || picker.SelectedIndex < 0) return [];
            index = PackIndex();
            if (index < 0) return ordinary;
        }
        var pack = packs[index];
        if (current())
            await ManagePackAsync(pack.Item, stillCurrent: current, requestedInstall: pack.Installed,
                action: PackManageAction.Update, reportActivation: reportActivation);
        return [];
    }
}
