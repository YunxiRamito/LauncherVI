using System.Diagnostics;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class CustomGameRun
{
    internal static async Task<(Process Game, int? Exit, string? Error)> StartAsync(
        ModuleLifetime lifetime, LaunchPlan plan, LaunchSessions.Attempt attempt, LarpSafeMode.Choice mode,
        LauncherLarpLaunch.Output? output, bool autoLmb, bool console,
        Action<string> progress, Action safeMode, Action refreshStop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (output != null)
        {
            var game = LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir,
                LarpSafeMode.EnvironmentFor(plan, mode), GameOutput.Route(lifetime,
                    ("game.safe", line => { if (LarpSafeMode.IsBanner(line)) safeMode(); }),
                    ("game.larp", output.Observe),
                    ("game.progress", progress),
                    ("game.log", line => LauncherLog.WriteGameOutput("larp", line))), console);
            attempt.AttachGame(game, game.Id);
            return (game, null, null);
        }

        var tail = new ScriptOutput();
        var process = LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir, plan.Env, GameOutput.Route(lifetime,
            ("game.log", line => LauncherLog.WriteGameOutput("repo", line)),
            ("game.progress", autoLmb ? progress : null),
            ("game.tail", tail.Observe)), console, CustomLaunch.IsConsoleHost(plan.Exe) ? CustomLaunch.ConsoleOutputEncoding() : null);
        attempt.AttachGame(process, process.Id, deferStarted: true);
        lifetime.TryRun("launch.stop-button", refreshStop);
        var exit = await CustomLaunch.ExitCodeSoonAsync(process, TimeSpan.FromSeconds(2), token);
        token.ThrowIfCancellationRequested();
        var error = tail.Error(plan.Exe, exit);
        if (error == null) attempt.ReportStarted(process.Id);
        return (process, exit, error);
    }
}
