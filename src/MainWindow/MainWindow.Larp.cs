using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private static async Task ResolveNestedGameDirectoryAsync(LauncherJob? job = null)
    {
        var settings = LauncherRuntime.Settings;
        string root = settings.GameDir;
        string gameExe = settings.GameExe;
        if (root.Length == 0 || (gameExe.Length > 0 && !string.Equals(gameExe,
            LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase)))
            return;

        string nested = await Task.Run(() => LauncherGameAssets.FindNestedGameDirectory(root)).ConfigureAwait(true);
        if (nested.Length == 0 || settings.GameDir != root || settings.GameExe != gameExe)
            return;

        // Keep the existing deployment and shader cache roots and leave both game copies untouched.
        LauncherRuntime.SelectGameDirectory(nested);
        job?.Log($"启动前预检：已定位到含游戏程序和完整归档的子目录 {nested}");
    }

    private Task PrepareLarpShaderHeapAsync(LaunchPlan plan, GpuAdapter? gpu, CancellationToken token,
        string? repo = null, LauncherJob? job = null, bool interactive = true) =>
        PrepareLarpShaderHeapAsync(plan.Exe, plan.Args, plan.Workdir, gpu, token, repo, job, interactive);

    private async Task PrepareLarpShaderHeapAsync(string exe, IReadOnlyList<string> args, string workdir,
        GpuAdapter? gpu, CancellationToken token, string? repo = null, LauncherJob? job = null, bool interactive = false)
    {
        if (!args.Contains("run", StringComparer.Ordinal))
            return;

        var adapters = LauncherGpuInventory.Detect();
        if (!LauncherNvidiaProfile.IsCandidatePort(repo, exe) || !LauncherGpuInventory.HasVendor("Nvidia", adapters))
            return;

        var probe = await LauncherNvidiaProfile.ProbeAsync(repo, exe, workdir, adapters, token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (probe.Status == NvidiaProfileStatus.Applied)
        {
            job?.Log("启动前预检：NVIDIA 驱动着色器缓存配置已生效");
            return;
        }
        if (probe.Status != NvidiaProfileStatus.NeedsApply)
            return;

        if (LauncherNvidiaProfile.IsCurrentProcessElevated())
        {
            var applied = await LauncherNvidiaProfile.ApplyAsync(repo, exe, workdir, probe.Protocol, probe.TargetMiB, token)
                .ConfigureAwait(true);
            string msg = applied.Applied
                ? "NVIDIA 驱动着色器缓存配置已自动应用（防 0x887A0005 设备重置）"
                : $"NVIDIA 驱动着色器缓存配置写入失败：{applied.Detail}";
            LauncherLog.Write("launch", msg);
            job?.Log(msg);
            return;
        }

        LauncherLog.Write("launch", $"NVIDIA 着色器堆仍为驱动默认 512 MB（protocol={probe.Protocol}），应用需要管理员权限。");
        job?.Log("启动前预检：NVIDIA 驱动着色器堆仍为默认 512 MB，建议应用配置以减少 0x887A0005 设备重置崩溃");

        if (!interactive || _closed || _errorDialogOpen || LauncherRuntime.Settings.Launch.DismissNvidiaProfilePrompt
            || Root.XamlRoot is not { } xamlRoot)
            return;

        await ShowNvidiaProfilePromptAsync(xamlRoot, repo, exe, workdir, probe, job, token).ConfigureAwait(true);
    }

    private async Task ShowNvidiaProfilePromptAsync(XamlRoot xamlRoot, string? repo, string exe, string workdir,
        NvidiaProfileProbeResult probe, LauncherJob? job, CancellationToken token)
    {
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        var dialog = LauncherDialog.Create(
            xamlRoot,
            theme,
            _text.Get("nvidiaProfilePromptTitle"),
            LauncherDialog.Text(_text.Get("nvidiaProfilePromptBody"), theme),
            primaryButtonText: _text.Get("nvidiaProfileApplyAdmin"),
            secondaryButtonText: _text.Get("nvidiaProfileContinueAnyway"),
            closeButtonText: _text.Get("nvidiaProfileDontAskAgain"),
            defaultButton: ContentDialogButton.Primary);
        AttachDialogBackSound(dialog);

        ContentDialogResult result;
        bool dialogOpen = true;
        void HideIfOpen()
        {
            if (!dialogOpen)
                return;
            try
            {
                dialog.Hide();
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Window or dialog may already be tearing down.
            }
        }

        using var dismiss = token.Register(() =>
        {
            if (DispatcherQueue.HasThreadAccess)
                HideIfOpen();
            else
                DispatcherQueue.TryEnqueue(HideIfOpen);
        });
        using var dialogScope = EnterPreLaunchDialogScope();
        _errorDialogOpen = true;
        try
        {
            var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "ui");
            if (shown is not { } dialogResult)
                return;
            result = dialogResult;
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("ui", $"NVIDIA 着色器缓存提醒弹窗失败：{error.Message}");
            return;
        }
        finally
        {
            dialogOpen = false;
            _errorDialogOpen = false;
        }
        token.ThrowIfCancellationRequested();

        if (result == ContentDialogResult.Primary)
        {
            var outcome = await LauncherNvidiaProfile.ApplyAsync(repo, exe, workdir, probe.Protocol, probe.TargetMiB, token)
                .ConfigureAwait(true);
            if (outcome.Applied)
            {
                LauncherLog.Write("launch", "用户已通过 UAC 应用 NVIDIA 着色器缓存配置");
                job?.Log("已应用 NVIDIA 着色器缓存配置（本次及后续启动生效）");
                ShowLauncherNotice("nvidia.success", _text.Get("nvidiaProfileTitle"), _text.Get("nvidiaProfileAppliedNotice"));
            }
            else if (outcome.Canceled)
            {
                LauncherLog.Write("launch", "用户取消了 NVIDIA 着色器缓存配置的管理员授权，继续启动游戏");
                job?.Log("已取消管理员授权，本次按默认驱动配置继续启动");
            }
            else
            {
                LauncherLog.Write("launch", $"NVIDIA 着色器缓存配置应用失败：{outcome.Detail}");
                ShowLauncherNotice("nvidia.failure", _text.Get("nvidiaProfileTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("nvidiaProfileFailedFormat"), outcome.Detail));
            }
        }
        else if (result == ContentDialogResult.None)
        {
            LauncherRuntime.Settings.Launch.DismissNvidiaProfilePrompt = true;
            LauncherRuntime.Save();
            LauncherLog.Write("launch", "用户选择不再提醒 NVIDIA 着色器缓存配置（仍可在设置→预编译中随时应用）");
        }
    }

    private async Task<bool> TryRestartLarpAsync(LaunchPlan recovery, string repo, GpuAdapter? gpu, string? runPortDir)
    {
        var output = new LauncherLarpLaunch.Output();
        LaunchSessionInfo? pluginSession = null;
        Process? process = null;
        try
        {
            LauncherLog.Write("launch", $"larp: restarting {repo} once with a lower streaming budget and frame generation off");
            pluginSession = await BeginPluginLaunchAsync(recovery, repo, string.Empty, note => LauncherLog.Write("plugins", note));
            if (_closed || _exitRequested || _lifetime.IsCancellationRequested || _forceStoppedByUser ||
                !ReferenceEquals(pluginSession, _pluginSession))
                return false;
            var settingsRun = new GameSettingsSession.Run(repo, recovery: true);
            var dispatcher = DispatcherQueue;
            process = LauncherExe.StartTracked(recovery.Exe, recovery.Args, recovery.Workdir, recovery.Env,
                line =>
                {
                    if (LarpSafeMode.IsBanner(line))
                        dispatcher.TryEnqueue(() => ConfirmGameSafeMode(settingsRun));
                    output.Observe(line);
                    LauncherLog.Write("larp", line);
                }, LauncherRuntime.Settings.Ui.LogMode);
            _gameProcess = process;
            MarkPluginSessionStarted(pluginSession, process);
            settingsRun.Started(process);
            UpdateForceStopButton();
            SetLaunchHint(_text.Get("launchLarpRecovery"));
            _watchedGameProcess = process;
            _ = WatchGameExitAsync(process, pluginSession, recovery, repo, output, gpu, larpRetried: true, runPortDir: runPortDir);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or Win32Exception)
        {
            LauncherLog.Write("launch", $"larp: recovery launch failed: {error.Message}");
            return false;
        }
        finally
        {
            EnsureStartupWatcher(process, repo, pluginSession);
        }
    }
}
