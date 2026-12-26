using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// 本地仓库的破坏性动作：单版本卸载、整仓卸载、切换当前版本。
/// <para>
/// 卸载顺序是刻意的：先按 <see cref="LauncherRepositoryRemoval.PlanVersionRemoval"/> 的计划删文件，
/// 确认删干净之后才通过 <see cref="LauncherRepositoryRemoval.CommitRemoval"/> 提交登记变更
/// （<c>launcher-builds.json</c> + <c>settings.json</c>）。文件删不掉时一个字段都不动，
/// 列表里仍然保留，用户可关闭占用后重试，不会出现列表与磁盘状态不一致。
/// </para>
/// </summary>
public sealed partial class RepositoryManagePane
{
    private bool _uninstallDialogOpen;

    /// <summary>
    /// 协议激活入口（<c>ramirinkovi://action/delete-repo?repo=...</c>）：定位目标仓库并弹出原生卸载确认弹窗，
    /// 由用户在界面上亲自确认是否删除文件或取消。绝不绕过确认直接删除磁盘文件。
    /// </summary>
    internal async Task<string> RequestUninstallByRepoAsync(string repoId)
    {
        if (string.IsNullOrWhiteSpace(repoId) || _busy || _uninstallDialogOpen)
            return "unavailable";

        Reload();
        // 等待本轮目录扫描把已装仓库列表填好（最多 2 秒），避免冷启动时列表尚未就绪。
        var deadline = Environment.TickCount64 + 2000;
        LocalRepository? repository = null;
        while (Environment.TickCount64 < deadline)
        {
            repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, repoId));
            if (repository is not null && XamlRoot is not null)
                break;
            await Task.Delay(60).ConfigureAwait(true);
        }

        if (repository is null || XamlRoot is null)
            return "unavailable";

        _focusRepo = repository.Repo;
        RefreshDetail();
        return await UninstallCoreAsync(repository, targetVersion: null);
    }

    internal async Task RequestRetiredVersionUninstallAsync(string repoId, string versionId, Action<string> report)
    {
        if (_busy || _uninstallDialogOpen)
            return;

        // 只接受仍为下架或不兼容的精确版本。空版本或找不到目标时绝不能降级成整仓卸载。
        _catalog = LauncherRuntime.RepositoryCatalog;
        if (string.IsNullOrWhiteSpace(repoId) || string.IsNullOrWhiteSpace(versionId) ||
            _catalog?.Find(repoId)?.Versions.Any(v => (v.Retired || !v.IsLauncherCompatible) && Same(v.Name, versionId)) != true ||
            !LauncherInstalledBuilds.IsVersionInstalled(repoId, versionId))
        {
            report(_loc("repositoryRemoveFailed"));
            return;
        }

        Reload(scanDisk: false);
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, repoId));
        var target = repository?.Versions.FirstOrDefault(entry => Same(entry.Version, versionId));
        if (repository is null || target is null || XamlRoot is null)
        {
            report(_loc("repositoryRemoveFailed"));
            return;
        }

        // 选择器没有「同时删除着色器缓存」勾选框，不沿用隐藏页面的勾选状态。
        await UninstallCoreAsync(repository, target, report, allowShaderDeletion: false);
    }

    private async void UninstallRepo_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _uninstallDialogOpen)
            return;
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        if (repository is null)
            return;
        await UninstallCoreAsync(repository, targetVersion: null);
    }

    private Task UninstallVersionAsync(LocalRepository repository, LocalVersion version) =>
        UninstallCoreAsync(repository, targetVersion: version);

    internal Func<bool>? PortInUse { get; set; }

    private static RemovalProtection RemovalPaths(LauncherSettings settings, string repo, string? targetVersion)
    {
        var paths = new List<string>
        {
            settings.Saves.Dir, settings.Saves.BackupDir, settings.Ui.CustomRepositoryExecutable,
        };
        paths.AddRange(settings.Saves.PendingSlotSources.Values);
        foreach (var (key, port) in settings.Installed)
            if (!Same(key, repo) || Same(port.Source, "adopt") ||
                (!string.IsNullOrWhiteSpace(targetVersion) && !Same(port.Version, targetVersion)))
                paths.Add(port.PortDir);
        return new RemovalProtection(settings.EffectivePortsDir, paths);
    }

    private async Task<string> UninstallCoreAsync(LocalRepository repository, LocalVersion? targetVersion,
        Action<string>? report = null, bool allowShaderDeletion = true)
    {
        report ??= Notice;
        if (_busy || _uninstallDialogOpen || XamlRoot is null)
            return "unavailable";
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || PortInUse?.Invoke() == true)
        {
            report(_loc("shaderCleanupBusy"));
            return "unavailable";
        }

        var settings = LauncherRuntime.Settings;
        bool perPort = settings.Precompile.CacheMode == "perPort";
        var snapshots = repository.Versions.Select(ToSnapshot).ToList();

        // 先按“删文件 + 依据勾选决定是否删着色器”生成预览计划，供确认弹窗准确展示受影响版本与目录。
        bool hasRemovableShaders = targetVersion is null
            ? repository.ShaderDirectories.Count > 0
            : snapshots.Count <= 1
                ? repository.ShaderDirectories.Count > 0
                : perPort && targetVersion.ShaderDirectories.Count > 0;
        bool deleteShadersRequested = allowShaderDeletion && _deleteShaders && hasRemovableShaders;

        var previewPlan = LauncherRepositoryRemoval.PlanVersionRemoval(
            repository.Repo,
            snapshots,
            targetVersion?.Version,
            repoExtraInstallDirs: [repository.PrimaryDirectory],
            repoLevelShaderDirs: repository.RepoLevelShaderDirectories,
            perVersionShaderIsolation: perPort,
            deleteFiles: true,
            deleteShaders: deleteShadersRequested,
            dataDir: LauncherPaths.DataDir,
            gameDir: settings.GameDir,
            protection: RemovalPaths(settings, repository.Repo, targetVersion?.Version));

        // 也算一份“如果勾选删着色器会删哪些目录”的候选，以便未勾选时向用户提示哪些缓存将被保留。
        var shaderCandidatePlan = LauncherRepositoryRemoval.PlanVersionRemoval(
            repository.Repo,
            snapshots,
            targetVersion?.Version,
            repoExtraInstallDirs: [repository.PrimaryDirectory],
            repoLevelShaderDirs: repository.RepoLevelShaderDirectories,
            perVersionShaderIsolation: perPort,
            deleteFiles: true,
            deleteShaders: true,
            dataDir: LauncherPaths.DataDir,
            gameDir: settings.GameDir,
            protection: RemovalPaths(settings, repository.Repo, targetVersion?.Version));

        var theme = DialogTheme();
        string dialogTitle = targetVersion is not null
            ? _loc("repoManageConfirmVersionTitle")
            : _loc("repoManageConfirmTitle");

        var dialog = LauncherDialog.Create(
            XamlRoot,
            theme,
            dialogTitle,
            LauncherDialog.Scroll(
                BuildRemovalConfirmContent(repository, targetVersion, previewPlan, shaderCandidatePlan,
                    perPort, deleteShadersRequested, theme),
                maxHeight: 380),
            primaryButtonText: _loc("repoManageConfirmDeleteFiles"),
            secondaryButtonText: _loc("repoManageConfirmUnregister"),
            closeButtonText: _loc("cancel"),
            defaultButton: ContentDialogButton.Close);

        dialog.IsPrimaryButtonEnabled = previewPlan.DiskPlan.BlockedReason is null &&
            previewPlan.DiskPlan.Folders.Count != 0;

        ContentDialogResult answer;
        _uninstallDialogOpen = true;
        try
        {
            answer = await LauncherDialog.ShowSerializedAsync(dialog, "repo");
        }
        finally
        {
            _uninstallDialogOpen = false;
        }
        if (answer is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
            return "cancelled";
        if (PortInUse?.Invoke() == true)
        {
            report(_loc("shaderCleanupBusy"));
            return "unavailable";
        }

        if (settings != LauncherRuntime.Settings)
        {
            report(_loc("repositoryRemoveFailed"));
            return "failed";
        }

        bool deleteFiles = answer == ContentDialogResult.Primary;
        bool deleteShaders = deleteFiles && deleteShadersRequested;
        var plan = LauncherRepositoryRemoval.PlanVersionRemoval(
            repository.Repo,
            snapshots,
            targetVersion?.Version,
            repoExtraInstallDirs: [repository.PrimaryDirectory],
            repoLevelShaderDirs: repository.RepoLevelShaderDirectories,
            perVersionShaderIsolation: perPort,
            deleteFiles: deleteFiles,
            deleteShaders: deleteShaders,
            dataDir: LauncherPaths.DataDir,
            gameDir: settings.GameDir,
            protection: RemovalPaths(settings, repository.Repo, targetVersion?.Version));

        if (deleteFiles)
        {
            // Keep the identities from the actual dialog. Replanning after the response
            // must never expand the confirmed set or accept a replacement directory.
            if (plan.DiskPlan.BlockedReason is not null || previewPlan.DiskPlan.BlockedReason is not null ||
                !previewPlan.DiskPlan.Folders.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(plan.DiskPlan.Folders))
            {
                report(_loc("repositoryRemoveFailed"));
                return "failed";
            }
            plan = plan with { DiskPlan = plan.DiskPlan with { Identities = previewPlan.DiskPlan.Identities } };
        }
        return await ExecuteRemovalPlanAsync(repository, targetVersion, plan, deleteFiles, report);
    }

    // The storage dialog already confirmed exact paths and holds the shared operation lease.
    // Rebuild the plan from the live registry. Never fall back to removing a whole repository.
    internal async Task<bool> RemoveAnalyzedVersionAsync(StorageEntry entry)
    {
        var settings = LauncherRuntime.Settings;
        if (_busy || _uninstallDialogOpen || PortInUse?.Invoke() == true ||
            entry.Kind != StorageKind.Repository || !entry.CanClean || string.IsNullOrWhiteSpace(entry.Version) ||
            !await Task.Run(() => LauncherStorage.CanUninstall(settings, entry))) return false;
        Reload(scanDisk: false);
        var repo = _repositories.FirstOrDefault(r => Same(r.Repo, entry.Repo));
        var version = repo?.Versions.FirstOrDefault(v => Same(v.Version, entry.Version));
        if (repo == null || version == null || version.Current || settings != LauncherRuntime.Settings ||
            PortInUse?.Invoke() == true || LauncherStorage.IsCurrent(settings, entry.Repo, entry.Version))
            return false;

        var plan = LauncherRepositoryRemoval.PlanVersionRemoval(repo.Repo, repo.Versions.Select(ToSnapshot).ToList(),
            version.Version, [], [], settings.Precompile.CacheMode == "perPort", true, false,
            LauncherPaths.DataDir, settings.GameDir, RemovalPaths(settings, repo.Repo, version.Version));
        if (plan.Scope != RepositoryRemovalScope.SingleVersionKeepCurrent || plan.DiskPlan.Refused.Count != 0 ||
            plan.DiskPlan.Folders.Count == 0 || plan.RemovesShaderCache ||
            !entry.Directories.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(plan.DiskPlan.Folders))
            return false;
        return await ExecuteRemovalPlanAsync(repo, version, plan, true, _ => { }) == "removed";
    }

    private async Task<string> ExecuteRemovalPlanAsync(LocalRepository repository, LocalVersion? targetVersion,
        VersionRemovalPlan plan, bool deleteFiles, Action<string> report)
    {
        var settings = LauncherRuntime.Settings;
        string targetLabel = targetVersion is not null
            ? $"{repository.Title} · {targetVersion.Title}"
            : repository.Title;

        _busy = true;
        SetRemovalBusyUi(true, targetLabel, deleteFiles);
        try
        {
            void ReportProgress(RepositoryRemovalProgress progress)
            {
                DispatcherQueue?.TryEnqueue(() => UpdateRemovalProgressUi(targetLabel, progress));
            }

            var outcome = await Task.Run(() =>
            {
                var result = LauncherRepositoryRemoval.Execute(plan.DiskPlan, ReportProgress);
                if (result.Ok && deleteFiles)
                {
                    DispatcherQueue?.TryEnqueue(() => SetRemovalCleanupUi(targetLabel));
                    // 删空版本目录后顺手收掉空壳上级目录（停在仓库根 / 缓存根，绝不误删其它保留版本）。
                    foreach (string folder in plan.PlannedInstallFolders)
                        LauncherRepositoryRemoval.PruneEmptyParents(folder, settings.EffectivePortsDir);
                    foreach (string shaderFolder in plan.PlannedShaderFolders)
                    {
                        LauncherRepositoryRemoval.PruneEmptyShaderParents(
                            shaderFolder,
                            LauncherPaths.DataDir,
                            settings.ShaderRoot,
                            settings.EffectiveShaderDir);
                    }
                }
                return result;
            }).ConfigureAwait(true);

            if (!outcome.Ok)
            {
                report(string.Format(CultureInfo.CurrentCulture, _loc("repoManageFailed"), outcome.Error));
                Reload();
                return "failed";
            }

            var registryOutcome = CommitRepositoryRemoval(repository, plan);
            if (deleteFiles)
                LauncherWorkshopStore.ForgetDeletedBuilds(plan.Repo, plan.TargetVersion, plan.PlannedInstallFolders);
            report(FormatRemovalDoneNotice(repository, targetVersion, plan, registryOutcome, deleteFiles));
            Reload();
            RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
            return deleteFiles ? "removed" : "unregistered";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ObjectDisposedException)
        {
            // async void / 事件入口：删除过程中任何异常都必须收口，否则直接崩进程。
            LauncherLog.Write("repo", $"卸载 {repository.Repo}{(targetVersion is null ? string.Empty : $" ({targetVersion.Version})")} 失败：{error.Message}");
            report(string.Format(CultureInfo.CurrentCulture, _loc("repoManageFailed"), error.Message));
            Reload();
            return "failed";
        }
        finally
        {
            _busy = false;
            SetRemovalBusyUi(false, targetLabel, deleteFiles);
        }
    }

    private RepositoryRegistryOutcome CommitRepositoryRemoval(LocalRepository repository, VersionRemovalPlan plan)
    {
        var settings = LauncherRuntime.Settings;
        // The callbacks modify these maps. Keep the originals untouched until both
        // files have been committed, including the case where Save returns false.
        var installed = settings.Installed;
        var seen = settings.SeenVersions;
        var prompted = settings.Ui.PortProfilePromptedRepos;
        var profiles = settings.Ui.LaunchProfiles;
        var compiled = settings.Precompile.Compiled;
        var unsupported = settings.Precompile.Unsupported;
        string selected = settings.Ui.SelectedVersion;

        RepositoryRegistryOutcome Change() => LauncherRepositoryRemoval.CommitRemoval(
            plan,
            currentInstalledVersion: repository.CurrentVersion,
            selectedRepo: settings.Ui.SelectedRepo,
            selectedVersion: settings.Ui.SelectedVersion,
            setCurrentInstalledBuild: build =>
            {
                var adapter = LauncherRuntime.AdapterFor(repository.Repo);
                LauncherRuntime.RegisterInstalledPort(settings, repository.Repo, build, adapter);
            },
            clearRepositoryRegistration: () =>
            {
                settings.UnmarkInstalled(repository.Repo);
                settings.ClearLaunchProfile(repository.Repo);
            },
            forgetShaderCompiled: () => settings.ForgetShaderCompiled(repository.Repo),
            setSelectedVersion: nextVersion => settings.Ui.SelectedVersion = nextVersion);

        try
        {
            settings.Installed = new(installed, installed.Comparer);
            settings.SeenVersions = new(seen, seen.Comparer);
            settings.Ui.PortProfilePromptedRepos = new(prompted, prompted.Comparer);
            settings.Ui.LaunchProfiles = new(profiles, profiles.Comparer);
            settings.Precompile.Compiled = new(compiled, compiled.Comparer);
            settings.Precompile.Unsupported = new(unsupported, unsupported.Comparer);
            return LauncherInstalledBuilds.CommitRemoval(Change, () => LauncherSettingsStore.Save(settings));
        }
        catch (Exception error)
        {
            settings.Installed = installed;
            settings.SeenVersions = seen;
            settings.Ui.PortProfilePromptedRepos = prompted;
            settings.Ui.LaunchProfiles = profiles;
            settings.Precompile.Compiled = compiled;
            settings.Precompile.Unsupported = unsupported;
            settings.Ui.SelectedVersion = selected;
            if (plan.DiskPlan.Folders.Count > 0 && error is IOException or UnauthorizedAccessException)
                throw new IOException($"文件清理已完成，但卸载登记未完成。请重试「仅移出列表」。{error.Message}", error);
            throw;
        }
    }

    private string FormatRemovalDoneNotice(
        LocalRepository repository,
        LocalVersion? targetVersion,
        VersionRemovalPlan plan,
        RepositoryRegistryOutcome registryOutcome,
        bool deleteFiles)
    {
        if (targetVersion is null || registryOutcome.Scope == RepositoryRemovalScope.FullRepository)
        {
            string label = targetVersion is not null ? $"{repository.Title} · {targetVersion.Title}" : repository.Title;
            if (!deleteFiles)
                return string.Format(CultureInfo.CurrentCulture, _loc("repoManageDoneUnregister"), label);
            return string.Format(CultureInfo.CurrentCulture,
                _loc(plan.RemovesShaderCache ? "repoManageDoneFilesShaders" : "repoManageDoneFiles"),
                label);
        }

        string baseMessage = !deleteFiles
            ? string.Format(CultureInfo.CurrentCulture, _loc("repoManageVersionDoneUnregister"),
                repository.Title, targetVersion.Title)
            : string.Format(CultureInfo.CurrentCulture,
                _loc(plan.RemovesShaderCache ? "repoManageVersionDoneFilesShaders" : "repoManageVersionDoneFiles"),
                repository.Title, targetVersion.Title);

        if (registryOutcome.Scope == RepositoryRemovalScope.SingleVersionPromoteFallback
            && !string.IsNullOrWhiteSpace(registryOutcome.PromotedVersion))
        {
            string promotedTitle = repository.Versions
                .FirstOrDefault(v => Same(v.Version, registryOutcome.PromotedVersion))?.Title
                ?? DescribeVersion(registryOutcome.PromotedVersion, BuiltAtOf(_catalog?.Find(repository.Repo), registryOutcome.PromotedVersion));
            return string.Format(CultureInfo.CurrentCulture, _loc("repoManageVersionDonePromoted"),
                baseMessage, promotedTitle);
        }

        return baseMessage;
    }

    private void SetRemovalBusyUi(bool busy, string title, bool deleteFiles)
    {
        RefreshButton.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        List.IsEnabled = !busy;
        RefreshDetail();

        if (!busy)
        {
            UninstallProgressPanel.Visibility = Visibility.Collapsed;
            UninstallProgressBar.IsIndeterminate = false;
            UninstallProgressBar.Value = 0;
            return;
        }

        NoticeBanner.Visibility = Visibility.Collapsed;
        UninstallProgressPanel.Visibility = Visibility.Visible;
        UninstallProgressBar.IsIndeterminate = true;
        UninstallProgressBar.Value = 0;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc(deleteFiles ? "repoManageUninstalling" : "repoManageUnregistering"), title);
    }

    private void UpdateRemovalProgressUi(string title, RepositoryRemovalProgress progress)
    {
        if (!_busy)
            return;
        if (progress.Indeterminate || progress.TotalItems <= 0)
        {
            UninstallProgressBar.IsIndeterminate = true;
            UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoManageUninstalling"), title);
            return;
        }

        int percent = (int)Math.Clamp(Math.Round(100.0 * progress.CompletedItems / progress.TotalItems), 0, 100);
        UninstallProgressBar.IsIndeterminate = false;
        UninstallProgressBar.Value = percent;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageUninstallingProgress"), title, percent, progress.CompletedItems, progress.TotalItems);
    }

    private void SetRemovalCleanupUi(string title)
    {
        if (!_busy)
            return;
        UninstallProgressBar.IsIndeterminate = false;
        UninstallProgressBar.Value = 100;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageUninstallingCleanup"), title);
    }

    /// <summary>把某个已装版本设为当前版本（不动文件，只改登记与首页选择）。</summary>
    private async void SwitchToVersion(LocalRepository repository, LocalVersion version)
    {
        var record = (LauncherRuntime.RepositoryCatalog ?? _catalog)?.Find(repository.Repo);
        if (RepositoryLaunchCheck.FindVersion(record, version.Version) is { IsLauncherCompatible: false } contract)
        {
            Notice(contract.LauncherRequirementLabel(_launcherText?.Language ?? "zh-CN"));
            Reload();
            return;
        }
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || PortInUse?.Invoke() == true)
        {
            Notice(_loc("shaderCleanupBusy"));
            return;
        }
        InstalledBuild? build;
        try
        {
            using var write = await LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(
                repository.Repo, CancellationToken.None);
            build = await LauncherRepositoryInstall.FindVerifiedLocalAsync(LauncherRuntime.RepositoryCatalog ?? _catalog,
                LauncherRuntime.Settings, repository.Repo, version.Version, CancellationToken.None);
            if (build is not null)
                LauncherRepositoryRegistration.Commit(build, select: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                           or InvalidOperationException or ArgumentException)
        {
            Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageFailed"), error.Message));
            Reload();
            return;
        }
        if (build is null)
        {
            Notice(_loc("repoManageSwitchMissing"));
            Reload();
            return;
        }

        Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageSwitchDone"), version.Title));
        Reload();
        RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>结构化确认框正文：清晰展示受影响版本、本次会删除的确切目录、受保护共享目录与着色器处理方式。</summary>
    private UIElement BuildRemovalConfirmContent(
        LocalRepository repository,
        LocalVersion? targetVersion,
        VersionRemovalPlan previewPlan,
        VersionRemovalPlan shaderCandidatePlan,
        bool perPort,
        bool deleteShaders,
        LauncherDialogTheme theme)
    {
        var panel = new StackPanel { Spacing = 10 };
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var lineBrush = new SolidColorBrush(theme.Line);
        var pathBg = new SolidColorBrush(LauncherPalette.Mix(
            theme.Surface,
            theme.IsDark ? Windows.UI.Color.FromArgb(255, 0, 0, 0) : Windows.UI.Color.FromArgb(255, 255, 255, 255),
            theme.IsDark ? 0.22 : 0.45));

        TextBlock SectionHeader(string text) => new()
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };

        Border PathListBox(IEnumerable<string> paths)
        {
            var box = new Border
            {
                Background = pathBg,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Padding = new Thickness(10, 8, 10, 8),
            };
            box.Child = LauncherDialog.Text(string.Join(Environment.NewLine, paths), theme, monospace: true, fontSize: 11.5);
            return box;
        }

        // 1. 引导问题
        string lead = targetVersion is not null
            ? string.Format(CultureInfo.CurrentCulture, _loc("repoManageConfirmVersionBody"),
                repository.Title, targetVersion.Title)
            : string.Format(CultureInfo.CurrentCulture, _loc("repoManageConfirmBody"), repository.Title);
        panel.Children.Add(LauncherDialog.Text(lead, theme, fontSize: 13.5));

        if (previewPlan.DiskPlan.BlockedReason is { } refusal)
            panel.Children.Add(LauncherDialog.Text(refusal, theme, fontSize: 12.5));

        // 2. 受影响版本与当前版本回退说明
        if (targetVersion is null && repository.Versions.Count > 0)
        {
            var versionsBlock = new StackPanel { Spacing = 4 };
            versionsBlock.Children.Add(SectionHeader(string.Format(CultureInfo.CurrentCulture,
                _loc("repoManageConfirmRepoVersions"), repository.Versions.Count)));
            versionsBlock.Children.Add(PathListBox(repository.Versions.Select(v =>
                v.Current ? $"{v.Title} ({_loc("repoManageVersionCurrentBadge")})" : v.Title)));
            panel.Children.Add(versionsBlock);
        }

        string scopeNote = previewPlan.Scope switch
        {
            RepositoryRemovalScope.SingleVersionKeepCurrent => string.Format(
                CultureInfo.CurrentCulture,
                _loc("repoManageConfirmKeepCurrentNote"),
                VersionLabelOf(repository)),
            RepositoryRemovalScope.SingleVersionPromoteFallback => string.Format(
                CultureInfo.CurrentCulture,
                _loc("repoManageConfirmPromoteNote"),
                repository.Versions.FirstOrDefault(v =>
                    previewPlan.PromotedVersion is not null && Same(v.Version, previewPlan.PromotedVersion.Version))?.Title
                    ?? previewPlan.PromotedVersion?.DisplayLabel
                    ?? _loc("repoManageVersionUnknown")),
            _ => targetVersion is not null
                ? _loc("repoManageConfirmLastVersionNote")
                : _loc("repoManageConfirmFooter"),
        };
        panel.Children.Add(LauncherDialog.Text(scopeNote, theme, fontSize: 12.5));

        // 3. 本次会删除的安装目录
        var installSection = new StackPanel { Spacing = 4 };
        installSection.Children.Add(SectionHeader(_loc("repoManageConfirmInstall")));
        if (previewPlan.PlannedInstallFolders.Count > 0)
            installSection.Children.Add(PathListBox(previewPlan.PlannedInstallFolders));
        else if (previewPlan.ProtectedSharedFolders.Count > 0)
            installSection.Children.Add(LauncherDialog.Text(_loc("repoManageConfirmNoFolderToDelete"), theme, fontSize: 12));
        else
            installSection.Children.Add(LauncherDialog.Text(_loc("repoManageFolderUnknown"), theme, fontSize: 12));
        panel.Children.Add(installSection);

        // 4. 多版本共享目录保护提示
        if (previewPlan.ProtectedSharedFolders.Count > 0)
        {
            var sharedSection = new StackPanel { Spacing = 4 };
            sharedSection.Children.Add(SectionHeader(_loc("repoManageConfirmProtectedShared")));
            sharedSection.Children.Add(PathListBox(previewPlan.ProtectedSharedFolders));
            panel.Children.Add(sharedSection);
        }

        // 5. 着色器缓存处理
        if (shaderCandidatePlan.PlannedShaderFolders.Count > 0)
        {
            var shaderSection = new StackPanel { Spacing = 4 };
            shaderSection.Children.Add(SectionHeader(_loc("repoManageConfirmShaders")));
            shaderSection.Children.Add(PathListBox(shaderCandidatePlan.PlannedShaderFolders));
            shaderSection.Children.Add(LauncherDialog.Text(
                deleteShaders ? _loc("repoManageConfirmShadersDelete") : _loc("repoManageConfirmShadersKeep"),
                theme, fontSize: 12));
            panel.Children.Add(shaderSection);
        }
        else if (previewPlan.Scope != RepositoryRemovalScope.FullRepository && !perPort)
        {
            panel.Children.Add(LauncherDialog.Text(_loc("repoManageConfirmShadersSharedNote"), theme, fontSize: 12));
        }

        LauncherCornerStyle.Sweep(panel, theme.Rounded);
        return panel;
    }

    private LauncherDialogTheme DialogTheme() =>
        LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush, _textBrush, _textBrush, _mutedBrush, _accentBrush,
            _rounded);
}
