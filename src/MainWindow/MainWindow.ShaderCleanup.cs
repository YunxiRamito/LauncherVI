using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _clearingShaders;
    private int _autoPruningShaders;
    private int _autoCleaningCrashDumps;

    private bool ShaderCacheInUse() => _launchInFlight || _inlineLaunchLoading ||
        LauncherProcess.IsRunningNoPump(_gameProcess) || LauncherRuntime.Jobs.Active().Count != 0;

    /// <summary>
    /// 后台检查着色器缓存是否超过用户设定的 GB 上限；开启时按最久未修改优先自动清理旧着色器。
    /// 绝不阻塞 UI 线程，也不会与运行中的游戏、预编译或手动清理并发冲突。
    /// </summary>
    private void ScheduleAutoPruneShaders(string trigger)
    {
        if (_closed || _clearingShaders || LauncherRuntime.PortOperation.IsBusy || ShaderCacheInUse())
            return;
        var settings = LauncherRuntime.Settings;
        if (!settings.Precompile.AutoPruneCache)
            return;
        if (Interlocked.Exchange(ref _autoPruningShaders, 1) != 0)
            return;

        int limitGb = Math.Clamp(settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : settings.Precompile.AutoPruneMaxGb, 1, 200);
        string selectedRepo = settings.Ui.SelectedRepo;
        string[] protect = [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.GameDir,
            settings.EffectivePortsDir, LauncherPaths.SaveBackupDir,
            .. (string.IsNullOrWhiteSpace(selectedRepo) ? [] : new[] { LauncherSaves.ResolveSavesDirFor(settings, selectedRepo) }),
            .. settings.Installed.Values.Select(port => port.PortDir)];

        _ = Task.Run(() =>
        {
            try
            {
                if (_closed || _clearingShaders || LauncherRuntime.PortOperation.IsBusy || ShaderCacheInUse())
                    return;
                // 清理途中每十几个文件复查一次运行状态：玩家可能在这期间点了启动。
                var result = LauncherPrecompile.PruneOldShadersIfOverLimit(settings,
                    () => _closed || _clearingShaders || ShaderCacheInUse(), protect);
                if (result.Files > 0 || result.Failed > 0)
                {
                    LauncherLog.Write("precompile",
                        $"自动清理旧着色器（{trigger}，上限 {limitGb} GB）：清理 {result.Files} 个文件，释放 {LauncherPaths.FormatBytes(result.FreedBytes)}，剩余 {LauncherPaths.FormatBytes(result.RemainingBytes)}（前 {LauncherPaths.FormatBytes(result.TotalBeforeBytes)}，失败 {result.Failed}）");
                    if (!_closed)
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!_closed && !_clearingShaders)
                                PreferencesPane.SetShaderCleanupBusy(false);
                        });
                }
            }
            catch (Exception error)
            {
                LauncherLog.Write("precompile", $"自动清理旧着色器（{trigger}）跳过：{error.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoPruningShaders, 0);
            }
        });
    }

    /// <summary>
    /// 后台按保守策略清理旧崩溃转储（始终保留最近 24 小时与各来源最新份数，仅清理白名单目录）。
    /// </summary>
    private void ScheduleAutoCleanCrashDumps(string trigger)
    {
        if (_closed)
            return;
        var settings = LauncherRuntime.Settings;
        if (!settings.CrashDumps.AutoClean)
            return;
        if (Interlocked.Exchange(ref _autoCleaningCrashDumps, 1) != 0)
            return;

        int retentionDays = settings.CrashDumps.RetentionDays;
        int maxTotalMb = settings.CrashDumps.MaxTotalMb;
        string[] portExes = LauncherInstalledBuilds.Load().Select(b => b.FileName)
            .Concat(settings.Installed.Values.Select(port => port.Exe))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? systemDir = LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir();

        _ = Task.Run(() =>
        {
            try
            {
                if (_closed)
                    return;
                bool skipTemp = ShaderCacheInUse();
                var result = LauncherCrashDumpCleanup.PruneAuto(
                    LauncherPaths.DataDir, LauncherPaths.LogDir, systemDir, portExes,
                    retentionDays: retentionDays, maxTotalMb: maxTotalMb,
                    skipTitleTemp: skipTemp, shouldStop: () => _closed);
                if (result.Deleted > 0 || result.Failed > 0)
                {
                    LauncherLog.Write("cleanup",
                        $"自动清理旧崩溃转储（{trigger}，{retentionDays} 天 / {maxTotalMb} MB）：清理 {result.Deleted} 份，释放 {LauncherPaths.FormatBytes(result.FreedBytes)}，剩余 {result.RemainingCount} 份（{LauncherPaths.FormatBytes(result.RemainingBytes)}），失败 {result.Failed} 份");
                    if (!_closed)
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!_closed)
                                PreferencesPane.RefreshCrashDumps();
                        });
                }
            }
            catch (Exception error)
            {
                LauncherLog.Write("cleanup", $"自动清理旧崩溃转储（{trigger}）跳过：{error.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoCleaningCrashDumps, 0);
            }
        });
    }

    private Task<string> ClearShadersAsync() => ClearShadersCoreAsync(null, null, null);

    private async Task<string> ConfirmAiShaderCleanupAsync(string repo, Func<bool> allowed)
    {
        string outcome = "operation_failed";
        var message = await ClearShadersCoreAsync(repo, allowed, status => outcome = status);
        return message.Length == 0 ? "cancelled" : outcome;
    }

    private async Task<string> ClearShadersCoreAsync(string? expectedRepo, Func<bool>? allowed, Action<string>? report)
    {
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || _closed || _clearingShaders || Volatile.Read(ref _autoPruningShaders) != 0 || ShaderCacheInUse())
            return _text.Get("shaderCleanupBusy");
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (expectedRepo is not null && !string.Equals(expectedRepo, repo, StringComparison.OrdinalIgnoreCase))
        {
            report?.Invoke("target_changed");
            return _text.Get("shaderCleanupBusy");
        }
        if (allowed is not null && !allowed()) return string.Empty;
        if (string.IsNullOrWhiteSpace(repo))
            return _text.Get("precompileNoRepo");
        if (repo == LauncherLocalRepository.Id)
            return _text.Get("precompileLocalUnsupported");

        _clearingShaders = true;
        try
        {
            PreferencesPane.SetShaderCleanupBusy(true);
            string directory = LauncherPrecompile.PortCacheDir(settings, repo);
            if (!Path.IsPathFullyQualified(directory))
                return _text.Get("shaderCleanupUnsafe");
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            bool larp = LauncherPipelineWarmup.IsLarpRepo(repo);
            string version = LauncherPrecompile.InstalledVersionOf(settings, repo);
            string scope = settings.Precompile.CacheMode == "perPort"
                ? (version.Length == 0 ? repo : repo + " · " + version)
                : repo + " · " + _text.Get("shaderCleanupShared");
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("precompileClearCache"),
                LauncherDialog.Text($"{scope}\n{path}\n\n{_text.Get("shaderCleanupConfirm")}", theme),
                primaryButtonText: _text.Get("precompileClearCache"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "precompile") != ContentDialogResult.Primary || _closed)
                return string.Empty;
            if (allowed is not null && !allowed()) return string.Empty;
            if (ShaderCacheInUse() || settings != LauncherRuntime.Settings || repo != settings.Ui.SelectedRepo ||
                version != LauncherPrecompile.InstalledVersionOf(settings, repo) ||
                directory != LauncherPrecompile.PortCacheDir(settings, repo))
                return _text.Get("shaderCleanupBusy");

            var marks = settings.Precompile;
            var affected = marks.Compiled.Keys.Union(marks.PipelineWarm.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(key => string.Equals(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                    LauncherPrecompile.PortCacheDir(settings, key))), StringComparison.OrdinalIgnoreCase)).ToArray();
            string[] protect = [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.GameDir,
                settings.EffectivePortsDir, LauncherPaths.SaveBackupDir, LauncherSaves.ResolveSavesDirFor(settings, repo),
                .. settings.Installed.Values.Select(port => port.PortDir)];
            var result = await Task.Run(() => LauncherShaderCleanup.Clear(directory, larp, protect));
            // A partial cleanup also invalidates the previous success marks. Keep capability records.
            foreach (string key in affected)
            {
                marks.Compiled.Remove(key);
                marks.PipelineWarm.Remove(key);
            }
            bool saved = affected.Length == 0 || LauncherSettingsStore.Save(settings);
            LauncherLog.Write("precompile", $"{repo}: shader cleanup files={result.Files} bytes={result.Bytes} failed={result.Failed}");
            if (!saved)
                return _text.Get("shaderCleanupSaveFailed");
            if (result.Failed != 0)
                return string.Format(_text.Get("shaderCleanupPartial"), result.Failed);
            report?.Invoke(result.Files == 0 ? "unchanged" : "completed");
            return result.Files == 0 ? _text.Get("shaderCleanupEmpty")
                : string.Format(_text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes));
        }
        catch (Exception error)
        {
            LauncherLog.Write("precompile", $"{repo}: shader cleanup failed: {error.Message}");
            return error is InvalidOperationException or ArgumentException or NotSupportedException
                ? _text.Get("shaderCleanupUnsafe") : error.Message;
        }
        finally
        {
            _clearingShaders = false;
            if (!_closed)
            {
                PreferencesPane.SetShaderCleanupBusy(false);
                UpdateLaunchAvailability();
            }
        }
    }
}
