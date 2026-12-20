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
                {
                    catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(cancellation)).Items;
                    await Task.Run(() => LauncherWorkshopRegistry.Default().UpgradeDependencies(catalog), cancellation);
                }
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

    internal async Task ShowModUpdatesAsync(XamlRoot root, WorkshopInstalledRecord? selectedInstall = null)
    {
        if (_showingModUpdates || _lifetime.IsCancellationRequested) return;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        string title = T("workshopModUpdateTitle", "模组更新");
        Task<ContentDialogResult> Notice(string message) => LauncherDialog.ShowSerializedAsync(
            LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap,
            }), closeButtonText: T("close", "关闭"), defaultButton: ContentDialogButton.Close), "workshop");

        _showingModUpdates = true;
        try
        {
            var updates = await RecountModUpdatesAsync(refresh: selectedInstall is not null,
                cancellation: _lifetime, interactive: true);
            if (_lifetime.IsCancellationRequested) return;
            if (selectedInstall is not null)
                updates = updates.Where(u => u.Matches(selectedInstall)).ToArray();
            if (updates.Count == 0)
            {
                await Notice(selectedInstall is null ? T("workshopModUpdateEmpty", "已没有可更新的模组。")
                    : T("modsNoUpgrade", "此安装当前没有可用的兼容更新。"));
                return;
            }

            var catalog = _modUpdateCatalog!;
            var panel = new StackPanel { Spacing = 8 };
            if (_animateDetails)
                panel.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
            panel.Children.Add(new TextBlock
            {
                Text = T("workshopModUpdatePrompt", "要更新选中的模组吗？未勾选的安装保持原样。"),
                TextWrapping = TextWrapping.Wrap,
            });
            var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(panel),
                primaryButtonText: T("workshopUpdate", "更新"), closeButtonText: T("cancel", "取消"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(dialog, "WorkshopModUpdateDialog");
            ReloadLocalState();
            var choices = new List<(CheckBox Box, WorkshopModUpdate Update)>();
            var approved = new Dictionary<WorkshopModUpdate, IReadOnlyList<WorkshopItem>>();
            var all = new CheckBox { IsChecked = true, MinWidth = 0 };
            AutomationProperties.SetAutomationId(all, "WorkshopModUpdateSelectAll");
            AutomationProperties.SetName(all, T("extraBatchSelectAllName", "全选"));
            panel.Children.Add(all);
            bool syncing = false;
            void RefreshSelection()
            {
                int count = choices.Count(c => c.Box.IsChecked == true);
                all.IsChecked = count == 0 ? false : count == choices.Count ? true : null;
                all.Content = string.Format(T("extraBatchSelectAllFormat", "全选 ({0}/{1})"), count, choices.Count);
                dialog.IsPrimaryButtonEnabled = count > 0;
                dialog.PrimaryButtonText = count == choices.Count ? T("portUpdateAll", "全部更新")
                    : string.Format(T("workshopModUpdateSelected", "更新选中项（{0}）"), count);
            }
            all.Click += (_, _) =>
            {
                syncing = true;
                foreach (var choice in choices) choice.Box.IsChecked = all.IsChecked == true;
                syncing = false;
                SoundRequested?.Invoke(this, "toggle");
                RefreshSelection();
            };
            void Changed(object sender, RoutedEventArgs e)
            {
                if (syncing) return;
                SoundRequested?.Invoke(this, "toggle");
                RefreshSelection();
            }
            foreach (var update in updates)
            {
                var (item, installed, build) = update;
                string target = string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }
                    .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
                string label = $"{item.LocalizedTitle(_language)}   {installed.Version} → {item.Version}\n{target}";
                if (!installed.Enabled) label += " · " + T("workshopModRepoInstalledDisabled", "已安装（已禁用）");
                var plan = LauncherWorkshopCatalogParser.ResolveDependencies(item, catalog,
                    ComputeInstalledExtensionIdsForTargets([build]));
                approved[update] = plan.MissingDependencies;
                if (plan.MissingDependencies.Count > 0)
                    label += "\n" + T("workshopModUpdateRequires", "同时安装前置依赖：") +
                        string.Join("、", plan.MissingDependencies.Select(dep => dep.LocalizedTitle(_language)));
                if (plan.UnresolvedDependencyIds.Count > 0 || plan.CycleDetected)
                    label += "\n" + T("workshopModUpdateDependency", "前置依赖缺失或已变更，请在创意工坊中核对。");
                var option = new CheckBox
                {
                    IsChecked = true, MinWidth = 0,
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                AutomationProperties.SetName(option, label);
                AutomationProperties.SetAutomationId(option, $"WorkshopModUpdateTarget_{choices.Count + 1}");
                ToolTipService.SetToolTip(option, installed.InstalledPath);
                option.Checked += Changed;
                option.Unchecked += Changed;
                choices.Add((option, update));
                panel.Children.Add(option);
            }
            RefreshSelection();
            LauncherCornerStyle.Sweep(panel, theme.Rounded);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "workshop") != ContentDialogResult.Primary ||
                _lifetime.IsCancellationRequested) return;

            var selected = choices.Where(c => c.Box.IsChecked == true).Select(c => c.Update).ToArray();
            if (selected.Length == 0) return;
            if (catalog != _modUpdateCatalog)
            {
                await Notice(T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。"));
                return;
            }
            // Keep one operation lease for every selected build, but release it before the result is dismissed.
            using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            var status = new TextBlock { Text = T("workshopDownloading", "正在下载并校验安装包…"), TextWrapping = TextWrapping.Wrap };
            var bar = new ProgressBar { IsIndeterminate = true };
            var body = new StackPanel { Spacing = 12, Children = { status, bar } };
            var progress = LauncherDialog.Create(root, theme, title, body, closeButtonText: T("cancel", "取消"),
                defaultButton: ContentDialogButton.None);
            AutomationProperties.SetAutomationId(progress, "WorkshopModUpdateProgress");
            bool running = true;
            progress.Closing += (_, args) =>
            {
                if (!running || _lifetime.IsCancellationRequested) return;
                args.Cancel = true;
                if (action.IsCancellationRequested) return;
                progress.CloseButtonText = T("savesFolderCanceling", "正在取消…");
                action.Cancel();
            };

            async Task<(bool Ok, string Message)> ApplyOne(WorkshopModUpdate update, int index)
            {
                string key = ItemKey("mod", update.Item.Id);
                if (_states.TryGetValue(key, out var row) && row.Busy)
                    return (false, T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
                ReloadLocalState();
                status.Text = string.Format(T("portUpdateWorking", "正在更新 {0}/{1}：{2}"), index, selected.Length,
                    $"{update.Item.LocalizedTitle(_language)} · {update.Build.Repo}");
                bar.IsIndeterminate = true;
                var state = new RowState { DialogProgress = bar };
                try
                {
                    var picker = new ModRepoPickerResult(true, false, [update.Build], []);
                    await ApplyModSelectionAsync(update.Item, picker, state, catalog, root, theme,
                        update: update, approvedDependencies: approved[update], batchToken: action.Token);
                    return (!state.IsError, state.Message);
                }
                finally { state.DialogProgress = null; }
            }

            Task<ContentDialogResult>? closed = null;
            using (var operation = LauncherRuntime.PortOperation.TryEnter())
            {
                if (operation is not null)
                {
                    closed = LauncherDialog.ShowSerializedAsync(progress, "workshop");
                    try
                    {
                        var results = await LauncherWorkshopStore.RunModUpdatesAsync(selected,
                            T("workshopModUpdateDependency", "前置依赖缺失或已变更，请在创意工坊中核对。"), ApplyOne, action.Token);
                        if (_lifetime.IsCancellationRequested) return;
                        int done = results.Count(r => r.Ok);
                        string summary = string.Format(T("workshopModUpdateSummary", "已更新 {0} 项，失败 {1} 项，未完成 {2} 项。"),
                            done, results.Count - done, selected.Length - results.Count);
                        if (action.IsCancellationRequested) summary = T("consoleStateCancelled", "已取消") + "\n" + summary;
                        foreach (var (update, _, message) in results.Where(r => !r.Ok))
                            summary += $"\n\n{update.Item.LocalizedTitle(_language)} · {update.Build.Repo} · {update.Build.BuildId}\n{message}";
                        progress.Content = LauncherDialog.Scroll(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
                    }
                    finally
                    {
                        running = false;
                        if (_lifetime.IsCancellationRequested) progress.Hide();
                        else progress.CloseButtonText = T("close", "关闭");
                        _ = RecountModUpdatesAsync();
                    }
                }
            }
            if (closed is null) await Notice(T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
            else await closed;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Mod update failed: {error.Message}");
            if (!_lifetime.IsCancellationRequested) await Notice(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
        }
        finally { _showingModUpdates = false; }
    }
}
