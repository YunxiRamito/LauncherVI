using System.Diagnostics;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class GameRetryProcess
{
    internal static Process Start(this GameExitRetry retry, ModuleLifetime lifetime, bool logMode, LauncherLarpLaunch.Output? output,
        Action confirmSafeMode)
    {
        var plan = retry.Plan;
        if (output is null)
        {
            LauncherLog.Write("launch", $"Series S 重试：{LauncherLaunch.DescribeArgv(plan.Args)}");
            return LauncherExe.StartDetached(plan.Exe, plan.Args, plan.Workdir, plan.Env, logMode);
        }
        LauncherLog.Write("launch", "larp: restarting once with a lower streaming budget and frame generation off");
        return LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir, plan.Env, GameOutput.Route(lifetime,
            ("game.safe", line => { if (LarpSafeMode.IsBanner(line)) confirmSafeMode(); }),
            ("game.larp", output.Observe),
            ("game.log", line => LauncherLog.WriteGameOutput("larp", line))), logMode);
    }
}
