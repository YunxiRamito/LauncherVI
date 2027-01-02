using LauncherVI.Engine;

internal static class WingVInChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        const string repo = "wingvindev/WingVIn";
        var profile = LauncherPortProfiles.ResolveForRepo(repo);
        check(profile?.Id == "wingvin", "WingVIn embedded profile");
        if (profile is null) return;
        check(LauncherPortProfiles.ResolveForRepo("WINGVIN") == profile &&
              LauncherPortProfiles.ResolveForRepo("someone/WingVIn-Rdna2") is null &&
              LauncherPortProfiles.ResolveForRepo("someone/WingVIn") is null &&
              LauncherPortProfiles.ResolveForRepo(repo, new RepositoryVersion { LaunchProfileJson = "false" }) is null,
            "exact identity, no forks or disabled profile");
        var older = LauncherPortProfiles.ParseCloudCatalog("""{"profiles":[{"id":"vodka"}]}""");
        check(LauncherPortProfiles.ResolveForRepo(repo, older)?.Id == profile.Id,
            "earlier cloud catalog keeps embedded WingVIn");
        check(LauncherPortProfiles.ParseCloudCatalog("""{"profiles":[{"id":"private"}]}""").Count == 1,
            "unrelated custom profile catalog untouched");

        string install = Directory.CreateDirectory(Path.Combine(root, "WingVIn")).FullName;
        string game = Path.Combine(root, "玩家的游戏 & data");
        string exe = Path.Combine(install, "WingVIn.exe");
        File.WriteAllText(exe, "stub");
        string config = Path.Combine(install, "config.toml");
        File.WriteAllText(config, "[display]\nfullscreen = true\n");
        Directory.CreateDirectory(Path.Combine(install, "shader-replace"));
        check(!LauncherNvidiaProfile.CanProbeBeforeLaunch(repo, exe, ["run"]) &&
            LauncherPortRegistry.KnownProcessNames.Contains("wingvin") &&
            !LauncherPortRegistry.IsLarpFamily(repo), "AMD port does not receive NVIDIA or LARP handling");
        var entry = LauncherPortRegistry.HeadlessCandidates.Single(c => c.Pattern.IsMatch("WingVIn"));
        var version = new RepositoryVersion { Name = "0.1.23",
            Launch = new() { Executable = entry.Relative, Arguments = entry.Args } };
        var context = new VersionContractContext { InstallDir = install, GameDir = game };
        var plan = LauncherVersionContract.BuildLaunchPlan(version, context, out var error);
        check(plan?.Exe == exe && plan.Args.SequenceEqual(["run", "--game", game]), "direct command " + error);
        if (plan is null) return;
        LaunchPlan Apply(LaunchPlan source, Dictionary<string, string> settings) =>
            LauncherPortProfiles.ApplyToLaunchPlan(profile, source, settings, install, root, game);
        var defaults = Apply(plan, new());
        check(defaults.Args.SequenceEqual(plan.Args) && defaults.Env.Count == 0, "inherit native config by default");
        Dictionary<string, string> values = new()
        {
            ["display.fullscreen"] = "false", ["display.upscaler"] = "fsr4",
            ["run.precompile"] = "first", ["profile"] = "Player 1",
        };
        var edited = Apply(plan, values);
        check(LaunchPlan.ArgumentValue("display.fullscreen", edited.Args) == "false" &&
            LaunchPlan.ArgumentValue("display.upscaler", edited.Args) == "fsr4" &&
            LaunchPlan.ArgumentValue("run.precompile", edited.Args) == "first" &&
            edited.Args.Contains("--profile=Player 1") && edited.Args.Count(a => a == "--set") == 3,
            "multi-key launch and named profile");
        check(Apply(edited, values).Args.SequenceEqual(edited.Args), "no duplicate flags on reapplication");
        plan.Args.AddRange(["-p", "custom", "--precompile=off", "--set=display.upscaler=fsr3", "--", "--set", "display.fullscreen=true"]);
        var custom = Apply(plan, values);
        check(custom.Args.SequenceEqual(["run", "--game", game, "-p", "custom", "--precompile=off",
                "--set=display.upscaler=fsr3", "--set", "display.fullscreen=false", "--", "--set", "display.fullscreen=true"]),
            "manual options win before the title separator");
        check(Apply(new LaunchPlan { Exe = exe, Args = ["gui"] }, values).Args.SequenceEqual(["gui"]),
            "GUI remains an explicit choice");
        check(File.ReadAllText(config) == "[display]\nfullscreen = true\n" && Directory.GetFiles(install).Length == 2,
            "no edits to portable configuration or saves");
    }
}
