using LauncherVI.Engine;

internal static class VodkaConsoleChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        const string repo = "skuza-oss/vodka";
        var profile = LauncherPortProfiles.FindById("vodka-08")!;
        var option = profile.FindOption("console")!;
        check(VodkaConsolePreset.Supports(repo, profile, option)
            && !VodkaConsolePreset.Supports("fork/vodka", profile, option)
            && !VodkaConsolePreset.Supports(repo, LauncherPortProfiles.FindById("vodka")!, option)
            && !VodkaConsolePreset.Supports(repo, profile, profile.FindOption("resolution")!),
            "PS5 Pro is scoped to the original VODKA 0.8 console menu");
        var choices = VodkaConsolePreset.Choices(option);
        check(choices.Select(c => c.Value).SequenceEqual(["series-s", "series-x", "ps5-pro"])
            && option.Choices.Count == 2, "UI-only choice leaves the shared CLI schema unchanged");
        foreach (string locale in new[] { "zh-CN", "zh-Hant", "en", "ja" })
            check(choices.Last().Label(locale) == "PS5 Pro" && VodkaConsolePreset.Hint(locale).Contains("12 GB"),
                $"PS5 Pro memory guidance in {locale}");

        string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = "; retained\n[picture]\nresolution = 1920x1080\nupscaler = dlss\n";
        File.WriteAllText(path, original);
        PortIniDocument? ini = null;
        string console = "series-s";
        bool Select(string value, bool nvidia = true) => VodkaConsolePreset.TrySave(path, console, value,
            nvidia, key => { console = key; return true; }, ref ini, out _);

        check(!VodkaConsolePreset.TrySave(path, console, "ps5-pro", true, _ => false, ref ini, out _)
            && File.ReadAllText(path) == original, "failed console save restores INI");
        check(Select("series-x") && Select("series-s") && File.ReadAllText(path) == original,
            "switching between Xbox consoles leaves custom graphics alone");
        check(Select("ps5-pro") && console == "series-x", "Pro persists real Series X");
        var disk = PortIniDocument.Load(path);
        var details = disk.GetSection("untested");
        check(details.Count == 47 && details["bvh_quality"] == "ultra"
            && details["vehicle_max_texture_quality"] == "ultra" && details["rt_directional_shadows"] == "low"
            && details.All(kv => profile.AllOptions().Any(o => o.Section == "untested" && o.TargetKey == kv.Key
                && o.Choices.Any(c => c.Value == kv.Value))), "all 47 original detail values exist in this profile");
        check(disk.Get("picture", "ray_reconstruction") == "on" && disk.Get("picture", "reflex") == "boost"
            && disk.Get("picture", "resolution") == "1920x1080" && disk.Serialize().Contains("; retained"),
            "NVIDIA extras preserve display choices and comments");
        var plan = LauncherPortProfiles.ApplyToLaunchPlan(profile, new LaunchPlan { Args = ["run", "game.exe"] },
            new Dictionary<string, string> { ["console"] = console }, root, root, root, applySidecars: false);
        check(plan.Args.Count(a => a == "--console") == 1
            && plan.Args[plan.Args.IndexOf("--console") + 1] == "series-x"
            && !plan.Args.Contains("ps5-pro"), "PS5 Pro never reaches the CLI");
        disk.Set("untested", "water_quality", "low");
        disk.SaveAtomic(path);
        check(VodkaConsolePreset.DisplayValue(console, disk) == "ps5-pro"
            && VodkaConsolePreset.DisplayValue("series-s", disk) == "series-s", "customized Pro detection");
        check(Select("series-x") && ini!.GetSection("untested").Count == 1
            && ini.Get("untested", "water_quality") == "low" && ini.Get("picture", "reflex") == "on"
            && ini.Get("picture", "ray_reconstruction") is null, "exit preserves F10 edits and restores Reflex for DLSS");
        check(Select("ps5-pro", false) && ini!.Get("picture", "ray_reconstruction") is null
            && ini.Get("picture", "reflex") is null && Select("series-s", false)
            && console == "series-s" && ini.GetSection("untested").Count == 0,
            "non-NVIDIA hardware and reset to Series S");
    }
}
