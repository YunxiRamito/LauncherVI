using System.IO;

namespace LauncherVI.Engine;

internal static class LauncherYukibare
{
    // Yukibare's "play" can trigger its own preload after Launcher VI skipped "preload --all".
    // It filters inherited switches, so pass --set to this play invocation only. Do not
    // forge a warmed marker or modify the saved launch profile / recovery snapshot.
    internal static LaunchPlan SkipAutomaticPreload(string repo, LaunchPlan plan)
    {
        const string key = "YUKIBARE_FIRST_START_PRELOAD";
        const string force = "YUKIBARE_PRELOAD";
        if (!string.Equals(repo.Trim(), "naixue2233/yukibare", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(plan.Exe), "yukibare.exe", StringComparison.OrdinalIgnoreCase) ||
            plan.Args is not ["play", ..] || LaunchPlan.ArgumentValue(key, plan.Args) is not null ||
            plan.Args.TakeWhile(arg => arg != "--").Contains("--preload") ||
            LaunchPlan.ArgumentValue(force, plan.Args) == "1" ||
            // Plan dictionaries can be ordinal, but Windows environment names are case-insensitive.
            plan.Env.Any(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals(force, StringComparison.OrdinalIgnoreCase) && pair.Value == "1"))
            return plan;

        var args = new List<string>(plan.Args);
        int end = args.IndexOf("--");
        args.InsertRange(end < 0 ? args.Count : end, ["--set", key + "=0"]);
        return new LaunchPlan
        {
            Exe = plan.Exe, Workdir = plan.Workdir, Args = args,
            Context = plan.Context, Env = plan.Env, Notes = plan.Notes
        };
    }
}
