#if MODULE_FAULT_TESTS
using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ReplayTrayExitAsync()
    {
        var token = _modules.GameLaunch.Token;
        var sessions = Sessions;
        LaunchSessions.Attempt Start()
        {
            var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "[void][Console]::ReadLine()" }
            }) ?? throw new InvalidOperationException("Child startup");
            var attempt = sessions.Begin(new() { RepositoryId = "tray-probe" });
            attempt.AttachGame(process, process.Id);
            return attempt;
        }
        async Task EndAsync(LaunchSessions.Attempt attempt)
        {
            var process = attempt.Process!;
            if (process.HasExited) throw new InvalidOperationException("Child exited before release");
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(8), token);
            if (process.ExitCode != 0) throw new InvalidOperationException("Child failed");
            ReleaseGameProcess(attempt, process.ExitCode);
        }
        async Task CheckDeferredAsync()
        {
            await Task.Delay(300, token);
            LauncherLog.Write("modules", $"defer attached={_tray?.IsAttached == true} pending={_deferredExit.Pending} visible={AppWindow.IsVisible} minimized={IsWindowMinimized()}");
            if (!_deferredExit.Pending || _exitRequested || _closed ||
                (_tray?.IsAttached == true ? !_hiddenInTray || AppWindow.IsVisible : !IsWindowMinimized()))
                throw new InvalidOperationException("Window did not defer exit");
        }

        await Task.Delay(1200, token);
        if (_tray?.IsAttached != true)
        {
            HideToTray();
            if (!AppWindow.IsVisible || _hiddenInTray) throw new InvalidOperationException("Missing tray hid window");
        }
        var first = Start();
        MinimizeToTaskbarForGame();
        ShowFromTray();
        await Task.Delay(300, token);
        if (IsWindowMinimized() || !AppWindow.IsVisible) throw new InvalidOperationException("Late minimize after restore");
        ExitFromTray();
        await CheckDeferredAsync();
        if (_tray?.IsAttached != true)
        {
            _hiddenInTray = true;
            AppWindow.Hide();
            TrayAttachmentLost();
            await Task.Delay(350, token);
            if (!AppWindow.IsVisible || _hiddenInTray || !IsWindowMinimized() || !_deferredExit.Pending)
                throw new InvalidOperationException("Lost tray did not preserve deferred exit on taskbar");
            _hiddenInTray = true;
            AppWindow.Hide();
            TrayAttachmentLost();
            ShowFromTray();
            await Task.Delay(350, token);
            if (!AppWindow.IsVisible || IsWindowMinimized() || _deferredExit.Pending)
                throw new InvalidOperationException("Stale tray loss overrode restore");
            LauncherLog.Write("modules", "tray loss fallback verified");
        }
        ShowFromTray();
        await Task.Delay(300, token);
        await EndAsync(first);
        if (_deferredExit.Pending || !AppWindow.IsVisible || _exitRequested || _closed)
            throw new InvalidOperationException("Restore failed to cancel exit");
        LauncherLog.Write("modules", $"tray restored attached={_tray?.IsAttached == true}");
        var older = Start();
        var latest = Start();
        ExitFromTray();
        await CheckDeferredAsync();
        await EndAsync(older);
        await CheckDeferredAsync();
        LauncherLog.Write("modules", "tray waiting for last child");
        _modules.GameLaunch.OnClose("tray.probe.closed", () => LauncherLog.Write("modules", "tray closed"));
        await EndAsync(latest);
        if (!_exitRequested || _deferredExit.Pending || sessions.Game.IsRunning)
            throw new InvalidOperationException("Last child did not trigger exit");
        LauncherLog.Write("modules", "tray exit requested");
    }
}
#endif
