using LauncherVI.Engine;

internal static class GameSettingPinChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Save(string _, string key, string? value)
        {
            if (value is null) saved.Remove(key);
            else saved[key] = value;
        }
        LaunchPlan Plan(PortLaunchProfile profile, LaunchPlan? plan = null, bool workaround = false,
            IReadOnlySet<string>? protect = null) =>
            LauncherPortProfiles.ApplyToLaunchPlan(profile, plan ?? new(), saved, root, root, root,
                applySidecars: false, protectedEnvKeys: protect, disableUpscaler: workaround);

        const string generatorEnv = "LARP_FRAME_GENERATOR", multiplierEnv = "LARP_FRAME_GENERATION";
        const string upscalerEnv = "LARP_UPSCALER", larp = "gamingwithhomie/larp";
        var upstream = LauncherPortProfiles.ResolveForRepo(larp)!;
        var doc = PortIniDocument.Parse("[picture]\nframe_generator = fsr\nframe_generation = 2x\nkeep = untouched\n");
        check(LauncherPortIniStore.SaveSettings(upstream, doc, out _, root), "write fixture");
        string path = LauncherPortIniStore.ResolveSettingsIniPath(upstream, root);
        string initial = File.ReadAllText(path);
        foreach (string repo in new[] { larp, "Decbuan/Larp-D", "skuza-oss/vodka" })
        {
            var profile = LauncherPortProfiles.ResolveForRepo(repo)!;
            var fg = profile.FindOption("frame_generation")!;
            var engine = profile.FindOption("frame_generator")!;
            check(GameSettingPins.EnvKey(profile, fg) == multiplierEnv &&
                GameSettingPins.EnvKey(profile, engine) == generatorEnv, repo + " exact frame keys");
            check(!GameSettingPins.CanPinValue(profile, fg, "default") &&
                !GameSettingPins.CanPinValue(profile, fg, "unknown"), repo + " skip default and invalid choices");
            check(!Plan(profile).Env.ContainsKey(multiplierEnv), repo + " ordinary file never locks F10");
            GameSettingPins.SetPin(Save, repo, profile, fg, "off");
            check(Plan(profile).Env.GetValueOrDefault(multiplierEnv) == "off" &&
                !Plan(profile).Env.ContainsKey(generatorEnv), repo + " explicit off locks only multiplier");
            check(LauncherPortProfiles.ResolveEffectiveValue(profile, fg, saved, doc) == "off",
                repo + " override visible in UI");
            GameSettingPins.SetPin(Save, repo, profile, fg, null);
            check(LauncherPortProfiles.ResolveEffectiveValue(profile, fg, saved, doc) == "2x"
                && !Plan(profile).Env.ContainsKey(multiplierEnv), repo + " unlock reveals F10 setting");
        }

        var up = upstream.FindOption("upscaler")!;
        GameSettingPins.SetPin(Save, larp, upstream, up, "dlss");
        check(Plan(upstream, workaround: true).Env.GetValueOrDefault(upscalerEnv) == "off",
            "upstream workaround wins over a saved pin");
        check(Plan(upstream, new LaunchPlan { Env = { [upscalerEnv] = "off" } }).Env[upscalerEnv] == "off",
            "explicit environment and compatibility values win");
        check(!Plan(upstream, protect: new HashSet<string> { "larp_upscaler" }).Env.ContainsKey(upscalerEnv),
            "case insensitive protected keys");
        check(LauncherPortProfiles.ApplyEnvToPrecompile(upstream, new Dictionary<string, string>(), saved,
            root, root, root).GetValueOrDefault(upscalerEnv) == "dlss", "precompile uses same override");
        saved.Clear();

        var vodka = LauncherPortProfiles.ResolveForRepo("skuza-oss/vodka", new RepositoryVersion
        {
            Name = "0.9.2", LaunchProfileJson = "\"vodka-08\"",
        })!;
        GameSettingPins.SetPin(Save, "skuza-oss/vodka", vodka, vodka.FindOption("frame_generator")!, "xess");
        GameSettingPins.SetPin(Save, "skuza-oss/vodka", vodka, vodka.FindOption("frame_generation")!, "3x");
        var env = Plan(vodka).Env;
        check(env.GetValueOrDefault(generatorEnv) == "xess" && env.GetValueOrDefault(multiplierEnv) == "3x"
            && env.GetValueOrDefault("LARP_XESS_FG") == "3", "VODKA XeSS sidecar uses effective generator and multiplier");
        var overridden = Plan(vodka, new LaunchPlan { Args = ["--set", generatorEnv + "=fsr"] });
        check(!overridden.Env.ContainsKey(generatorEnv) && !overridden.Env.ContainsKey("LARP_XESS_FG"),
            "native --set beats the pin, including its companion");
        var custom = Plan(vodka, new LaunchPlan { Env = { [multiplierEnv] = "2x" } });
        check(custom.Env[multiplierEnv] == "2x" && custom.Env.GetValueOrDefault("LARP_XESS_FG") == "2",
            "companion follows explicit multiplier");
        saved.Clear();

        const string nerr = "kodachromez/nerr-kodachrome";
        const string contract = """
            {"id":"nerr-54","storage":{"dataLayout":"direct","titleId":"7952987A"},
              "pages":[{"id":"graphics","sections":[{"id":"sr","options":[
                {"key":"n54_up","default":"default","target":"env","targetKey":"LARP_UPSCALER","choices":["default","dlss","fsr"]},
                {"key":"n54_quality","default":"default","target":"env","targetKey":"LARP_UPSCALER_SCALE","choices":["default","quality"]},
                {"key":"n54_generator","default":"default","target":"env","targetKey":"LARP_FRAME_GENERATOR","choices":["default","fsr","dlss"]},
                {"key":"n54_fg","default":"default","target":"env","targetKey":"LARP_FRAME_GENERATION","choices":["default","off","2x","3x"]},
                {"key":"n54_reflex","default":"default","target":"env","targetKey":"LARP_REFLEX","choices":["default","on"]},
                {"key":"n54_other","default":"default","target":"env","targetKey":"OTHER","choices":["default","on"]}
              ]}]}]}
            """;
        PortLaunchProfile Resolve(string version, string repository = nerr) =>
            LauncherPortProfiles.ResolveForRepo(repository, new RepositoryVersion
                { Name = version, LaunchProfileJson = contract })!;
        foreach (string release in new[] { "5.4", "6.0", "6.0.1" })
        {
            var profile = Resolve(release);
            check(LauncherPortIniStore.ResolveSettingsIniPath(profile, root) == path &&
                profile.AllOptions().Count(o => GameSettingPins.CanPin(profile, o)) == 5 &&
                profile.FindOption("n54_other")!.Target == "env", release + " shares only the five known settings");
            var engine = profile.FindOption("n54_generator")!;
            check(GameSettingPins.CanPinValue(profile, engine, "skodar") == (release != "5.4"),
                release + " exposes only supported engines");
            saved["n54_generator"] = "dlss";
            saved["n54_fg"] = "off";
            check(Plan(profile).Env.GetValueOrDefault(generatorEnv) == "dlss"
                && Plan(profile).Env.GetValueOrDefault(multiplierEnv) == "off", release + " retains legacy pins");
            GameSettingPins.SetPin(Save, nerr, profile, engine, null);
            check(!saved.ContainsKey("n54_generator") && !Plan(profile).Env.ContainsKey(generatorEnv)
                && Plan(profile).Env.GetValueOrDefault(multiplierEnv) == "off"
                && LauncherPortProfiles.ResolveEffectiveValue(profile, engine, saved, doc) == "fsr",
                release + " releases only the selected legacy pin");
            saved.Clear();
        }
        check(Resolve("6.0.2").FindOption("n54_fg")!.Target == "env" &&
            Resolve("6.0", "another/port").FindOption("n54_fg")!.Target == "env", "unknown contracts unchanged");
        check(File.ReadAllText(path) == initial, "projection, pin, launch and unpin leave settings.ini intact");

        var rdna = LauncherGpuInventory.Classify("AMD Radeon RX 9070 XT") with { DedicatedMemoryMiB = 16384 };
        foreach (var (portRepo, expectedEnvPrefix, eligible) in new[]
        {
            ("DKSus17/Suspect", "SUSPECT_", false),
            ("Beer-XOF/Beer", "BEER_", false),
            ("ka1qux/clancy-larp", "CLANCY_", true),
            ("TrustNo1/Darner", "DARNER_", false),
            ("RedLightDOWN/VIvidia", "VICTORY_", false),
            ("ByBogdy/victory-bogdy", "BOGDY_", true),
            ("naixue2233/yukibare", "YUKIBARE_", false),
            ("ClemEsBot1/vodka-continued", "LARP_", true),
            ("recompdev/tequila", "LARP_", true),
            ("MishuMocha/LarpSandwich", "LARP_", true),
            ("gimzzy/GimzzyLarp", "LARP_", true),
            ("larp-more-better/larp-more-better", "LARP_", true),
            ("kodachromez/nerr-kodachrome", "LARP_", true),
        })
        {
            var p = LauncherPortProfiles.ResolveForRepo(portRepo)!;
            var u = p.FindOption("upscaler")!;
            string key = expectedEnvPrefix + "UPSCALER";
            var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { portRepo };
            LaunchPlan Final(LaunchPlan? input = null, IReadOnlySet<string>? protect = null) =>
                LauncherLarpLaunch.ApplyRdna4Workaround(Plan(p, input,
                    LauncherLarpLaunch.Rdna4Enabled(portRepo, enabled), protect), portRepo, enabled, p);
            check(GameSettingPins.EnvKey(p, u) == key, $"{portRepo} maps upscaler pin to {key}");
            check(GameSettingPins.RuntimeKeys(p).Contains(key) && !GameSettingPins.RuntimeKeys(p).Contains("")
                && !GameSettingPins.RuntimeKeys(p).Contains(expectedEnvPrefix + "DATA_DIR"),
                $"{portRepo} exposes only mapped runtime keys");
            if (p.Id == "victory-bogdy")
                check(u.AtLaunch && p.FindOption("upscaler_mode") is { AtLaunch: true } mode &&
                    !GameSettingPins.CanPin(p, mode), "only the verified restart-only Bogdy upscaler is pinnable");
            check(GameSettingPins.Rdna4UpscalerKey(p) == (eligible ? key : null) &&
                LauncherLarpLaunch.Rdna4Enabled(portRepo, enabled) == eligible, $"{portRepo} actual recovery support");
            check(Final().Env.GetValueOrDefault(key) == (eligible ? "off" : null), $"{portRepo} no existing pin");
            GameSettingPins.SetPin(Save, portRepo, p, u, "fsr");
            var final = Final();
            string expected = eligible ? "off" : "fsr";
            check(final.Env.GetValueOrDefault(key) == expected && (key == upscalerEnv || !final.Env.ContainsKey(upscalerEnv)),
                $"{portRepo} emits only the runtime's own setting");
            check(Plan(p, workaround: true).Env.GetValueOrDefault(key) == expected &&
                LauncherPortProfiles.ApplyEnvToPrecompile(p, new Dictionary<string, string>(), saved,
                    root, root, root, disableUpscaler: true).GetValueOrDefault(key) == expected,
                $"{portRepo} launch and precompile agree even with a stale workaround");
            check(!Final(new LaunchPlan { Args = ["--set", key.ToLowerInvariant() + "=fsr"] }).Env.ContainsKey(key)
                && Final(new LaunchPlan { Env = { [key] = "fsr" } }).Env[key] == "fsr"
                && !Final(protect: new HashSet<string> { key.ToLowerInvariant() }).Env.ContainsKey(key),
                $"{portRepo} preserves explicit arguments, environment and protected names");
            check(LauncherLarpLaunch.DiagnoseRdna4Crash(portRepo, "fixture.exe", unchecked((int)0x80000003),
                LauncherLarpLaunch.Failure.None, null, final.Env, true, [rdna], GameSettingPins.Rdna4UpscalerKey(p))
                == LauncherLarpLaunch.Rdna4CrashKind.None, $"{portRepo} no repeated or unsupported recovery prompt");
            enabled.Clear();
            check(Final().Env.GetValueOrDefault(key) == "fsr" && GameSettingPins.PinnedValue(p, u, saved) == "fsr",
                $"{portRepo} removing recovery restores the pin");
            check(LauncherLarpLaunch.DiagnoseRdna4Crash(portRepo, "fixture.exe", unchecked((int)0x80000003),
                LauncherLarpLaunch.Failure.None, null, Final().Env, true, [rdna], GameSettingPins.Rdna4UpscalerKey(p))
                == (eligible ? LauncherLarpLaunch.Rdna4CrashKind.UpscalerInitBreakpoint : LauncherLarpLaunch.Rdna4CrashKind.None),
                $"{portRepo} offers a fix only when supported and not already off");
            saved.Clear();
        }
        const string mini = "Androtim/MiniXS";
        var legacy = new HashSet<string> { mini, "Beer-XOF/Beer" };
        check(LauncherLarpLaunch.ApplyRdna4Workaround(new(), mini, legacy).Env.GetValueOrDefault(upscalerEnv) == "off"
            && !LauncherLarpLaunch.ApplyRdna4Workaround(new(), "Beer-XOF/Beer", legacy).Env.ContainsKey(upscalerEnv)
            && !LauncherLarpLaunch.ApplyRdna4Workaround(new() { Args = ["--set=LARP_UPSCALER=fsr"] }, mini, legacy)
                .Env.ContainsKey(upscalerEnv), "legacy recovery stays scoped and honors explicit switches");
        check(LauncherLarpLaunch.DiagnoseRdna4Crash(mini, "fixture.exe", unchecked((int)0x80000003),
            LauncherLarpLaunch.Failure.None, null, null, true, [rdna], args: ["--set=LARP_UPSCALER=fsr"])
            == LauncherLarpLaunch.Rdna4CrashKind.None, "no ineffective recovery when explicit switches win");
        check(GameSettingPins.Rdna4UpscalerKey(Resolve("5.4")) is null,
            "a profile without an off choice cannot disable the upscaler");
        var vodkaProfile = LauncherPortProfiles.ResolveForRepo("skuza-oss/vodka")!;
        GameSettingPins.SetPin(Save, "skuza-oss/vodka", vodkaProfile, vodkaProfile.FindOption("upscaler")!, "fsr");
        saved[LauncherLarpLaunch.DisableUpscalerProfileKey] = "true";
        check(Plan(vodkaProfile).Env.GetValueOrDefault(upscalerEnv) == "off", "existing VODKA toggle still beats the pin");
        saved.Clear();
        check(File.ReadAllText(path) == initial, "recovery and pin changes never rewrite the original INI");
    }
}
