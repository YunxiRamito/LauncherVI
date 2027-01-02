using LauncherVI.Engine;

internal static class DarnerLaunchChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        const string repo = "TrustNo1/Darner", current = "20270101_1", key = "DARNER_LAUNCHER";
        var version = new RepositoryVersion
        {
            Name = current,
            Launch = new()
            {
                Executable = "{installDir}/darner.exe",
                Arguments = ["run", "{gameDir}/game_scarlett_master.exe", "--execute"],
                Environment = new Dictionary<string, string> { ["DARNER_HOME"] = "{dataDir}" }
            }
        };
        var context = new VersionContractContext
        {
            InstallDir = Path.Combine(root, "Darner"), DataDir = root, GameDir = Path.Combine(root, "游戏 目录")
        };
        LaunchPlan Build(string? extra = null)
        {
            var extras = new LauncherVersionContract.ContractLaunchExtras
            {
                SupportsSet = !LauncherDarnerLaunch.NativeOnly(repo, current),
                Sets = extra is null ? [] : [new(key, extra)]
            };
            return LauncherVersionContract.BuildLaunchPlan(version, context, out var error, extras)
                ?? throw new InvalidOperationException(error);
        }
        LaunchPlan Finish(LaunchPlan plan) => LauncherDarnerLaunch.Finish(repo, current, plan)!;

        check(LauncherDarnerLaunch.PreparesDuringRun(repo, current, null) &&
              !LauncherDarnerLaunch.PreparesDuringRun(repo, "20261224_4", null) &&
              !LauncherDarnerLaunch.PreparesDuringRun("fork/Darner", current, null),
            "an offline Native launch never falls back to the Classic preload command");
        check(!LauncherDarnerLaunch.PreparesDuringRun(repo, current, new RepositoryVersion
            { ShaderCache = new() { Supported = true, Precompile = new() } }),
            "an explicit standalone precompile plan takes precedence");

        var defaults = Finish(Build());
        check(defaults.Env.GetValueOrDefault(key) == "0" && defaults.Env["DARNER_HOME"] == root &&
              defaults.Args.SequenceEqual(["run", context.GameDir + "/game_scarlett_master.exe", "--execute"]),
            "old offline contract runs directly with the same game and home");
        check(Finish(Build("default")).Env[key] == "0", "legacy default never enables the Darner window");
        check(Finish(Build("1")).Env[key] == "1" && !Finish(Build("1")).Args.Contains("--set"),
            "enabled extra setting becomes a process variable");
        var explicitArgs = Build();
        explicitArgs.Args.AddRange(["--set", key + "=0", "--set=" + key + "=1", "--", "--set", key + "=0"]);
        var first = Finish(explicitArgs);
        check(first.Env[key] == "1" && first.Args.Skip(3).SequenceEqual(["--", "--set", key + "=0"]),
            "last explicit launcher argument wins, preserving title arguments");
        check(Finish(first).Env[key] == "1", "reapplying the launch policy respects the selected value");
        foreach (string mode in new[] { "auto", "mnk", "pad", "dualsense" })
        {
            var controller = Build();
            controller.Env["DARNER_CONTROLS"] = mode;
            var env = Finish(controller).Env;
            check(!env.ContainsKey("DARNER_CONTROLS") &&
                  env.GetValueOrDefault("DARNER_MNK") == (mode == "auto" ? null : mode == "mnk" ? "1" : "0") &&
                  env.GetValueOrDefault("DARNER_NO_PADS") == (mode == "auto" ? null : mode == "mnk" ? "1" : "0") &&
                  env.GetValueOrDefault("DARNER_DUALSENSE") == (mode == "dualsense" ? "1" : null) &&
                  env.GetValueOrDefault("DARNER_PROMPTS") == (mode == "dualsense" ? "playstation" : null),
                $"Native input variables for {mode}");
        }
        var overrides = Build();
        overrides.Env["DARNER_CONTROLS"] = "dualsense";
        overrides.Env["DARNER_MNK"] = "1";
        overrides.Args.AddRange(["--set", "DARNER_PROMPTS=xbox", "--set=DARNER_DUALSENSE=0"]);
        var custom = Finish(overrides);
        check(custom.Env["DARNER_MNK"] == "1" && custom.Env["DARNER_PROMPTS"] == "xbox" &&
              custom.Env["DARNER_DUALSENSE"] == "0" && custom.Args.Count == 3,
            "explicit native input variables win");
        var profile = LauncherPortProfiles.ResolveForRepo(repo)!;
        LaunchPlan Profile(Dictionary<string, string> values) => LauncherPortProfiles.ApplyToLaunchPlan(
            profile, Build(), values, context.InstallDir, root, context.GameDir, applySidecars: false);
        check(Profile(new()).Env.GetValueOrDefault(key) == "0", "bundled settings skip the window without a saved choice");
        check(Finish(Profile(new() { ["darner_launcher"] = "default" })).Env[key] == "0",
            "previously saved default still launches directly");
        var optIn = Finish(Profile(new() { ["darner_launcher"] = "1", ["controls"] = "dualsense" }));
        check(optIn.Env.GetValueOrDefault(key) == "1" &&
              optIn.Env.GetValueOrDefault("DARNER_PROMPTS") == "playstation", "explicit native window and DualSense");
        check(LauncherPortIniStore.ResolveSettingsIniPath(profile, root, context.InstallDir) ==
              Path.Combine(root, "data", "7952987A", "settings.ini"), "native picture settings use DARNER_HOME/data");
        foreach (string choice in new[] { "0", "1" })
        {
            var edited = LauncherPortProfiles.ApplyToLaunchPlan(profile, Build(choice),
                new Dictionary<string, string> { ["darner_launcher"] = choice == "0" ? "1" : "0" },
                context.InstallDir, root, context.GameDir, applySidecars: false,
                protectedEnvKeys: LauncherLaunchMerge.ProtectedEnvKeysFor(false, [key]));
            check(Finish(edited).Env[key] == choice, $"explicit setting {choice} overrides the profile");
        }
        check(!LauncherDarnerLaunch.NativeOnly(repo, "20261224_4") &&
              LauncherDarnerLaunch.NativeOnly(repo, "20261225_1") &&
              !LauncherDarnerLaunch.NativeOnly("fork/Darner", current), "native-only syntax is scoped");
        foreach (var (owner, name) in new[] { ("fork/Darner", current), (repo, "20261230_1"), (repo, "other") })
            check(!LauncherDarnerLaunch.Finish(owner, name, Build())!.Env.ContainsKey(key), $"untouched {owner} {name}");
        var command = Build();
        command.Args.Clear();
        command.Args.Add("get-xess");
        check(!Finish(command).Env.ContainsKey(key), "component downloads unaffected");
    }
}
