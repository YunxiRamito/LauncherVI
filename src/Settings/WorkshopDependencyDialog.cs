using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal static class WorkshopDependencyDialog
{
    // A null result means cancel. Return the exact snapshot that the player approved.
    internal static async Task<IReadOnlyList<WorkshopInstalledRecord>?> ConfirmAsync(
        XamlRoot? root, LauncherDialogTheme theme, string language,
        IReadOnlyList<WorkshopInstalledRecord> targets, bool uninstall, Func<WorkshopInstalledRecord, string>? titleOf = null)
    {
        if (targets.Count == 0) return [];
        if (root is null) return null;
        var affected = LauncherWorkshopStore.AffectedMods(targets);
        string L(string cn, string tw, string en, string ja) => LauncherWorkshopStore.Loc(language, cn, tw, en, ja);
        if (LauncherWorkshopStore.BlockingExtra(targets.Concat(affected), language) is { } blocked)
        {
            var notice = LauncherDialog.Create(root, theme,
                L("仓库组件需要此前置", "儲存庫元件需要此前置", "Required by a repository component", "追加コンポーネントに必要です"),
                LauncherDialog.Text(blocked, theme), closeButtonText: L("关闭", "關閉", "Close", "閉じる"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(notice, "WorkshopDependencyExtraBlocked");
            try { await LauncherDialog.ShowSerializedAsync(notice, "mods"); }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            return null;
        }
        if (affected.Count == 0) return [];
        string title = uninstall
            ? L("卸载并禁用依赖它的 Mod？", "解除安裝並停用依賴它的 Mod？",
                "Uninstall and disable dependent Mods?", "依存する Mod を無効にしてアンインストールしますか？")
            : L("同时禁用依赖它的 Mod？", "同時停用依賴它的 Mod？",
                "Disable dependent Mods too?", "依存する Mod も無効にしますか？");
        string action = uninstall
            ? L("禁用并卸载所选项", "停用並解除安裝所選項目", "Disable and uninstall selection", "無効化して選択項目を削除")
            : L("同时禁用", "同時停用", "Disable together", "まとめて無効化");
        string explain = L("将先禁用以下 Mod，保留其文件和设置。", "將先停用以下 Mod，保留其檔案和設定。",
            "These Mods will be disabled first. Their files and settings will be kept.",
            "以下の Mod を先に無効にします。ファイルと設定は保持されます。");
        string List(IReadOnlyList<WorkshopInstalledRecord> records) => string.Join("\n",
            records.Select(r => $"• {titleOf?.Invoke(r) ?? r.EffectiveDisplayName} · {r.TargetRepo} {r.TargetVersion}\n  {r.InstalledPath}"));
        string message = $"{List(targets)}\n\n{explain}\n{List(affected)}";
        var body = new ScrollViewer { Content = LauncherDialog.Text(message, theme), MaxHeight = 330,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var dialog = LauncherDialog.Create(root, theme, title, body, primaryButtonText: action,
            closeButtonText: L("取消", "取消", "Cancel", "キャンセル"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "WorkshopDependencyImpactDialog");
        try
        {
            return await LauncherDialog.ShowSerializedAsync(dialog, "mods") == ContentDialogResult.Primary ? affected : null;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}

public sealed partial class ModsPane
{
    internal WorkshopPane? CompanionWorkshop { get; set; }

    private Task<IReadOnlyList<WorkshopInstalledRecord>?> ConfirmImpactAsync(
        IReadOnlyList<WorkshopInstalledRecord> targets, bool uninstall) =>
        WorkshopDependencyDialog.ConfirmAsync(XamlRoot,
            DialogTheme,
            _language, targets, uninstall, ModTitle);

    private async Task RemoveTrackedModAsync(WorkshopInstalledRecord mod)
    {
        var approved = await ConfirmImpactAsync([mod], true);
        if (approved is null || (approved.Count == 0 && !await ConfirmRemovalAsync(mod))) return;
        var removedCompanionMap = LauncherWorkshopStore.CaptureModCompanionMap([mod], _catalog.Values.ToArray());
        var result = LauncherWorkshopStore.UninstallModRecord(mod, language: _language, approvedDependents: approved);
        StatusText.Text = result.Message;
        if (!result.Ok) return;
        ModsChanged?.Invoke(this, EventArgs.Empty);
        Refresh();
        if (XamlRoot is not { } root || CompanionWorkshop is not { } workshop) return;
        await workshop.PromptAndRemoveOrphanCompanionsAsync(
            root,
            DialogTheme,
            _language,
            T,
            [mod.Id],
            removedCompanionMap,
            s => SoundRequested?.Invoke(this, s)).ConfigureAwait(true);
    }

    private async Task<bool> ChangeTrackedModAsync(WorkshopInstalledRecord mod, bool desired)
    {
        IReadOnlyList<WorkshopInstalledRecord>? approved = desired ? [] : await ConfirmImpactAsync([mod], false);
        if (approved is null) return false;
        var result = LauncherWorkshopStore.SetModEnabled(mod, desired, language: _language, approvedDependents: approved);
        StatusText.Text = result.Message;
        // A cascade can change records outside the current filter. Reload the inventory and health cache.
        if (result.Ok && approved.Count != 0) Refresh();
        return result.Ok;
    }
}
