using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using LauncherVI.Engine;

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

    private static Task PrepareLarpShaderHeapAsync(LaunchPlan plan, GpuAdapter? gpu, CancellationToken token) =>
        PrepareLarpShaderHeapAsync(plan.Exe, plan.Args, plan.Workdir, gpu, token);

    private static async Task PrepareLarpShaderHeapAsync(string exe, IReadOnlyList<string> args, string workdir,
        GpuAdapter? gpu, CancellationToken token)
    {
        int target = LauncherLarpLaunch.ShaderHeapMiB(gpu);
        if (target == 0 || !args.Contains("run", StringComparer.Ordinal))
            return;

        var timeout = TimeSpan.FromSeconds(8);
        var probe = await LauncherProcess.RunAsync(exe, ["nv-profile", "--lang", "en"], timeout,
            workdir, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!probe.Ok || !probe.Output.Contains("shader heap not set", StringComparison.OrdinalIgnoreCase))
            return;

        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            LauncherLog.Write("launch", $"larp: NVIDIA shader heap is still at the driver default. Applying {target} MiB requires administrator rights.");
            return;
        }

        // The port is already being launched under this token. Never elevate a port or replace an existing profile.
        var result = await LauncherProcess.RunAsync(exe,
            ["nv-profile", "--mb", target.ToString(CultureInfo.InvariantCulture)], timeout, workdir, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        LauncherLog.Write("launch", result.Ok
            ? $"larp: set the per-executable NVIDIA shader heap to {target} MiB"
            : $"larp: NVIDIA shader heap update failed (exit {result.ExitCode})");
    }

    private bool TryRestartLarp(LaunchPlan recovery, string repo, GpuAdapter? gpu)
    {
        var output = new LauncherLarpLaunch.Output();
        try
        {
            LauncherLog.Write("launch", $"larp: restarting {repo} once with a lower streaming budget and frame generation off");
            BeginPluginLaunch(recovery, repo, string.Empty, note => LauncherLog.Write("plugins", note));
            var process = LauncherExe.StartTracked(recovery.Exe, recovery.Args, recovery.Workdir, recovery.Env,
                line =>
                {
                    output.Observe(line);
                    LauncherLog.Write("larp", line);
                }, LauncherRuntime.Settings.Ui.LogMode);
            MarkPluginSessionStarted(process);
            _gameProcess = _watchedGameProcess = process;
            UpdateForceStopButton();
            SetLaunchHint(_text.Get("launchLarpRecovery"));
            _ = WatchGameExitAsync(process, recovery, repo, output, gpu, larpRetried: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or Win32Exception)
        {
            LauncherLog.Write("launch", $"larp: recovery launch failed: {error.Message}");
            return false;
        }
    }
}
