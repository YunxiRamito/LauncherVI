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
        item.Kind == "mod" && item.Pack is null && item.TryPackage(out _) && LauncherVersionRequirement.Allows(item.MinLauncherVersion) &&
        LauncherWorkshopStore.IsCompatibleWorkshopPackage(item) &&
        (item.TargetRepos.Count == 0 || item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase)) &&
        LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, build) &&
        (!LauncherWorkshopStore.IsXboxTrigger(item.Id) || LauncherWorkshopStore.SupportsXboxTrigger(build));

    internal static async Task<string> InstallAsync(LauncherUpdateCoordinator coordinator, IReadOnlyList<WorkshopItem> selection, ModTargetBuild target,
        IReadOnlyList<WorkshopItem> catalog, LauncherText text, Action<string> status, CancellationToken token,
        Func<string, int, IProgress<double>>? onStep = null, Action<int, int, int>? onCompleted = null,
        IDictionary<string, LauncherUpdateCoordinator.UpdateTaskHandle>? preQueuedHandles = null,
        IReadOnlyDictionary<string, string[]>? packSelections = null, LauncherSessionState.Snapshot? deploymentLogin = null)
    {
        using var cache = DownloadPackageCache.BeginBatch();
        string language = text.Language;
        int done = 0, skipped = 0;
        var failures = new List<string>();
        var warnings = new List<string>();
        // Scoped to this target build. Two targets may require the same mod independently.
        var installs = new Dictionary<string, Lazy<Task<string?>>>(StringComparer.OrdinalIgnoreCase);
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

        // Only work required by multiple roots needs its own cancellation and pause controls.
        var sharedIds = orderedSelection.SelectMany(root =>
                LauncherWorkshopCatalogParser.ResolveDependencies(root, catalog, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                    .MissingDependencies.Append(root).Select(step => step.Id).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gate = new object();
        async Task RunOneAsync((WorkshopItem Item, int Index, string Title, LauncherUpdateCoordinator.UpdateTaskHandle Handle, bool HighPriority) entry)
        {
            var (item, itemIndex, title, rootTask, _) = entry;
            using var rootScope = rootTask;
            using var downloadScope = rootTask.BindDownload();
            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(token, rootTask.Token);
            IDisposable? slot = null;
            try
            {
                slot = await coordinator.AcquireSlotAsync(itemCts.Token).ConfigureAwait(true);
                itemCts.Token.ThrowIfCancellationRequested();

                // Packs may only be explicit deployment roots, never implicit batch dependencies.
                var components = packSelections?.GetValueOrDefault(item.Id);
                bool supported = item.Pack is null ? Supports(item, target) :
                    components is { Length: > 0 } && LauncherWorkshopStore.SupportsDeploymentPack(item, target);
                if (!LauncherWorkshopStore.LoadDeployedBuilds().Contains(target) || !supported)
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
                    graph.MissingDependencies.Any(dep => !Supports(dep, target) ||
                        existing.Any(r => r.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase))))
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

                // A waiter must not own a slot needed by the dependency it is waiting for.
                slot.Dispose();
                slot = null;
                async Task<string?> InstallStepAsync(WorkshopItem step, LauncherUpdateCoordinator.UpdateTaskHandle handle,
                    CancellationToken stepToken)
                {
                    using var stepSlot = await coordinator.AcquireSlotAsync(stepToken).ConfigureAwait(true);
                    stepToken.ThrowIfCancellationRequested();
                    string source = step.Pack != null ? text.Get("workshopInstall") :
                        DownloadPackageCache.Contains(step.PackageSha256, step.SizeBytes)
                            ? text.Get("modsFromCache") : text.Get("workshopDownloading");
                    var stepTitle = step.LocalizedTitle(language);
                    var label = stepTitle + " · " + source;
                    status(label);
                    var progress = handle == rootTask ? onStep?.Invoke(label, itemIndex) : null;
                    handle.ReportStatus(source);
                    var meter = new LauncherWorkshopStore.TransferProgress(progress, handle.ReportBytes);
                    bool installed;
                    if (step.Pack != null)
                    {
                        var result = await LauncherWorkshopStore.InstallDeploymentPackUnderOperationAsync(
                            step, target, components, language, stepToken, handle.ReportBytes);
                        if (!result.Ok) return result.Message;
                        installed = result.DownloadedComponentCount > 0;
                        if (deploymentLogin is not null && result.Record is { } record &&
                            UrsaActivation.ShouldActivate(step, record, null, null))
                        {
                            // The wizard already holds the exclusive operation. A failure
                            // to activate does not undo the completed installation.
                            handle.ReportStatus(WorkshopPackActivation.Checking(language));
                            var activation = await WorkshopPackActivation.RunAsync(step, record,
                                new UrsaLicenseSession(stepToken), deploymentLogin, () => !stepToken.IsCancellationRequested,
                                stepToken, WorkshopPackActivation.NewTrace(UrsaActivation.Origin.Deployment));
                            if (activation.State != UrsaActivation.Outcome.Activated)
                                lock (gate) warnings.Add(stepTitle + " · " + WorkshopPackActivation.Message(activation, language));
                        }
                    }
                    else
                    {
                        var result = await LauncherWorkshopStore.SyncModUnderOperationAsync(step, [target], [], meter, stepToken,
                            language: language, dependencyCatalog: catalog);
                        if (!result.Ok) return result.Summary;
                        installed = result.InstalledCount > 0;
                    }
                    if (installed)
                        _ = LauncherWorkshopClient.ReportDownloadAsync(step.Id, step.Kind, CancellationToken.None);
                    return null;
                }

                async Task<string?> InstallSharedAsync(WorkshopItem step)
                {
                    using var handle = coordinator.Track("mod", step.LocalizedTitle(language), target.Repo, target.Repo,
                        isUpdate: false, parent: token);
                    using var scope = handle.BindDownload();
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, handle.Token);
                    try
                    {
                        var error = await InstallStepAsync(step, handle, linked.Token);
                        handle.Complete(error == null, error ?? text.Get("updatesDone"));
                        return error;
                    }
                    catch (OperationCanceledException)
                    {
                        handle.Cancelled(text.Get("consoleStateCancelled"));
                        throw;
                    }
                    catch (Exception error)
                    {
                        handle.Complete(false, error.Message);
                        return error.Message;
                    }
                }

                string? problem = null;
                foreach (var step in order)
                {
                    itemCts.Token.ThrowIfCancellationRequested();
                    if (!sharedIds.Contains(step.Id))
                    {
                        problem = await InstallStepAsync(step, rootTask, itemCts.Token);
                        if (problem != null) break;
                        continue;
                    }
                    var candidate = new Lazy<Task<string?>>(() => InstallSharedAsync(step));
                    Lazy<Task<string?>> shared;
                    lock (gate)
                    {
                        installs.TryAdd(step.Id, candidate);
                        shared = installs[step.Id];
                    }
                    try
                    {
                        problem = await shared.Value.WaitAsync(itemCts.Token).ConfigureAwait(true);
                        itemCts.Token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (!itemCts.IsCancellationRequested)
                    {
                        problem = text.Get("workshopModUpdateDependency");
                    }
                    if (problem != null) break;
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
                rootTask.Cancelled(text.Get("consoleStateCancelled"));
                lock (gate) failures.Add(title + " · " + text.Get("consoleStateCancelled"));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                rootTask.Cancelled(text.Get("consoleStateCancelled"));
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

        var queued = new List<(WorkshopItem Item, int Index, string Title,
            LauncherUpdateCoordinator.UpdateTaskHandle Handle, bool HighPriority)>(orderedSelection.Length);
        try
        {
            foreach (var item in orderedSelection)
            {
                token.ThrowIfCancellationRequested();
                string title = item.LocalizedTitle(language);
                bool highPriority = IsHighPriorityMod(item);
                var handle = preQueuedHandles is not null && preQueuedHandles.Remove(item.Id, out var existing)
                    ? existing
                    : coordinator.Track(string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ? "plugin" : "mod",
                        title, target.Repo, target.Repo, isUpdate: false);
                queued.Add((item, queued.Count + 1, title, handle, highPriority));
                handle.ReportQueued(text.Get("updatesQueued"));
            }

            await Task.WhenAll(queued.Where(q => q.HighPriority).Select(RunOneAsync)).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            await Task.WhenAll(queued.Where(q => !q.HighPriority).Select(RunOneAsync)).ConfigureAwait(true);
        }
        finally
        {
            // Keep the batch cache and operation lock until every started dependency settles.
            try { await Task.WhenAll(installs.Values.Where(lazy => lazy.IsValueCreated).Select(lazy => lazy.Value)); }
            catch (OperationCanceledException) { } // Individual cancellations were accounted for above.
            // Phase one may have been cancelled before phase two ever took ownership.
            foreach (var entry in queued)
            {
                if (token.IsCancellationRequested) entry.Handle.Cancelled(text.Get("consoleStateCancelled"));
                entry.Handle.Dispose();
            }
        }
        onCompleted?.Invoke(done, skipped, failures.Count);
        return string.Format(text.Get("modsBulkSummary"), done, skipped, failures.Count)
            + (failures.Count == 0 ? "" : "\n" + string.Join("\n", failures))
            + (warnings.Count == 0 ? "" : "\n" + string.Join("\n", warnings));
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
        int generation = _cardGeneration;
        string category = _kindFilter, query = _searchQuery;
        bool Current() => !_lifetime.IsCancellationRequested && IsWorkshopPageActive &&
            XamlRoot == root && generation == _cardGeneration && category == _kindFilter && query == _searchQuery &&
            selected.All(CanInstallCatalogItem);
        try
        {
            if (!Current()) return;
            var targets = await Task.Run(() => LauncherWorkshopStore.LoadDeployedBuilds()
                .Where(b => selected.Any(i => WorkshopBatch.Supports(i, b))).ToArray(), _lifetime);
            if (!Current()) return;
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
            var preview = new WorkshopInstallPreview(_updateTracker, theme, T, _language, s => SoundRequested?.Invoke(this, s), Current);
            list.Children.Add(preview.View);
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
                var plan = new List<(WorkshopItem, IReadOnlyList<ModTargetBuild>, IReadOnlyList<WorkshopModDialogs.Requirement>)>();
                foreach (var item in selected)
                {
                    string line = item.LocalizedTitle(_language);
                    var eligible = builds.Where(b => WorkshopBatch.Supports(item, b)).ToArray();
                    int supported = eligible.Length;
                    if (builds.Length > 1 || builds.Length != supported) line += $" · {supported}/{builds.Length}";
                    var pending = eligible.Where(b => !_installedRecords.Any(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) &&
                        LauncherWorkshopStore.MatchesTargetBuild(r, b))).ToArray();
                    if (supported > 0 && pending.Length == 0)
                        line += " · " + T("workshopModRepoInstalled", "已安装");
                    var deps = WorkshopModDialogs.Requirements(item, catalog, _language);
                    if (pending.Length != 0) plan.Add((item, pending, deps));
                    if (deps.Length != 0) line += " · " + string.Join(" + ", deps.Select(d => d.Name));
                    if (item.BackupNotice) line += "\n" + item.LocalizedBackupNotice(_language, T("workshopBackupNoticeDefault", ""));
                    lines.Add(line);
                }
                summary.Text = string.Join("\n", lines);
                preview.SetPlan(plan, []);
            }
            foreach (var choice in choices) choice.Box.Click += (_, _) => Update();
            Update();
            if (await LauncherDialog.TryShowSerializedAsync(confirm, "workshop", Current) != ContentDialogResult.Primary ||
                !Current()) return;
            var selectedCompanions = companionSection?.GetSelectedPlugins() ?? [];
            var messages = new List<string>();
            bool needsAttention = false;
            int installed = 0;
            using (var operation = _deployment.TryEnter())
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
                            messages.Add($"{build.Repo} · {build.Version}\n" + await WorkshopBatch.InstallAsync(_updateTracker,
                                compatible, build, catalog, text, note => StatusText.Text = note, transfer.Token,
                                (caption, index) => transfer.StartStep($"{caption} · {build.Version}", offset + index, count),
                                (done, skipped, failed) =>
                                {
                                    installed += done;
                                    needsAttention |= skipped != 0 || failed != 0;
                                }));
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
                                    needsAttention = true;
                                    companionLines.Add(companion.LocalizedTitle(_language) + " · " + T("workshopModUpdateDependency", ""));
                                    offset++;
                                    continue;
                                }
                                string compTitle = companion.LocalizedTitle(_language);
                                string stepLabel = string.Format(T("workshopCompanionInstalling", "正在安装配套插件「{0}」…"), compTitle);
                                StatusText.Text = stepLabel;
                                offset++;
                                var stepProgress = transfer.StartStep(stepLabel, offset, count);
                                using var pluginTask = _updateTracker.Track("plugin", compTitle,
                                    T("workshopCompanionHeading", "配套启动器插件"), isUpdate: false);
                                using var scope = pluginTask.BindDownload();
                                var meter = new LauncherWorkshopStore.TransferProgress(stepProgress, pluginTask.ReportBytes);
                                using var linked = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token, pluginTask.Token);
                                WorkshopOperationResult compRes;
                                try
                                {
                                    compRes = await InstallOrUpdatePluginWithHostAsync(companion, meter, linked.Token)
                                        .ConfigureAwait(true);
                                    pluginTask.Complete(compRes.Ok, compRes.Message);
                                }
                                catch (OperationCanceledException)
                                {
                                    pluginTask.Cancelled(T("consoleStateCancelled", "已取消"));
                                    transfer.Token.ThrowIfCancellationRequested();
                                    compRes = new(false, T("consoleStateCancelled", "已取消"));
                                }
                                needsAttention |= !compRes.Ok || compRes.PendingRestart;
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
                        _batchSelectMode = false;
                        ReloadLocalState();
                        RenderList();
                        _installNotifications.ModsChanged();
                    }
                }
            }
            string results = needsAttention ? string.Join("\n\n", messages) : $"{T("workshopInstalledOk", "安装完成")} · {installed}";
            if (PresentTransferResult(results) && needsAttention)
                await LauncherDialog.ShowSerializedAsync(LauncherDialog.Create(root, theme, T("workshopInstall", "安装"),
                    LauncherDialog.Scroll(LauncherDialog.Text(results, theme)),
                    closeButtonText: T("close", "关闭")), "workshop");
        }
        catch (OperationCanceledException) { PresentTransferResult(T("consoleStateCancelled", "已取消")); }
        catch (Exception error) { PresentTransferResult(error.Message); }
        finally { _installingSelection = false; }
    }
}
