using System.IO;

namespace LauncherVI.Engine;

internal static class LauncherDarnerLaunch
{
    private const string Switch = "DARNER_LAUNCHER";

    // After the last dual-mode build (20261224_4), run no longer accepts --set.
    internal static bool NativeOnly(string repo, string version) =>
        repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase) &&
        LauncherVersionNames.TryParse(version, out var release) && release.Date >= new DateTime(2026, 12, 25);

    // With no catalog, never infer a standalone preload command from the Classic adapter.
    internal static bool PreparesDuringRun(string repo, string version, RepositoryVersion? contract) =>
        NativeOnly(repo, version) && contract is not { ShaderCache: { Supported: true, Precompile: not null } };

    // The 2027.01.01 outer executable checks this variable before menu_style.ini.
    // Old catalogs either omitted it or used "default", which Darner treats as ON.
    // Keep explicit opt-ins and translate old raw arguments before the title separator.
    internal static LaunchPlan? Finish(string repo, string version, LaunchPlan? plan)
    {
        if (plan is null || !repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase) ||
            !LauncherVersionNames.TryParse(version, out var release) || release.Date < new DateTime(2027, 1, 1) ||
            !Path.GetFileName(plan.Exe).Equals("darner.exe", StringComparison.OrdinalIgnoreCase) ||
            plan.Args is not ["run", ..])
            return plan;

        // Darner accepts environment variables, including raw --set entries copied
        // from older Launcher VI instructions. Never consume title arguments.
        for (int i = 0; i < plan.Args.Count && plan.Args[i] != "--";)
        {
            string arg = plan.Args[i];
            string assignment = arg == "--set" && i + 1 < plan.Args.Count ? plan.Args[i + 1] :
                arg.StartsWith("--set=", StringComparison.Ordinal) ? arg[6..] : "";
            int separator = assignment.IndexOf('=');
            if (separator <= "DARNER_".Length || !assignment.StartsWith("DARNER_", StringComparison.OrdinalIgnoreCase) ||
                !assignment[..separator].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                i++;
                continue;
            }
            plan.Env[assignment[..separator].ToUpperInvariant()] = assignment[(separator + 1)..];
            plan.Args.RemoveRange(i, arg == "--set" ? 2 : 1);
        }

        string? value = GameSettingPins.ExplicitValue(Switch, plan.Env, null);
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("default", StringComparison.OrdinalIgnoreCase))
            value = "0";
        plan.Env[Switch] = value;
        ApplyControls(plan.Env);
        return plan;
    }

    // Native reads the variables produced by its own Controls row (f1/base/begin.rs),
    // not the older DARNER_CONTROLS selector. Leave individual overrides intact.
    private static void ApplyControls(Dictionary<string, string> env)
    {
        if (!env.Remove("DARNER_CONTROLS", out var controls)) return;
        void SetDefault(string key, string value)
        {
            if (GameSettingPins.ExplicitValue(key, env, null) is null) env[key] = value;
        }
        switch (controls.Trim().ToLowerInvariant())
        {
            case "mnk" or "keyboard":
                SetDefault("DARNER_MNK", "1");
                SetDefault("DARNER_NO_PADS", "1");
                break;
            case "pad" or "gamepad" or "dualsense":
                SetDefault("DARNER_MNK", "0");
                // A saved keyboard-only menu choice would otherwise disable the pad.
                SetDefault("DARNER_NO_PADS", "0");
                if (controls.Trim().Equals("dualsense", StringComparison.OrdinalIgnoreCase))
                {
                    SetDefault("DARNER_DUALSENSE", "1");
                    SetDefault("DARNER_PROMPTS", "playstation");
                }
                break;
        }
    }
}
