using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

// Shared by the deployment wizard and the Workshop. This operation is additive:
// existing or disabled installations must be changed explicitly in Mod management.
internal static class WorkshopBatch
{
    internal static bool Supports(WorkshopItem item, ModTargetBuild build) =>
        item.Kind == "mod" && item.TryPackage(out _) && LauncherVersionRequirement.Allows(item.MinLauncherVersion) &&
        (item.TargetRepos.Count == 0 || item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase)) &&
        LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, build) &&
        (!LauncherWorkshopStore.IsXboxTrigger(item.Id) || LauncherWorkshopStore.SupportsXboxTrigger(build));

    internal static async Task<string> InstallAsync(IReadOnlyList<WorkshopItem> selection, ModTargetBuild target,
        IReadOnlyList<WorkshopItem> catalog, LauncherText text, Action<string> status, CancellationToken token,
        Func<string, int, IProgress<double>>? onStep = null,
        IDictionary<string, LauncherUpdateCoordinator.UpdateTaskHandle>? preQueuedHandles = null)
    {
        using var cache = DownloadPackageCache.BeginBatch();
        string language = text.Language;
        int done = 0, skipped = 0;
        var failures = new List<string>();
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool IsHighPriorityMod(WorkshopItem item)
        {
            string combined = $"{item.Id} {string.Join(' ', item.Titles.Values)}";
            return combined.Contains("修改器", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("加载器", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("运行库", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("编辑器", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("VISE", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Loader", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Runtime", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Trainer", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Editor", StringComparison.OrdinalIgnoreCase);
        }

        // Order high-priority mods (trainers/loaders/runtimes/editors) first so they appear
        // at the top of the queue and finish before dependent mods install.
        var orderedSelection = selection
            .OrderByDescending(IsHighPriorityMod)
            .ToArray();

        var coordinator = LauncherRuntime.UpdateCoordinator;
        var gate = new object();
        var queued = orderedSelection.Select((item, idx) =>
        {
            bool highPriority = IsHighPriorityMod(item);
            var title = item.LocalizedTitle(language);
            LauncherUpdateCoordinator.UpdateTaskHandle handle;
            if (preQueuedHandles is not null && preQueuedHandles.Remove(item.Id, out var existing))
            {
                handle = existing;
            }
            else
            {
                handle = coordinator.Track(
                    string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ? "plugin" : "mod",
                    title, target.Repo, target.Repo, isUpdate: false);
                handle.ReportStatus(text.Get("updatesQueued"));
            }
            return (Item: item, Index: idx + 1, Title: title, Handle: handle, HighPriority: highPriority);
        }).ToArray();

        async Task RunOneAsync((WorkshopItem Item, int Index, string Title, LauncherUpdateCoordinator.UpdateTaskHandle Handle, bool HighPriority) entry)
        {
            var (item, itemIndex, title, rootTask, _) = entry;
            using var rootScope = rootTask;
            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(token, rootTask.Token);
            IDisposable? slot = null;
            try
            {
                slot = await coordinator.AcquireSlotAsync(itemCts.Token).ConfigureAwait(true);
                itemCts.Token.ThrowIfCancellationRequested();

                if (!LauncherWorkshopStore.LoadDeployedBuilds().Contains(target) || !Supports(item, target))
                {
                    string msg = text.Get("workshopModUpdateChanged");
                    rootTask.Complete(false, msg);
                    lock (gate) failures.Add(title + " · " + msg);
                    return;
                }
                var records = LauncherWorkshopRegistry.Default().Load();
                var existing = records.Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, target)).ToList();
                if (existing.Any(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    rootTask.Complete(true, text.Get("updatesDone"));
                    lock (gate) skipped++;
                    return;
                }
                var active = existing.Where(LauncherWorkshopStore.DependencyActive)
                    .Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (LauncherWorkshopStore.VisePrefix(target.Directory) != null)
                    active.Add(LauncherWorkshopCatalogParser.ViseRuntimeId);
                var graph = LauncherWorkshopCatalogParser.ResolveDependencies(item, catalog, active);
                var order = graph.MissingDependencies.Append(item).ToList();
                if (graph.CycleDetected || graph.UnresolvedDependencyIds.Count != 0 ||
                    order.Any(dep => !Supports(dep, target) || existing.Any(r => r.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase))))
                {
                    string msg = text.Get("workshopModUpdateDependency");
                    rootTask.Complete(false, msg);
                    lock (gate) failures.Add(title + " · " + msg);
                    return;
                }
                var blocked = await Task.Run(() =>
                {
                    var proxies = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
                    return order.Select(dep => WorkshopModConflict.Find(dep, target, records, proxies)).FirstOrDefault(c => c != null);
                }, itemCts.Token);
                if (blocked != null)
                {
                    string msg = text.Get("modsFileChanged") + " · " + blocked.RelativePath;
                    rootTask.Complete(false, msg);
                    lock (gate) failures.Add(title + " · " + msg);
                    return;
                }

                string? problem = null;
                foreach (var step in order)
                {
                    itemCts.Token.ThrowIfCancellationRequested();
                    bool added;
                    lock (gate) added = attempted.Add(step.Id);
                    if (!added)
                    {
                        // Another concurrent item already handled or is handling this shared dependency.
                        continue;
                    }
                    string source = DownloadPackageCache.Contains(step.PackageSha256, step.SizeBytes)
                        ? text.Get("modsFromCache") : text.Get("workshopDownloading");
                    var stepTitle = step.LocalizedTitle(language);
                    var label = stepTitle + " · " + source;
                    status(label);
                    var progress = onStep?.Invoke(label, itemIndex);
                    rootTask.ReportStatus(source);
                    using var byteScope = LauncherWorkshopStore.PushByteProgress((r, t) => rootTask.ReportBytes(r, t));
                    var result = await LauncherWorkshopStore.SyncModAcrossReposAsync(step, [target], [], progress, itemCts.Token,
                        language: language, dependencyCatalog: catalog);
                    if (!result.Ok) { problem = result.Summary; break; }
                    if (result.InstalledCount > 0)
                        _ = LauncherWorkshopClient.ReportDownloadAsync(step.Id, step.Kind, CancellationToken.None);
                }

                if (problem == null)
                {
                    rootTask.Complete(true, text.Get("updatesDone"));
                    lock (gate) done++;
                }
                else
                {
                    rootTask.Complete(false, problem);
                    lock (gate) failures.Add(title + " · " + problem);
                }
            }
            catch (OperationCanceledException) when (rootTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                rootTask.Complete(false, text.Get("consoleStateCancelled"));
                lock (gate) failures.Add(title + " · " + text.Get("consoleStateCancelled"));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                rootTask.Complete(false, text.Get("consoleStateCancelled"));
                throw;
            }
            catch (Exception error)
            {
                rootTask.Complete(false, error.Message);
                lock (gate) failures.Add(title + " · " + error.Message);
            }
            finally
            {
                slot?.Dispose();
            }
        }

        // Phase 1: install trainers, loaders, runtimes and editors concurrently first.
        var highPriorityItems = queued.Where(q => q.HighPriority).ToArray();
        if (highPriorityItems.Length > 0)
            await Task.WhenAll(highPriorityItems.Select(RunOneAsync)).ConfigureAwait(true);

        // Phase 2: install all remaining mods concurrently.
        var normalItems = queued.Where(q => !q.HighPriority).ToArray();
        if (normalItems.Length > 0)
            await Task.WhenAll(normalItems.Select(RunOneAsync)).ConfigureAwait(true);
        return string.Format(text.Get("modsBulkSummary"), done, skipped, failures.Count)
            + (failures.Count == 0 ? "" : "\n" + string.Join("\n", failures));
    }
}

public sealed partial class WorkshopPane
{
    private bool _installingSelection;

    private async Task InstallSelectedAsync(WorkshopItem[] selected)
    {
        if (_installingSelection || XamlRoot is not { } root || _text is not { } text) return;
        _installingSelection = true;
        var theme = DialogTheme;
        var catalog = _items;
        try
        {
            var targets = LauncherWorkshopStore.LoadDeployedBuilds().Where(b => selected.Any(i => WorkshopBatch.Supports(i, b))).ToArray();
            var list = new StackPanel { Spacing = 6 };
            list.Children.Add(LauncherDialog.Text(T("modsBatchTip", ""), theme));
            var choices = new List<(ModTargetBuild Build, CheckBox Box)>();
            foreach (var target in targets)
            {
                var compatible = selected.Where(i => WorkshopBatch.Supports(i, target)).ToList();
                var box = new CheckBox { Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"{target.Repo} · {target.Version} · {target.BuildId} ({compatible.Count}/{selected.Length})" },
                    IsChecked = targets.Length == 1, HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetAutomationId(box, "WorkshopBatchTarget" + choices.Count);
                choices.Add((target, box));
                list.Children.Add(box);
            }
            if (targets.Length == 0) list.Children.Add(LauncherDialog.Text(T("workshopModNoReposBody", "—"), theme));
            var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
            list.Children.Add(summary);
            var batchCompanions = LauncherWorkshopStore.CollectBatchCompanions(
                selected, catalog, _installedRecords, BuiltInPluginIds(), LoadedPluginVersions())
                .Where(c => c.State != WorkshopCompanionState.Unavailable || c.Declaration.Required)
                .ToList();
            CompanionSelectionSection? companionSection = batchCompanions.Count > 0
                ? WorkshopModDialogs.BuildCompanionSection(batchCompanions, theme, _language, T,
                    s => SoundRequested?.Invoke(this, s), "BatchCompanionPlugin")
                : null;
            if (companionSection is not null)
            {
                companionSection.Root.Margin = new Thickness(0, 6, 0, 0);
                list.Children.Add(companionSection.Root);
            }
            LauncherCornerStyle.Sweep(list, theme.Rounded);
            var confirm = LauncherDialog.Create(root, theme, T("modsChooseTarget", ""), LauncherDialog.Scroll(list, maxHeight: companionSection is not null ? 380 : 340),
                primaryButtonText: T("workshopInstall", "安装"), closeButtonText: T("cancel", "取消"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(confirm, "WorkshopBatchDialog");
            void Update()
            {
                var builds = choices.Where(c => c.Box.IsChecked == true).Select(c => c.Build).ToArray();
                confirm.IsPrimaryButtonEnabled = builds.Length > 0;
                if (companionSection is not null)
                {
                    var supportedCompanionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in selected)
                    {
                        if (builds.Any(b => WorkshopBatch.Supports(item, b)))
                        {
                            foreach (var comp in item.CompanionPlugins)
                                supportedCompanionIds.Add(comp.Id);
                        }
                    }
                    bool anyVisible = false;
                    foreach (var (comp, card, _) in companionSection.Rows)
                    {
                        bool visible = builds.Length > 0 && supportedCompanionIds.Contains(comp.Declaration.Id);
                        card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                        if (visible) anyVisible = true;
                    }
                    companionSection.Root.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
                }
                var lines = new List<string>();
                foreach (var item in selected)
                {
                    string line = item.LocalizedTitle(_language);
                    int supported = builds.Count(b => WorkshopBatch.Supports(item, b));
                    if (builds.Length > 1 || builds.Length != supported) line += $" · {supported}/{builds.Length}";
                    if (supported > 0 && builds.Where(b => WorkshopBatch.Supports(item, b)).All(b =>
                        _installedRecords.Any(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) &&
                            LauncherWorkshopStore.MatchesTargetBuild(r, b))))
                        line += " · " + T("workshopModRepoInstalled", "已安装");
                    var deps = WorkshopModDialogs.Requirements(item, catalog, _language);
                    if (deps.Length != 0) line += " · " + string.Join(" + ", deps.Select(d => d.Name));
                    if (item.BackupNotice) line += "\n" + item.LocalizedBackupNotice(_language, T("workshopBackupNoticeDefault", ""));
                    lines.Add(line);
                }
                summary.Text = string.Join("\n", lines);
            }
            foreach (var choice in choices) choice.Box.Click += (_, _) => Update();
            Update();
            if (await LauncherDialog.ShowSerializedAsync(confirm, "workshop") != ContentDialogResult.Primary) return;
            var selectedCompanions = companionSection?.GetSelectedPlugins() ?? [];
            var messages = new List<string>();
            using (var operation = LauncherRuntime.PortOperation.TryEnter())
            {
                if (operation == null) { StatusText.Text = T("repoAdoptBusy", ""); return; }
                using var cache = DownloadPackageCache.BeginBatch();
                var work = choices.Where(c => c.Box.IsChecked == true)
                    .Select(c => (c.Build, Items: selected.Where(i => WorkshopBatch.Supports(i, c.Build)).ToArray())).ToArray();
                int count = work.Sum(entry => entry.Items.Length) + selectedCompanions.Count;
                int offset = 0;
                using (var transfer = StartTransfer())
                {
                    try
                    {
                        foreach (var (build, compatible) in work)
                        {
                            transfer.Token.ThrowIfCancellationRequested();
                            transfer.Stage(build.Repo + " · " + build.Version, offset + 1, count);
                            messages.Add($"{build.Repo} · {build.Version}\n" + await WorkshopBatch.InstallAsync(
                                compatible, build, catalog, text, note => StatusText.Text = note, transfer.Token,
                                (caption, index) => transfer.StartStep($"{caption} · {build.Version}", offset + index, count)));
                            offset += compatible.Length;
                        }

                        if (selectedCompanions.Count > 0)
                        {
                            var latestRecords = LauncherWorkshopRegistry.Default().Load();
                            var installedModIds = latestRecords
                                .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase) &&
                                            LauncherWorkshopStore.IsRecordPresentOnDisk(r) &&
                                            work.Any(entry => LauncherWorkshopStore.MatchesTargetBuild(r, entry.Build) &&
                                                entry.Items.Any(item => item.Id.Equals(r.Id, StringComparison.OrdinalIgnoreCase) &&
                                                    item.Version == r.Version)))
                                .Select(r => r.Id)
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);

                            var companionLines = new List<string>();
                            foreach (var companion in selectedCompanions)
                            {
                                transfer.Token.ThrowIfCancellationRequested();
                                bool anyRequestingModInstalled = selected.Any(m =>
                                    installedModIds.Contains(m.Id) &&
                                    m.CompanionPlugins.Any(c => string.Equals(c.Id, companion.Id, StringComparison.OrdinalIgnoreCase)));
                                if (!anyRequestingModInstalled)
                                {
                                    offset++;
                                    continue;
                                }
                                string compTitle = companion.LocalizedTitle(_language);
                                string stepLabel = string.Format(T("workshopCompanionInstalling", "正在安装配套插件「{0}」…"), compTitle);
                                StatusText.Text = stepLabel;
                                offset++;
                                var stepProgress = transfer.StartStep(stepLabel, offset, count);
                                var compRes = await InstallOrUpdatePluginWithHostAsync(companion, stepProgress, transfer.Token)
                                    .ConfigureAwait(true);
                                companionLines.Add(compRes.Ok && compRes.PendingRestart
                                    ? $"{compTitle} · {compRes.Message}"
                                    : compRes.Ok
                                    ? string.Format(T("workshopCompanionInstalledSummary", "配套插件已就绪：{0}"), compTitle)
                                    : string.Format(T("workshopCompanionFailed", "配套插件「{0}」安装失败：{1}"), compTitle, compRes.Message));
                            }
                            if (companionLines.Count > 0)
                                messages.Add(T("workshopCompanionHeading", "配套启动器插件") + "\n" + string.Join("\n", companionLines));
                        }
                    }
                    finally
                    {
                        ReloadLocalState();
                        RenderList();
                        ModsChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            string results = string.Join("\n\n", messages);
            if (PresentTransferResult(results))
                await LauncherDialog.ShowSerializedAsync(LauncherDialog.Create(root, theme, T("workshopInstall", "安装"),
                    LauncherDialog.Scroll(LauncherDialog.Text(results, theme)),
                    closeButtonText: T("close", "关闭")), "workshop");
        }
        catch (OperationCanceledException) { PresentTransferResult(T("consoleStateCancelled", "已取消")); }
        catch (Exception error) { PresentTransferResult(error.Message); }
        finally { _installingSelection = false; }
    }
}
