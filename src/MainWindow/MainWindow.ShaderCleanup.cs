using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _clearingShaders;
    private int _autoPruningShaders;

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
            settings.EffectivePortsDir, LauncherPaths.SaveRootDir,
            .. (string.IsNullOrWhiteSpace(selectedRepo) ? [] : new[] { LauncherSaves.ResolveSavesDir(settings) }),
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

    // Both settings panes request this dialog before any target is approved.
    private Task<string> ClearShadersAsync() => ClearShadersCoreAsync(null, null, null);

    private async Task<string> ConfirmAiShaderCleanupAsync(string repo, Func<bool> allowed)
    {
        string outcome = "operation_failed";
        var message = await ClearShadersCoreAsync(repo, allowed, status => outcome = status);
        return message.Length == 0 ? "cancelled" : outcome;
    }

    private async Task<string> ClearShadersCoreAsync(string? expectedRepo, Func<bool>? allowed, Action<string>? report)
    {
        string TargetChanged()
        {
            report?.Invoke("target_changed");
            return _text.Get("aiActionFailed");
        }

        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || _closed || _clearingShaders || Volatile.Read(ref _autoPruningShaders) != 0 || ShaderCacheInUse())
            return _text.Get("shaderCleanupBusy");
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (expectedRepo is not null && !string.Equals(expectedRepo, repo, StringComparison.OrdinalIgnoreCase))
            return TargetChanged();
        if (allowed is not null && !allowed()) return string.Empty;
        if (string.IsNullOrWhiteSpace(repo))
            return _text.Get("precompileNoRepo");
        if (repo.Equals(LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase))
            return _text.Get("precompileLocalUnsupported");

        _clearingShaders = true;
        try
        {
            PreferencesPane.SetShaderCleanupBusy(true);
            var plan = await ShaderCleanupPlan.CreateAsync(settings);
            if (_closed || (allowed is not null && !allowed())) return string.Empty;
            if (settings != LauncherRuntime.Settings || plan.Active.Repo != repo)
                return TargetChanged();
            string scope = string.Join("\n", plan.Affected.Select(target =>
                target.Version.Length == 0 ? target.Repo : $"{target.Repo} · {target.Version}"));
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("precompileClearCache"),
                LauncherDialog.Scroll(LauncherDialog.Text(
                    $"{_text.Get("shaderCleanupShared")}\n{scope}\n\n{plan.Directory}\n\n{_text.Get("shaderCleanupConfirm")}", theme)),
                primaryButtonText: _text.Get("shaderCleanupContinue"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "precompile") != ContentDialogResult.Primary || _closed)
                return string.Empty;
            if (ShaderCacheInUse() || Volatile.Read(ref _autoPruningShaders) != 0)
                return _text.Get("shaderCleanupBusy");

            bool CanDelete() => !_closed && (allowed is null || allowed()) &&
                !ShaderCacheInUse() && Volatile.Read(ref _autoPruningShaders) == 0;
            if (await plan.ClearIfCurrentAsync(settings, CanDelete) is not { } result)
                return TargetChanged();
            bool saved = plan.InvalidateMarks();
            LauncherLog.Write("precompile", $"{repo}: shader cleanup files={result.Files} bytes={result.Bytes} failed={result.Failed}");
            List<string> messages = [];
            if (result.Files != 0)
                messages.Add(string.Format(_text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes)));
            else if (result.Failed == 0)
                messages.Add(_text.Get("shaderCleanupEmpty"));
            if (result.Failed != 0)
                messages.Add(string.Format(_text.Get("shaderCleanupPartial"), result.Failed));
            if (!saved)
                messages.Add(_text.Get("shaderCleanupSaveFailed"));
            if (saved && result.Failed == 0)
                report?.Invoke(result.Files == 0 ? "unchanged" : "completed");
            return string.Join("\n", messages);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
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
