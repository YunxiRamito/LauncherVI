using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _clearingShaders => _shaderMaintenance.Clearing || _oldShaders.Active;
    private readonly ShaderMaintenance _shaderMaintenance = new(LauncherPrecompile.ManagedShaderCacheRoots,
        LauncherSaves.ResolveSavesDir);
    private bool ShaderCacheInUse() => _launchInFlight || _inlineLaunchLoading ||
        AnyGameRunning || _jobs.Active().Count != 0;

    /// <summary>
    /// 后台检查着色器缓存是否超过用户设定的 GB 上限；开启时按最久未修改优先自动清理旧着色器。
    /// 绝不阻塞 UI 线程，也不会与运行中的游戏、预编译或手动清理并发冲突。
    /// </summary>
    private void ScheduleAutoPruneShaders(string trigger)
    {
        var module = _modules.GameLaunch;
        bool Busy() => _closed || _clearingShaders || _portOperation.IsBusy || ShaderCacheInUse();
        _ = module.RunAsync("game.shader-prune", async () =>
        {
            if (await _shaderMaintenance.RunAsync(trigger, _settingsSession.Current, Busy,
                () => _portOperation.IsBusy, module.Token) && !_closed && !_clearingShaders)
                PreferencesPane.SetShaderCleanupBusy(false);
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
        try
        {
            var outcome = await _shaderMaintenance.ClearAsync(_portOperation, _settingsSession.Read,
                _settingsSession.TryCommit, expectedRepo, () => !_closed && (allowed?.Invoke() ?? true),
                ShaderCacheInUse, ShowShaderBusy, ConfirmAsync, _modules.GameLaunch.Token);
            report?.Invoke(outcome.Status);
            if (outcome.MessageKey is { } key) return _text.Get(key);
            if (outcome.Cleanup is not { } result) return string.Empty;
            List<string> messages = [];
            if (result.Files != 0)
                messages.Add(string.Format(_text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes)));
            else if (result.Failed == 0)
                messages.Add(_text.Get("shaderCleanupEmpty"));
            if (result.Failed != 0)
                messages.Add(string.Format(_text.Get("shaderCleanupPartial"), result.Failed));
            if (!outcome.Saved)
                messages.Add(_text.Get("shaderCleanupSaveFailed"));
            return string.Join("\n", messages);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
        catch (Exception error)
        {
            LauncherLog.Write("precompile", $"shader cleanup failed: {error.Message}");
            return error is InvalidOperationException or ArgumentException or NotSupportedException
                ? _text.Get("shaderCleanupUnsafe") : error.Message;
        }

        async Task<bool> ConfirmAsync(ShaderCleanupPlan plan)
        {
            string scope = string.Join("\n", plan.Affected.Select(target =>
                target.Version.Length == 0 ? target.Repo : $"{target.Repo} · {target.Version}"));
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("precompileClearCache"),
                LauncherDialog.Scroll(LauncherDialog.Text(
                    $"{_text.Get("shaderCleanupShared")}\n{scope}\n\n{plan.Directory}\n\n{_text.Get("shaderCleanupConfirm")}", theme)),
                primaryButtonText: _text.Get("shaderCleanupContinue"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            return await LauncherDialog.ShowSerializedAsync(dialog, "precompile") == ContentDialogResult.Primary;
        }
    }
}
