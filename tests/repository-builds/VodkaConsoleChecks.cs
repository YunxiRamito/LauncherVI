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
        var session = new VodkaConsolePreset();
        bool Select(string value, bool nvidia = true) => session.TrySave(profile, path, console, value,
            nvidia, key => { console = key; return true; }, ref ini, out _);

        check(!session.TrySave(profile, path, console, "ps5-pro", true, _ => false, ref ini, out _)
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

        var next = LauncherPortProfiles.FindById("vodka-09")!;
        var console09 = next.FindOption("console")!;
        check(VodkaConsolePreset.Supports(repo, next, console09)
            && VodkaConsolePreset.Choices(console09).Count(c => c.Value == "ps5-pro") == 1
            && !VodkaConsolePreset.Supports("fork/vodka", next, console09),
            "0.9 exposes a single Pro choice only on the original repository");
        string path09 = LauncherPortIniStore.ResolveSettingsIniPath(next, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path09)!);
        const string before = "[picture]\nray_reconstruction = on\nreflex = off\n"
            + "[untested]\nbvh_quality = high\ntexture_streaming_quality = high\n";
        bool Select09(string id) => session.TrySave(next, path09, console, id, true,
            key => { console = key; return true; }, ref ini, out _);
        foreach (string xbox in new[] { "series-x", "series-s" })
        {
            File.WriteAllText(path09, before);
            check(Select09("ps5-pro") && console == "series-x" && ini!.GetSection("untested").Count == 47
                && ini.Get("untested", "texture_streaming_quality") == "medium",
                "0.9 applies Pro before returning to " + xbox);
            ini!.Set("untested", "water_quality", "low");
            ini.SaveAtomic(path09);
            string pro = File.ReadAllText(path09);
            check(!session.TrySave(next, path09, console, "series-s", true, _ => false, ref ini, out _)
                && File.ReadAllText(path09) == pro, "failed exit retains the Pro snapshot");
            check(Select09(xbox) && console == xbox && ini!.Get("picture", "ray_reconstruction") == "on"
                && ini.Get("picture", "reflex") == "off" && ini.Get("untested", "bvh_quality") == "high"
                && ini.Get("untested", "texture_streaming_quality") == "high"
                && ini.Get("untested", "water_quality") == "low" && ini.Get("untested", "map_msaa") is null,
                "0.9 restores previous overrides and preserves in-game changes on " + xbox);
            File.WriteAllText(path09, pro);
            console = "series-x";
            check(Select09(xbox) && ini!.Get("untested", "bvh_quality") is null,
                "0.9 restores the snapshot only once");
        }

        File.WriteAllText(path09, before);
        check(Select09("ps5-pro"), "0.9 enters Pro for path isolation check");
        string other = Path.Combine(root, "other.ini");
        File.Copy(path09, other);
        check(session.TrySave(next, other, console, "series-x", true, _ => true, ref ini, out _)
            && ini!.Get("untested", "bvh_quality") is null, "0.9 snapshot never crosses data directories");
        check(session.TrySave(profile, path09, console, "series-x", true, _ => true, ref ini, out _)
            && ini!.Get("untested", "bvh_quality") is null, "0.8 never restores a 0.9 snapshot");
    }
}
