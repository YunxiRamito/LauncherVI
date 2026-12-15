using LauncherVI;
using LauncherVI.Engine;

internal static class FlyoutIniChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var profile = new PortLaunchProfile
        {
            Storage = new PortProfileStorage
            {
                SettingsIni = new() { BaseDir = "installDir", RelativePath = "settings.ini", Delimiter = "=" },
                ControlsIni = new() { BaseDir = "installDir", RelativePath = "controls.ini",
                    FallbackPaths = ["bindings.ini"], ElideDefault = false },
            },
        };
        var picture = new PortProfileOption { Key = "warp", TargetKey = "frame_warp", Target = "ini",
            Section = "picture", Kind = "toggle", DefaultValue = "false" };
        var input = new PortProfileOption { Key = "input", TargetKey = "enable", Target = "controls-ini",
            Section = "input", Kind = "toggle", DefaultValue = "0" };
        string folder = Path.Combine(root, "flyout");
        Directory.CreateDirectory(folder);
        string settingsPath = Path.Combine(folder, "settings.ini");
        string bindingsPath = Path.Combine(folder, "bindings.ini");
        File.WriteAllText(settingsPath, "[picture]\nframe_warp=true\n");
        File.WriteAllText(bindingsPath, "[input]\nenable = 1\n[keys]\njump = Space\n");
        PortIniDocument? settings = LauncherPortIniStore.LoadSettings(profile, installDir: folder);
        ControlsIniDocument? controls = LauncherControlsIni.Load(profile, installDir: folder);
        string Value(PortProfileOption opt) => LauncherPortProfiles.ResolveEffectiveValue(profile, opt, null, settings, controls);
        string error = "";
        bool Save(PortProfileOption opt, string value) =>
            FlyoutIniEdit.TrySave(profile, opt, value, folder, ref settings, ref controls, out error);

        foreach (var (option, file, expected) in new[] { (picture, settingsPath, "true"), (input, bindingsPath, "1") })
        {
            string before = File.ReadAllText(file);
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                check(!Save(option, option.DefaultValue) && error.Length > 0 && Value(option) == expected,
                    option.Target + " read error does not create a blank replacement");
            if (OperatingSystem.IsWindows())
            {
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    check(!Save(option, option.DefaultValue) && error.Length > 0 && Value(option) == expected,
                        option.Target + " failed atomic replacement restores the previous effective value");
                check(File.ReadAllText(file) == before, option.Target + " failed reset did not modify disk");
            }
            File.AppendAllText(file, "; external change\n");
            var other = new PortProfileOption { Target = option.Target, Section = option.Section, Key = "extra" };
            check(Save(other, "42") && Value(other) == "42" && Value(option) == expected &&
                File.ReadAllText(file).Contains("; external change"), option.Target + " no stale edits on subsequent save");
            check(Save(option, option.DefaultValue) && error.Length == 0 && Value(option) == option.DefaultValue,
                option.Target + " retry succeeds once the file is available");
        }
        check(settings!.Get("picture", "frame_warp") is null && File.ReadAllText(settingsPath).Contains("extra=42"),
            "settings default elided and profile delimiter retained");
        check(controls!.GetSetting("enable", "input") == "0" && controls.GetSetting("jump", "keys") == "Space" &&
            !File.Exists(Path.Combine(folder, "controls.ini")), "control reset retained explicitly in existing fallback file");
        check(!Directory.EnumerateFiles(folder, "*.tmp").Any(), "no temporary files remain");
    }
}
