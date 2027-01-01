using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class CnfStartupObserver
{
    internal static bool Matches(string repo, string executable) =>
        string.Equals(repo, "recklessfish/cnf-v2", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(executable), "cnf.exe", StringComparison.OrdinalIgnoreCase);

    // The audio dialog is the main HWND during the first launch. Never grant it a
    // successful game-window observation, including when the native UI stays visible.
    internal static Task<StartupWindowObservation> ObserveAsync(Process process,
        Func<int?, Func<Process, bool>?, Task<bool>> present, CancellationToken token) =>
        Task.Run(async () =>
        {
            var idle = Stopwatch.StartNew();
            var elapsed = Stopwatch.StartNew();
            var audio = new CnfAudioPreparation(process.Id);
            var gate = new object();
            bool Cancel(Process target)
            {
                lock (gate) return target == process && !token.IsCancellationRequested && audio.Cancel();
            }

            try
            {
                bool allowTakeover = true;
                while (idle.Elapsed < TimeSpan.FromSeconds(120) && elapsed.Elapsed < TimeSpan.FromMinutes(30))
                {
                    token.ThrowIfCancellationRequested();
                    process.Refresh();
                    if (process.HasExited) return StartupWindowObservation.ExitedBeforeWindow;
                    var hwnd = process.MainWindowHandle;
                    bool native = audio.IsPreparationWindow(hwnd);
                    if (native || audio.Attached)
                    {
                        idle.Restart();
                        if (allowTakeover)
                        {
                            // A live presentation surface must acknowledge ownership before
                            // even the first hide request. Loss of that surface restores CNF.
                            if (!audio.Attached) allowTakeover = await present(null, null).ConfigureAwait(false);
                            if (allowTakeover)
                            {
                                int? percent;
                                lock (gate) percent = audio.Poll();
                                allowTakeover = await present(percent, audio.Attached ? Cancel : null).ConfigureAwait(false);
                                if (!allowTakeover) lock (gate) audio.Release();
                            }
                        }
                    }
                    // CNF may ask for a gamertag next. Keep native prompts visible.
                    else if (audio.IsDialog(hwnd))
                        idle.Restart();
                    else if (hwnd != IntPtr.Zero)
                        return StartupWindowObservation.Seen;
                    // Catch the first dialog promptly. Once attached, poll at the UI refresh cadence.
                    int delay = !audio.Attached && elapsed.ElapsedMilliseconds < 3000 ? 25 : 150;
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
                or System.ComponentModel.Win32Exception) { }
            finally
            {
                lock (gate) audio.Dispose();
            }
            return StartupWindowObservation.Unknown;
        });
}
