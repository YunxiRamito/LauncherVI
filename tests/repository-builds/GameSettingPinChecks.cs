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
        check(!Plan(upstream, workaround: true).Env.ContainsKey(upscalerEnv), "keep RDNA workaround available");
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

        // Verify port-specific pin env prefixes and RDNA disableUpscaler across newly added profiles.
        foreach (var (portRepo, expectedEnvPrefix) in new[]
        {
            ("Beer-XOF/Beer", "BEER_"),
            ("ka1qux/clancy-larp", "CLANCY_"),
            ("TrustNo1/Darner", "DARNER_"),
            ("RedLightDOWN/VIvidia", "VICTORY_"),
            ("ByBogdy/victory-bogdy", "BOGDY_"),
            ("naixue2233/yukibare", "YUKIBARE_"),
            ("ClemEsBot1/vodka-continued", "LARP_"),
            ("recompdev/tequila", "LARP_"),
        })
        {
            var p = LauncherPortProfiles.ResolveForRepo(portRepo)!;
            var u = p.FindOption("upscaler")!;
            string? uEnv = GameSettingPins.EnvKey(p, u);
            check(uEnv == expectedEnvPrefix + "UPSCALER", $"{portRepo} maps upscaler pin to {expectedEnvPrefix}UPSCALER");
            GameSettingPins.SetPin(Save, portRepo, p, u, "fsr");
            check(Plan(p).Env.GetValueOrDefault(uEnv!) == "fsr"
                && !Plan(p, workaround: true).Env.ContainsKey(uEnv!),
                $"{portRepo} honors upscaler pin and RDNA disableUpscaler workaround");
            saved.Clear();
        }
    }
}
