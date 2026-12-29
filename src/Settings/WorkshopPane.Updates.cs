using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private IReadOnlyList<WorkshopItem>? _modUpdateCatalog;
    private int _modCheckGeneration;
    private bool _showingModUpdates;

    internal event Action<int>? ModUpdateCountChanged;
    internal event Action<string>? WorkshopCheckFailed;
    internal event Action<IReadOnlyList<WorkshopPluginUpdate>>? PluginUpdatesChanged;
    internal event Action<WorkshopModUpdate, ModUpdatePhase, double, string>? ModUpdateProgressChanged;

    private void ReportUpdate(WorkshopModUpdate update, ModUpdatePhase phase, double ratio = 0, string message = "")
    {
        if (!_lifetime.IsCancellationRequested)
            ModUpdateProgressChanged?.Invoke(update, phase, ratio, message);
    }

    internal event Action<IReadOnlyList<WorkshopItem>, IReadOnlyList<WorkshopModUpdate>>? CatalogChecked;

    internal Task CheckModUpdatesAsync(CancellationToken cancellation) =>
        RecountModUpdatesAsync(refresh: true, cancellation);

    internal Task RefreshUpdatesAsync() =>
        RecountModUpdatesAsync(refresh: true, cancellation: _lifetime, interactive: true);

    private static List<WorkshopInstalledRecord> ReadUpdateInventory()
    {
        // The normal display path can tolerate a damaged ledger. Update checks must not
        // mistake an unreadable ledger for a successful check with nothing installed.
        lock (LauncherWorkshopRegistry.MutationGate)
            return LauncherWorkshopRegistry.Default().ReadInventory();
    }

    private async Task<IReadOnlyList<WorkshopModUpdate>> RecountModUpdatesAsync(
        bool refresh = false, CancellationToken cancellation = default, bool interactive = false)
    {
        if (WorkshopOffline)
        {
            if (interactive) throw new System.Net.Http.HttpRequestException(CatalogReadOnlyMessage);
            if (refresh) WorkshopCheckFailed?.Invoke(CatalogReadOnlyMessage);
            return [];
        }
        if (!refresh && _modUpdateCatalog is null) return [];
        var catalog = _modUpdateCatalog ?? [];
        int generation = ++_modCheckGeneration;
        try
        {
            var records = await Task.Run(ReadUpdateInventory, cancellation);
            IReadOnlyList<WorkshopModUpdate> updates = [];
            IReadOnlyList<ModTargetBuild> builds = [];
            bool hasMods = records.Any(r => r.Kind == "mod" && r.SourceType == "workshop");
            bool fetch = refresh && (hasMods || records.Any(IsWorkshopPlugin));
            if (fetch)
                catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(cancellation)).Items;
            if (hasMods)
            {
                if (refresh)
                    await Task.Run(() => LauncherWorkshopRegistry.Default().UpgradeDependencies(catalog), cancellation);
                (builds, updates) = await Task.Run(() =>
                {
                    var deployed = LauncherWorkshopStore.LoadDeployedBuilds();
                    return (deployed, LauncherWorkshopStore.FindModUpdates(catalog, records, deployed));
                }, cancellation);
            }
            if (generation != _modCheckGeneration || cancellation.IsCancellationRequested || _lifetime.IsCancellationRequested)
                return [];
            _modUpdateCatalog = catalog;
            var plugins = FindPluginUpdates(catalog, records);
            if (fetch && _loadedOnce && !_loading)
            {
                // Keep the workshop buttons on the same package as the update center.
                _items = [.. catalog, .. _items.Where(item => item.Kind == "theme")];
                _extensionsUnavailable = false;
                _catalogNotice = null;
                _inventoryGeneration++;
                _installedRecords = records;
                _packBuilds = builds;
                RenderList();
            }
            CatalogChecked?.Invoke(catalog, updates);
            PluginUpdatesChanged?.Invoke(plugins);
            ModUpdateCountChanged?.Invoke(WorkshopModUpdate.ModCount(updates));
            return updates;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Workshop update check failed: {error.Message}");
            if (generation != _modCheckGeneration || cancellation.IsCancellationRequested || _lifetime.IsCancellationRequested)
                return [];
            WorkshopCheckFailed?.Invoke(T("workshopExtensionsLoadFailed", "无法加载 Mod 和插件目录，请检查网络或代理设置后重试。"));
            if (interactive) throw;
            return [];
        }
    }

    private async Task<bool> ConfirmMissingSnapshotAsync(XamlRoot root, LauncherDialogTheme theme,
        WorkshopModUpdate update, string warning)
    {
        if (_lifetime.IsCancellationRequested) return false;
        var build = update.Build;
        string target = $"{update.Item.LocalizedTitle(_language)} · {build.Repo} · {build.Version} · {build.BuildId}";
        string change = LauncherWorkshopStore.IsPandaMartLayoutFix(update.Installed, update.Item)
            ? $"PandaMart v8 · {update.Installed.InstallLayout} → {update.Item.InstallLayout}"
            : $"{update.Installed.Version} → {update.Item.Version}";
        var dialog = LauncherDialog.Create(root, theme, T("workshopModUpdateTitle", "模组更新"),
            LauncherDialog.Scroll(LauncherDialog.Text($"{target}\n{change}\n\n{warning}", theme)),
            primaryButtonText: LauncherWorkshopStore.Loc(_language, "仍要更新", "仍要更新",
                "Update anyway", "それでも更新する"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        return await LauncherDialog.ShowSerializedAsync(dialog, "workshop") == ContentDialogResult.Primary &&
            !_lifetime.IsCancellationRequested;
    }

    internal async Task ShowModUpdatesAsync(XamlRoot root, WorkshopInstalledRecord? selectedInstall = null,
        IReadOnlyList<WorkshopInstalledRecord>? selection = null, Func<bool>? pageActive = null)
    {
        if (_showingModUpdates || _lifetime.IsCancellationRequested) return;
        var theme = DialogTheme;
        string title = T("workshopModUpdateTitle", "模组更新");
        bool Current() => !_lifetime.IsCancellationRequested && XamlRoot == root && pageActive?.Invoke() != false;
        async Task Notice(string message) => await LauncherDialog.TryShowSerializedAsync(
            LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap,
            }), closeButtonText: T("close", "关闭"), defaultButton: ContentDialogButton.Close, useNativeTitle: true), "workshop", Current);

        _showingModUpdates = true;
        try
        {
            if (!Current()) return;
            if (WorkshopOffline)
            {
                await Notice(CatalogReadOnlyMessage);
                return;
            }
            int expected = _modCheckGeneration + 1;
            var updates = await RecountModUpdatesAsync(refresh: _modUpdateCatalog is null || selectedInstall is not null || selection is not null,
                cancellation: _lifetime, interactive: true);
            if (!Current()) return;
            if (expected != _modCheckGeneration)
            {
                await Notice(PackChangedMessage);
                return;
            }
            if (selectedInstall is not null) updates = WorkshopModUpdate.InScope(updates, [selectedInstall]);
            if (selection is not null) updates = WorkshopModUpdate.InScope(updates, selection);
            if (updates.Count == 0)
            {
                await Notice(selectedInstall is null ? T("workshopModUpdateEmpty", "已没有可更新的模组。")
                    : T("modsNoUpgrade", "此安装当前没有可用的兼容更新。"));
                return;
            }

            var catalog = _modUpdateCatalog!;
            if (updates.Any(update => update.Item.Pack is not null))
            {
                updates = await ChooseUpdateRouteAsync(updates, Current);
                if (updates.Count == 0 || !Current()) return;
                if (catalog != _modUpdateCatalog)
                {
                    await Notice(PackChangedMessage);
                    return;
                }
            }
            var approved = new Dictionary<WorkshopModUpdate, IReadOnlyList<WorkshopItem>>();
            var selected = await ConfirmModUpdatesAsync(root, theme, title, updates, catalog, approved);
            if (selected.Length == 0 || !Current()) return;
            if (catalog != _modUpdateCatalog)
            {
                await Notice(T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。"));
                return;
            }
            using var updateLease = LauncherRuntime.PortOperation.TryEnterUpdate();
            if (updateLease is null)
            {
                await Notice(T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
                return;
            }
            // Run mod updates without blocking or being blocked by repository updates.
            // Shared concurrency slots and per-repo write locks prevent conflicts.
            using var cacheBatch = DownloadPackageCache.BeginBatch();
            var coordinator = LauncherRuntime.UpdateCoordinator;
            string summary;
            bool complete;
            var withoutRollback = new HashSet<WorkshopModUpdate>();
            using (var transfer = StartTransfer())
            {
                var pending = selected.ToHashSet();
                async Task<(bool Ok, string Message)> ApplyOne(WorkshopModUpdate update, int index)
                {
                    string key = ItemKey("mod", update.Item.Id);
                    if (_states.TryGetValue(key, out var row) && (row.Busy || row.CheckingConflicts))
                        return (false, T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
                    string titleText = update.Item.LocalizedTitle(_language);
                    using var taskHandle = coordinator.Track("mod", titleText, update.Build.Repo, update.Build.Repo);
                    using var downloadScope = LauncherDownloadGate.Bind(taskHandle.Id);
                    using var modCts = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token, taskHandle.Token);
                    taskHandle.ReportQueued(T("updatesQueued", "排队中"));
                    IDisposable? slot = null;
                    var state = new RowState { Activity = transfer };
                    try
                    {
                        slot = await coordinator.AcquireSlotAsync(modCts.Token).ConfigureAwait(true);
                        modCts.Token.ThrowIfCancellationRequested();
                        ReloadLocalState();
                        taskHandle.ReportStatus(T("workshopDownloading", "正在下载并校验安装包…"));
                        transfer.ActiveUpdate = update;
                        transfer.Stage($"{titleText} · {update.Build.Repo}", index, selected.Length);
                        var picker = new ModRepoPickerResult(true, false, [update.Build], []);
                        using (LauncherWorkshopStore.PushByteProgress((received, total) => taskHandle.ReportBytes(received, total)))
                        {
                            await ApplyModSelectionAsync(update.Item, picker, state, catalog, root, theme,
                                update: update, approvedDependencies: approved[update], batchToken: modCts.Token);
                        }
                        pending.Remove(update);
                        if (state.RollbackUnavailable) withoutRollback.Add(update);
                        ReportUpdate(update, state.IsError ? ModUpdatePhase.Failed : ModUpdatePhase.Done, message: state.Message);
                        taskHandle.Complete(!state.IsError,
                            state.IsError ? state.Message : T("updatesDone", "已完成"));
                        return (!state.IsError, state.Message);
                    }
                    catch (OperationCanceledException) when (taskHandle.Token.IsCancellationRequested && !transfer.Token.IsCancellationRequested)
                    {
                        pending.Remove(update);
                        ReportUpdate(update, ModUpdatePhase.Idle);
                        taskHandle.Cancelled(T("consoleStateCancelled", "已取消"));
                        return (false, T("consoleStateCancelled", "已取消"));
                    }
                    catch (OperationCanceledException)
                    {
                        taskHandle.Cancelled(T("consoleStateCancelled", "已取消"));
                        throw;
                    }
                    catch (Exception error)
                    {
                        taskHandle.Complete(false, error.Message);
                        throw;
                    }
                    finally
                    {
                        slot?.Dispose();
                        if (ReferenceEquals(transfer.ActiveUpdate, update))
                            transfer.ActiveUpdate = null;
                        state.Activity = null;
                    }
                }

                try
                {
                    foreach (var update in selected) ReportUpdate(update, ModUpdatePhase.Queued);
                    var results = await LauncherWorkshopStore.RunModUpdatesAsync(selected,
                        T("workshopModUpdateDependency", "前置依赖缺失或已变更，请在创意工坊中核对。"), ApplyOne, transfer.Token);
                    if (_lifetime.IsCancellationRequested) return;
                    int done = results.Count(r => r.Ok);
                    complete = done == selected.Length && !transfer.Token.IsCancellationRequested;
                    summary = complete ? $"{T("modsUpdateDone", "已更新")} · {done}" :
                        string.Format(T("workshopModUpdateSummary", "已更新 {0} 项，失败 {1} 项，未完成 {2} 项。"),
                        done, results.Count - done, selected.Length - results.Count);
                    if (transfer.Token.IsCancellationRequested) summary = T("consoleStateCancelled", "已取消") + "\n" + summary;
                    foreach (var (update, _, message) in results.Where(r => !r.Ok || withoutRollback.Contains(r.Update)))
                    {
                        // Failed dependencies can skip ApplyOne entirely.
                        if (pending.Remove(update)) ReportUpdate(update, ModUpdatePhase.Failed, message: message);
                        summary += $"\n\n{update.Item.LocalizedTitle(_language)} · {update.Build.Repo} · {update.Build.BuildId}\n{message}";
                    }
                }
                finally
                {
                    foreach (var update in pending) ReportUpdate(update, ModUpdatePhase.Idle);
                    _ = RecountModUpdatesAsync();
                }
            }
            if (PresentTransferResult(summary) && (!complete || withoutRollback.Count != 0)) await Notice(summary);
        }
        catch (OperationCanceledException) { PresentTransferResult(T("consoleStateCancelled", "已取消")); }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Mod update failed: {error.Message}");
            if (_lifetime.IsCancellationRequested) return;
            string message = T("modsCheckFailed", "无法核对模组状态，请稍后重试。");
            if (pageActive is not null ? Current() : PresentTransferResult(message)) await Notice(message);
        }
        finally { _showingModUpdates = false; }
    }
}
