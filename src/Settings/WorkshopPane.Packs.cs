using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private string PackText(string cn, string tw, string en, string ja) =>
        LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);

    private bool MatchesPackSearch(PackComponent component, string query) =>
        $"{component.Group} {component.Id} {component.LocalizedTitle(_language)} {component.Replaces}"
            .Contains(query, StringComparison.OrdinalIgnoreCase);

    private string PackDescription(WorkshopPack pack)
    {
        var available = pack.Components.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Include(PackComponent component)
        {
            if (!required.Add(component.Id)) return;
            foreach (string dependency in component.Requires) Include(available[dependency]);
        }
        foreach (var component in pack.Components.Where(c => c.Required)) Include(component);
        long minimum = required.Sum(id => available[id].SizeBytes);
        long total = pack.Components.Sum(c => c.SizeBytes);
        string range = LauncherPaths.FormatBytes(minimum);
        if (total > minimum) range += " – " + LauncherPaths.FormatBytes(total);
        return PackText("模组包", "模組包", "Mod pack", "Mod パック") + " · " + range;
    }

    private string PackAction(bool installed, bool update) => update
        ? PackText("查看更新", "查看更新", "Review updates", "更新を確認")
        : installed
            ? PackText("管理组件", "管理元件", "Manage components", "構成を管理")
            : PackText("选择组件", "選擇元件", "Choose components", "構成を選択");

    private Border PackMetric(string label, string value)
    {
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
        };
        var content = new StackPanel { Spacing = 2, Children = { labelText, valueText } };
        var metric = new Border
        {
            Background = _accentSoftBrush,
            BorderBrush = _lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Child = content,
        };
        AutomationProperties.SetName(metric, label + " · " + value);
        return metric;
    }

    private Grid PackMetrics(WorkshopPack pack, WorkshopModInstallSummary? summary)
    {
        int required = pack.Components.Count(c => c.Required);
        int optional = pack.Components.Count - required;
        string componentValue = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            PackText("{0} 个必装 · {1} 个可选", "{0} 個必裝 · {1} 個可選", "{0} required · {1} optional", "必須 {0} 件 · 任意 {1} 件"),
            required, optional);
        string managementValue = summary?.HasUpdate == true
            ? PackText("有组件更新", "有元件更新", "Component updates available", "構成の更新あり")
            : summary is { InstalledRepoCount: > 0 }
                ? PackText("已安装，可随时调整", "已安裝，可隨時調整", "Installed · adjustable anytime", "インストール済み · いつでも変更可能")
                : PackText("安装时选择，之后可管理", "安裝時選擇，之後可管理", "Choose during install · manage later", "インストール時に選択 · 後で管理可能");

        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var badgeGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            },
            Children =
            {
                new TextBlock
                {
                    Text = PackText("MOD PACK", "MOD PACK", "MOD PACK", "MOD PACK"),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = _accentBrush,
                },
                new TextBlock
                {
                    Text = pack.ActivationProvider == "ursa"
                        ? PackText("核心 + 可选车型 · 在线激活", "核心 + 可選車型 · 線上啟用",
                            "Core + optional vehicles · online activation", "コア + 任意車両 · オンライン認証")
                        : PackText("核心 + 可选组件", "核心 + 可選元件", "Core + optional components", "コア + 任意コンポーネント"),
                    FontSize = 11,
                    Foreground = _textBrush,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };
        Grid.SetColumn((FrameworkElement)badgeGrid.Children[1], 1);
        var badge = new Border
        {
            Background = _accentSoftBrush,
            BorderBrush = _accentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            Child = badgeGrid,
        };
        Grid.SetRow(badge, 0);
        grid.Children.Add(badge);
        var components = PackMetric(PackText("组件构成", "元件構成", "Components", "構成"), componentValue);
        var management = PackMetric(PackText("管理方式", "管理方式", "Management", "管理方法"), managementValue);
        Grid.SetRow(components, 1);
        Grid.SetRow(management, 1);
        Grid.SetColumn(management, 1);
        grid.Children.Add(components);
        grid.Children.Add(management);
        AutomationProperties.SetName(grid, PackText("模组包摘要", "模組包摘要", "Mod pack summary", "Mod パックの概要"));
        return grid;
    }

    private async Task ManagePackAsync(WorkshopItem item, WorkshopModConflict? conflict = null,
        Func<bool>? stillCurrent = null)
    {
        string key = ItemKey(item.Kind, item.Id);
        if (!_states.TryGetValue(key, out var state)) _states[key] = state = new RowState();
        if (state.Busy || state.CheckingConflicts || XamlRoot is null || item.Pack is null) return;
        bool Current() => !_lifetime.IsCancellationRequested && XamlRoot is not null &&
            (stillCurrent?.Invoke() ?? (IsWorkshopPageActive && _items.Contains(item)));
        if (!Current()) return;
        if (conflict is null) SoundRequested?.Invoke(this, "selected");
        state.CheckingConflicts = true;
        try
        {
            ReloadLocalState();
            var records = _installedRecords.Where(r => r.Kind == "mod" && r.SourceType == "workshop" &&
                r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) && r.PackComponents is { Count: > 0 }).ToArray();
            WorkshopInstalledRecord? Installed(ModTargetBuild build) =>
                records.FirstOrDefault(r => LauncherWorkshopStore.MatchesTargetBuild(r, build));
            bool Supported(ModTargetBuild build) =>
                (item.TargetRepos.Count == 0 || item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase)) &&
                LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, build);
            string? block = InstallationBlock(item);
            var targets = LauncherWorkshopStore.LoadDeployedBuilds().Where(build => conflict is not null
                ? build == conflict.Build && Installed(build) is { } owner && SameOwner(owner, conflict)
                : Installed(build) is not null || (block is null && Supported(build)))
                .OrderByDescending(b => Installed(b) is not null).ToArray();
            if (targets.Length == 0 && conflict is not null) return;
            var target = targets.Length == 1 ? targets[0] : await SelectPackBuildAsync(item, targets, Installed, Current);
            if (target is null || !Current()) return;
            var previous = Installed(target);
            if (conflict is not null || !Supported(target))
                block = PackText("此构建仅支持卸载。", "此版本僅支援解除安裝。",
                    "Only uninstallation is available for this build.", "このビルドでは削除のみ可能です。");
            if (previous is { Enabled: false })
                block = PackText("请先在模组管理中启用此模组包。", "請先在模組管理中啟用此模組包。",
                    "Enable this pack in Mods before editing it.", "変更するには先に Mod 管理でパックを有効にしてください。");
            var choice = await ChoosePackComponentsAsync(item, target, previous, block, Current);
            if (choice is null || !Current()) return;
            if (choice.Activate && previous is not null)
            {
                await ActivatePackAsync(item, previous);
                return;
            }
            if (choice.Uninstall && previous is not null)
            {
                var approved = await WorkshopDependencyDialog.ConfirmAsync(XamlRoot, DialogTheme, _language, [previous], true);
                if (approved is null || !Current()) return;
                string language = _language;
                state.Busy = true;
                state.Message = T("workshopUninstall", "卸载");
                RenderList();
                var removed = await Task.Run(() => LauncherWorkshopStore.UninstallModRecord(previous,
                    language: language, approvedDependents: approved), _lifetime);
                state.IsError = !removed.Ok;
                state.Message = removed.Message;
            }
            else
            {
                if (block is not null || InstallationBlock(item) is not null)
                {
                    StatusText.Text = InstallationBlock(item) ?? block ?? CatalogReadOnlyMessage;
                    return;
                }
                await ApplyPackAsync(item, target, previous, choice, state);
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
            bool applied = state.Busy;
            state.Busy = state.CheckingConflicts = false;
            state.ProgressBar = null;
            state.Activity = null;
            if (!_lifetime.IsCancellationRequested && (applied || state.IsError))
            {
                if (applied)
                {
                    ReloadLocalState();
                    ModsChanged?.Invoke(this, EventArgs.Empty);
                    _ = RecountModUpdatesAsync();
                }
                RenderList();
            }
        }
    }

    private async Task<ModTargetBuild?> SelectPackBuildAsync(WorkshopItem item, ModTargetBuild[] targets,
        Func<ModTargetBuild, WorkshopInstalledRecord?> installed, Func<bool> current)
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
        var picker = new LauncherComboBox
        {
            Header = label, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = targets.Select(t => $"{t.Repo} · {t.Version}" +
                (installed(t) is null ? "" : " · " + T("workshopModRepoInstalled", "已安装"))).ToArray(),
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

    private sealed record PackChoice(string[] Selected, string[] Pinned, string[] Skipped, bool Uninstall, bool Activate,
        string[]? Repair = null);

    private async Task ApplyPackAsync(WorkshopItem item, ModTargetBuild build, WorkshopInstalledRecord? previous,
        PackChoice choice, RowState state)
    {
        string name = item.LocalizedTitle(_language);
        using var transfer = StartTransfer();
        using var task = LauncherRuntime.UpdateCoordinator.Track("mod", name, build.Repo, build.Repo,
            isUpdate: previous is not null);
        using var gate = LauncherDownloadGate.Bind(task.Id);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token, task.Token);
        using var progress = LauncherWorkshopStore.PushByteProgress((received, total) =>
        {
            task.ReportBytes(received, total);
            if (total > 0) ReportRowProgress(state, (double)received / total);
        });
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
                choice.Pinned, _language, linked.Token, choice.Skipped, choice.Repair);
            state.IsError = !result.Ok;
            state.Message = result.Message;
            if (result.Ok && previous is null && CanShowPackActivation(item))
                state.Message += " " + PackText("可在“管理组件”中激活。", "可在「管理元件」中啟用。",
                    "Open Manage components to activate.", "「構成を管理」から認証できます。");
            task.Complete(result.Ok, state.Message);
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
