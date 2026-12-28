using System.Diagnostics;

namespace LauncherVI.Engine;

// Only the launch helpers are linked into these checks. No launcher log, job or game directory is needed.
internal static class LauncherLog
{
    internal static void Write(string category, string text) { }
    internal static void FlushGameOutput() { }
}
internal static class LauncherGameAssets { internal const string ScarlettExecutable = "game.exe"; }
internal static class LauncherJob { internal static void KillTree(Process process) => throw new NotSupportedException(); }

internal static class MirrorChecks
{
    private sealed class Mirror : IDisposable
    {
        internal int Releases;
        public void Dispose() => Interlocked.Increment(ref Releases);
    }

    internal static void Run(Action<bool, string> check)
    {
        string root = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath();
        var failed = new Mirror();
        using var missing = new LauncherExe.TrackedProcess(LauncherProcess.StartInfo(
            Path.Combine(root, Guid.NewGuid() + ".exe"), []), failed);
        try
        {
            LauncherExe.StartOrDispose(missing);
            throw new InvalidOperationException("missing executable started");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            check(failed.Releases == 1, "creation failure releases mirror and process before rethrow");
        }
        if (!OperatingSystem.IsWindows()) return;

        string name = "LauncherVI.MirrorChecks." + Guid.NewGuid().ToString("N");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        Process Probe(Mirror mirror)
        {
            string exe = Environment.ProcessPath!;
            List<string> args = ["--mirror-probe", name];
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                args.Insert(0, typeof(MirrorChecks).Assembly.Location);
            var process = new LauncherExe.TrackedProcess(LauncherProcess.StartInfo(exe, args, root), mirror);
            LauncherExe.StartOrDispose(process);
            return process;
        }

        var original = new Mirror();
        var retry = new Mirror();
        using var wrapper = Probe(original);
        using var handle = Process.GetProcessById(wrapper.Id);
        try
        {
            using var game = Probe(retry);
            var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
            var run = sessions.Begin(new() { RepositoryId = "handoff" });
            run.AttachWrapper(wrapper);
            run.AttachGame(game, game.Id);
            check(original.Releases == 1 && retry.Releases == 0 && !handle.HasExited && sessions.Current == game,
                "handoff or cancelled wait releases only the wrapper mirror and leaves the child running");
            stop.Set();
            check(game.WaitForExit(15000) && game.ExitCode == 0 &&
                SpinWait.SpinUntil(() => Volatile.Read(ref retry.Releases) == 1, 5000),
                "normal exit owns the retry mirror");
            check(run.Finish(0) && !run.Finish(0) && original.Releases == 1 && retry.Releases == 1 && failed.Releases == 1,
                "exit plus disposal cannot double release or cross attempts");
        }
        finally
        {
            stop.Set();
            handle.WaitForExit(15000);
        }
    }
}
