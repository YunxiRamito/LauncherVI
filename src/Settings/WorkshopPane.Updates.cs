using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private IReadOnlyList<WorkshopItem>? _modUpdateCatalog;
    private int _modCheckGeneration;
    private bool _showingModUpdates;

    internal event Action<int>? ModUpdateCountChanged;

    internal Task CheckModUpdatesAsync(CancellationToken cancellation) =>
        RecountModUpdatesAsync(refresh: true, cancellation);

    private async Task<IReadOnlyList<WorkshopModUpdate>> RecountModUpdatesAsync(
        bool refresh = false, CancellationToken cancellation = default, bool interactive = false)
    {
        if (!refresh && _modUpdateCatalog is null) return [];
        var catalog = _modUpdateCatalog ?? [];
        int generation = ++_modCheckGeneration;
        try
        {
            var records = await Task.Run(() => LauncherWorkshopRegistry.Default().Load(), cancellation);
            IReadOnlyList<WorkshopModUpdate> updates = [];
            if (records.Any(r => r.Kind == "mod" && r.SourceType == "workshop"))
            {
                if (refresh)
                    catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(cancellation)).Items;
                updates = await Task.Run(() => LauncherWorkshopStore.FindModUpdates(catalog, records,
                    LauncherWorkshopStore.LoadDeployedBuilds()), cancellation);
            }
            if (generation != _modCheckGeneration || cancellation.IsCancellationRequested || _lifetime.IsCancellationRequested)
                return [];
            _modUpdateCatalog = catalog;
            ModUpdateCountChanged?.Invoke(updates.Select(u => u.Item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            return updates;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Mod update check failed: {error.Message}");
            if (interactive) throw;
            return [];
        }
    }

    internal async Task ShowModUpdatesAsync(XamlRoot root)
    {
        if (_showingModUpdates || _lifetime.IsCancellationRequested) return;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        string title = T("workshopModUpdateTitle", "模组更新");
        Task<ContentDialogResult> Notice(string message) => LauncherDialog.ShowSerializedAsync(
            LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap,
            }), closeButtonText: T("close", "关闭"), defaultButton: ContentDialogButton.Close), "workshop");

        var state = new RowState();
        _showingModUpdates = true;
        try
        {
            var updates = await RecountModUpdatesAsync(cancellation: _lifetime, interactive: true);
            if (_lifetime.IsCancellationRequested) return;
            if (updates.Count == 0)
            {
                await Notice(T("workshopModUpdateEmpty", "已没有可更新的模组。"));
                return;
            }

            var catalog = _modUpdateCatalog!;
            var panel = new StackPanel { Spacing = 8 };
            if (_animateDetails)
                panel.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
            panel.Children.Add(new TextBlock
            {
                Text = T("workshopModUpdatePrompt", "要更新哪个模组？仅更新所选构建，其他安装保持不变。"),
                TextWrapping = TextWrapping.Wrap,
            });
            var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(panel),
                primaryButtonText: T("workshopUpdate", "更新"), closeButtonText: T("cancel", "取消"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(dialog, "WorkshopModUpdateDialog");
            WorkshopModUpdate? selected = null;
            dialog.IsPrimaryButtonEnabled = false;
            foreach (var update in updates)
            {
                var (item, installed, build) = update;
                string target = string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }
                    .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
                string label = $"{item.LocalizedTitle(_language)}   {installed.Version} → {item.Version}\n{target}";
                if (!installed.Enabled) label += " · " + T("workshopModRepoInstalledDisabled", "已安装（已禁用）");
                var option = new RadioButton
                {
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                AutomationProperties.SetName(option, label);
                AutomationProperties.SetAutomationId(option, $"WorkshopModUpdateTarget_{panel.Children.Count}");
                ToolTipService.SetToolTip(option, installed.InstalledPath);
                option.Checked += (_, _) =>
                {
                    selected = update;
                    dialog.IsPrimaryButtonEnabled = true;
                };
                panel.Children.Add(option);
                if (updates.Count == 1) option.IsChecked = true;
            }
            LauncherCornerStyle.Sweep(panel, theme.Rounded);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "workshop") != ContentDialogResult.Primary ||
                selected is null || _lifetime.IsCancellationRequested) return;

            string key = ItemKey("mod", selected.Item.Id);
            if ((_states.TryGetValue(key, out var row) && row.Busy) || catalog != _modUpdateCatalog)
            {
                await Notice(T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。"));
                return;
            }
            ReloadLocalState();
            // An unselected row never represents an uninstall, even when builds share a Mod.
            var picker = new ModRepoPickerResult(true, false, [selected.Build], []);
            await ApplyModSelectionAsync(selected.Item, picker, state, catalog, root, theme, update: selected);
            if (state.DialogProgress is null && state.IsError && !_lifetime.IsCancellationRequested)
                await Notice(state.Message);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Mod update failed: {error.Message}");
            if (!_lifetime.IsCancellationRequested) await Notice(T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。"));
        }
        finally
        {
            state.DialogProgress = null;
            _showingModUpdates = false;
        }
    }

    private ContentDialog CreateModProgress(XamlRoot root, LauncherDialogTheme theme, WorkshopItem item,
        RowState state, CancellationTokenSource action)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = state.Message, TextWrapping = TextWrapping.Wrap });
        state.DialogProgress = new ProgressBar { IsIndeterminate = true };
        panel.Children.Add(state.DialogProgress);
        var dialog = LauncherDialog.Create(root, theme, item.LocalizedTitle(_language), panel,
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.None);
        AutomationProperties.SetAutomationId(dialog, "WorkshopModUpdateProgress");
        dialog.Closing += (_, args) =>
        {
            if (!state.Busy || _lifetime.IsCancellationRequested) return;
            args.Cancel = true;
            if (action.IsCancellationRequested) return;
            dialog.CloseButtonText = T("savesFolderCanceling", "正在取消…");
            action.Cancel();
        };
        return dialog;
    }
}
