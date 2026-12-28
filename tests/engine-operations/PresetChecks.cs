using LauncherVI.Engine;
using LauncherVI.Mcp;

internal static class PresetChecks
{
    private static void CheckPages(Action<bool, string> check)
    {
        var rows = Enumerable.Range(0, 74).Select(i => new PresetChange($"key{i}",
            i < 21 ? "graphics" : "controls", $"Option {i}", "old", "new", true, true)).ToArray();
        var model = new PresetSelection(rows, _ => true, 8);
        check(model.PageCount == 10 && !model.Move(-1) && model.Selected.Count == 74, "initial page and total");
        model.Selected.Remove("key0");
        check(model.Move(1) && model.GroupState("graphics") == null && model.Visible.First().Key == "key8",
            "one excluded checkbox is reflected on another page of its group");
        model.SetGroup("graphics", false);
        check(model.Selected.Count == 53 && model.GroupState("controls") == true &&
            model.GroupState("graphics") == false, "group clear spans all pages and only its own rows");
        model.SetGroup("graphics", true);
        model.Selected.Remove("key9");
        check(model.Move(-1) && model.Move(1) && !model.Selected.Contains("key9") && model.Selected.Count == 73,
            "round trip preserves choices across pages");
        check(model.Resize(3) && model.Visible.Any(c => c.Key == "key8") && !model.Selected.Contains("key9"),
            "resize retains first visible row and selections");
        model.Move(-model.PageCount);
        var visited = new List<string>();
        do { visited.AddRange(model.Visible.Select(c => c.Key)); } while (model.Move(1));
        check(visited.SequenceEqual(rows.Select(r => r.Key)) && model.Visible.Count() == 2 && !model.Move(1),
            "all 74 rows appear in order once, last page is bounded");
        var restored = new PresetSelection(rows.Skip(8), c => model.Selected.Contains(c.Key), 6);
        check(!restored.Selected.Contains("key9") && restored.Selected.Count == 65 &&
            restored.GroupState("graphics") == null, "rebuilding after a mode change respects explicit exclusions");
        var empty = new PresetSelection([], _ => true, 4);
        check(!empty.Move(1) && empty.Selected.Count == 0 && !empty.Visible.Any(), "no eligible rows");
    }

    internal static void Run(Action<bool, string> check)
    {
        CheckPages(check);
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException) { return true; }
        }
        const string repo = "skuza-oss/vodka";
        var settings = LauncherRuntime.Settings;
        settings.Ui.SelectedRepo = repo;
        settings.Ui.SelectedVersion = "v0.8.0";
        LauncherRuntime.RepositoryCatalog = new RepositoryCatalog
        {
            Repositories = [new RepositoryRecord { Repo = repo, Versions = [
                new RepositoryVersion { Name = "v0.8.0", LaunchProfileJson = "\"vodka-08\"" },
                new RepositoryVersion { Name = "v0.9.0", LaunchProfileJson = "\"vodka-08\"" }
            ] }]
        };

        var profile = LauncherPortProfiles.FindById("vodka-08")!;
        string ini = LauncherPortIniStore.ResolveSettingsIniPath(profile);
        string keys = LauncherPortIniStore.ResolveControlsIniPath(profile);
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        File.WriteAllText(ini, "[picture]\r\nhdr = off ; keep\r\nunknown = private\r\n");
        File.WriteAllText(keys, "Headlights = J\r\nSensitivity = 0.27\r\n# keep this\r\n");
        settings.SetPortProfileValue(repo, "mfgUnlocker", @"D:\private.dll");
        settings.SetPortProfileValue(repo, "resolution", @"D:\not-a-resolution");
        var capture = LauncherPresets.Capture()!;
        check(capture.EndpointId == "vodka-08" && capture.Settings.Count > 100, "resolves selected build and profile");
        check(capture.Settings["hdr"] == "off" && capture.Settings["bind.Headlights"] == "J"
            && capture.Settings["Sensitivity"] == "0.27", "captures effective INI + bindings");
        check(!capture.Settings.ContainsKey("resolution") && !capture.Settings.ContainsKey("mfgUnlocker")
            && !capture.Settings.ContainsKey("unknown") && !capture.Settings.ContainsKey("useMfgUnlocker"), "no private values");

        var source = capture with { Settings = new()
        {
            ["hdr"] = "on", ["bind.Headlights"] = "Y, Mouse3", ["vsync"] = "true", ["Sensitivity"] = "1.0"
        } };
        var plan = LauncherPresets.Preview(source, "en");
        check(plan.Shared && plan.Compatibility == "exact" && plan.Changes.All(c => c.Supported && c.Changed),
            "preview flags shared file, supported differences");
        check(LauncherPresets.Compatibility(source with { RepositoryId = "other/vodka" }, capture) == "incompatible",
            "repository identity is authoritative");
        var hostile = source with { Settings = new()
        {
            ["hdr"] = "on", ["bind.Headlights"] = "execute", ["Sensitivity"] = "NaN", ["vsync"] = "yes",
            ["mfgUnlocker"] = "evil", ["streamBudget"] = "9999999", ["extraArgs"] = "-x"
        } };
        var portable = LauncherPresets.CapturePortablePreset();
        check(portable is not null && LauncherPresets.IsPortablePreset(portable), "portable capture");
        check(portable!.Settings.Count > 100 && portable.Settings["hdr"] == "off" &&
            !portable.Settings.ContainsKey("resolution") && !portable.Settings.ContainsKey("mfgUnlocker"), "portable ignores private data");
        check(!LauncherPresets.IsPortablePreset(hostile), "portable rejects injection");
        check(!LauncherPresets.IsPortablePreset(source with { Settings = new() { ["hdr"] = "arbitrary" } }), "portable rejects invalid selection");
        check(!LauncherPresets.IsPortablePreset(source with { Settings = new() { ["extraArgs"] = "--command" } }), "portable rejects launch commands");
        check(!LauncherPresets.IsPortablePreset(source with { Settings = new() { ["Sensitivity"] = "NaN" } }), "portable rejects invalid numbers");
        var partial = LauncherPresets.Preview(hostile, "ja");
        check(partial.Compatibility == "partial" && partial.Changes.Count(c => c.Supported) == 1,
            "invalid enum, number, binding and arbitrary command skipped");
        check(Rejected(() => LauncherPresets.Apply(partial, ["hdr", "extraArgs"])) && LauncherPresets.ListLocal().Count == 0,
            "forged selection rejected before mutation");
        check(Rejected(() => LauncherPresets.Preview(source with { Settings = new() { ["hdr"] = "on\nfoo=1" } }, "en")),
            "line injection rejected");
        check(Rejected(() => LauncherPresets.Preview(source with { SchemaVersion = 2 }, "en")), "schema gate");
        McpToolHelpers.Running = true;
        check(Rejected(() => LauncherPresets.Apply(plan, ["hdr"])), "running game prevents mutation");
        McpToolHelpers.Running = false;
        using (LauncherRuntime.PortOperation.TryEnter())
            check(Rejected(() => LauncherPresets.Apply(plan, ["hdr"])), "busy installation prevents mutation");
        source.Settings["bind.Headlights"] = "X";
        check(Rejected(() => LauncherPresets.Apply(plan, ["hdr"])), "changed source invalidates prior preview");
        source.Settings["bind.Headlights"] = "Y, Mouse3";
        File.AppendAllText(ini, "; changed by the game\r\n");
        check(Rejected(() => LauncherPresets.Apply(plan, ["hdr"])), "external INI change invalidates preview");
        plan = LauncherPresets.Preview(source, "zh-CN");
        settings.Ui.SelectedVersion = "v0.9.0";
        var newer = LauncherPresets.Capture()!;
        check(newer.EndpointId == "vodka-09" && LauncherPresets.Compatibility(source, newer) == "partial"
            && LauncherPresets.Preview(source, "en").Changes.Single(c => !c.Supported).Key == "bind.Headlights",
            "skip a legacy multi-key list for a single-key 0.9 action");
        var bindings = source with { Settings = new() { ["bind.Headlights"] = "", ["bind.Focus"] = "J, Mouse3" } };
        check(LauncherPresets.Compatibility(bindings, newer) == "compatible",
            "retain explicit unbinding and both editable slots across profiles");
        bindings.Settings["bind.Focus"] = "J, Mouse3, K";
        bindings.Settings["bind.A"] = "";
        check(LauncherPresets.Preview(bindings, "en").Changes.Single(c => c.Supported).Key == "bind.Headlights",
            "skip three-key lists and empty required bindings without truncating");
        check(LauncherPresets.Compatibility(source with { Settings = new() { ["streamBudget"] = "256", ["hdr"] = "on" } },
            newer) == "partial", "target-specific budget minimum is enforced");
        check(Rejected(() => LauncherPresets.Apply(plan, ["hdr"])), "switching builds invalidates a preview");
        settings.Ui.SelectedVersion = "v0.8.0";
        LauncherPresets.SaveLocal("Daily", capture);
        var local = LauncherPresets.ListLocal().Single();
        check(!local.IsBackup && local.Name == "Daily" && local.Data.Settings.Count == capture.Settings.Count,
            "named snapshot survives round trip");
        settings.Ui.LogMode = true;
        LauncherPresets.Apply(plan, ["hdr", "bind.Headlights", "vsync"]);
        check(LauncherSettingsStore.SavedProfile?.Ui.LogMode == false && settings.Ui.LogMode,
            "preset commit leaves unrelated local edits untouched");
        var changed = LauncherPresets.Capture()!;
        check(changed.Settings["hdr"] == "on" && changed.Settings["bind.Headlights"] == "Y, Mouse3"
            && changed.Settings["vsync"] == "true" && changed.Settings["Sensitivity"] == "0.27", "only chosen settings applied");
        check(File.ReadAllText(ini).Contains("unknown = private") && File.ReadAllText(keys).Contains("# keep this"),
            "unrelated data survives");
        var backup = LauncherPresets.ListLocal().Single(x => x.IsBackup);
        check(backup.Data.Settings.Count == 3 && backup.Data.Settings["hdr"] == "off", "automatic backup before apply");
        LauncherPresets.Apply(LauncherPresets.Preview(backup.Data, "zh-Hant"), backup.Data.Settings.Keys);
        check(capture.Settings.SequenceEqual(LauncherPresets.Capture()!.Settings), "restore recovers exact effective values");

        var originalIni = File.ReadAllBytes(ini);
        var originalKeys = File.ReadAllBytes(keys);
        LauncherSettingsStore.FailSave = true;
        check(Rejected(() => LauncherPresets.Apply(LauncherPresets.Preview(source, "en"), source.Settings.Keys))
            && originalIni.SequenceEqual(File.ReadAllBytes(ini)) && originalKeys.SequenceEqual(File.ReadAllBytes(keys))
            && capture.Settings.SequenceEqual(LauncherPresets.Capture()!.Settings),
            "settings save failure rolls back both files and in-memory options");
        LauncherSettingsStore.BeforeProfileSave = () => File.WriteAllText(ini, "; changed externally");
        bool conflict = false;
        try { LauncherPresets.Apply(LauncherPresets.Preview(source, "en"), source.Settings.Keys); }
        catch (AggregateException) { conflict = true; }
        finally { LauncherSettingsStore.BeforeProfileSave = null; }
        check(conflict && File.ReadAllText(ini) == "; changed externally" && originalKeys.SequenceEqual(File.ReadAllBytes(keys)),
            "rollback keeps an external edit while restoring the other file");
        File.WriteAllBytes(ini, originalIni);
        LauncherSettingsStore.FailSave = false;
        LauncherPresets.DeleteLocal(local.Id);
        check(LauncherPresets.ListLocal().All(x => x.IsBackup) && Rejected(() => LauncherPresets.DeleteLocal("../settings")),
            "remove by local ID only");
        var nextPlan = LauncherPresets.Preview(source, "en");
        File.WriteAllText(LauncherPaths.SettingsFile, "{}");
        check(Rejected(() => LauncherPresets.Apply(nextPlan, ["vsync"])), "changed launcher settings invalidate preview");
        File.WriteAllText(Path.Combine(LauncherPaths.DataDir, "workshop-presets", $"{Guid.NewGuid():N}.json"), "{");
        check(LauncherPresets.ListLocal().Any(x => x.IsBackup), "corrupt local entry does not hide backups");

        // Pin metadata stays on this installation. The transfer schema remains option keys and values only.
        var upscale = profile.AllOptions().Single(o => o.Key == "upscaler");
        var reflex = profile.AllOptions().Single(o => o.Key == "reflex");
        void Pin(PortProfileOption option, string? value) =>
            GameSettingPins.SetPin(settings.SetPortProfileValue, repo, profile, option, value);
        string? Pinned(PortProfileOption option) => GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo));
        string? Shared(string key) => PortIniDocument.Load(ini).Get("picture", key);
        PresetData Graphics(string value) => capture with { Settings = new() { ["upscaler"] = value } };
        File.WriteAllText(ini, "[picture]\r\nupscaler = fsr\r\nreflex = off\r\nhdr = off\r\nunknown = keep\r\n");
        Pin(upscale, "dlss");
        Pin(reflex, "boost");
        var pinnedSnapshot = LauncherPresets.Capture()!;
        check(pinnedSnapshot.Settings["upscaler"] == "dlss" && pinnedSnapshot.Settings["reflex"] == "boost" &&
            !pinnedSnapshot.Settings.Keys.Any(k => k.StartsWith("gamePin.") || k.StartsWith("LARP_")),
            "export includes effective values but never local pin metadata");
        var injected = LauncherPresets.Preview(capture with { Settings = new() {
            ["gamePin.upscaler"] = "fsr", ["LARP_UPSCALER"] = "dlss" } }, "en");
        check(injected.Changes.All(c => !c.Supported) &&
            Rejected(() => LauncherPresets.Apply(injected, injected.Source.Settings.Keys, true)),
            "downloaded presets cannot choose pin metadata or environment keys");
        var samePin = LauncherPresets.Preview(Graphics("dlss"), "en");
        check(samePin.Changes.Single() is { Pinned: true, CanPin: true, Changed: true, ChangedWhenPinned: false },
            "same effective value can still be applied to the shared game file");
        LauncherPresets.Apply(samePin, ["upscaler"]);
        check(Shared("upscaler") == "dlss" && Pinned(upscale) is null && Pinned(reflex) == "boost" &&
            Shared("reflex") == "off" && Shared("unknown") == "keep",
            "default apply clears only the selected pin and preserves unrelated preferences");
        var sameShared = LauncherPresets.Preview(Graphics("dlss"), "zh-Hant");
        check(sameShared.Changes.Single() is { Pinned: false, Changed: false, ChangedWhenPinned: true },
            "explicit pin is available for an otherwise identical value");
        Pin(upscale, "dlss");
        check(Rejected(() => LauncherPresets.Apply(sameShared, ["upscaler"], true)),
            "pin-only state changes invalidate preview even if effective values match");
        Pin(upscale, null);
        var beforePin = File.ReadAllBytes(ini);
        LauncherPresets.Apply(LauncherPresets.Preview(Graphics("fsr"), "ja"), ["upscaler"], true);
        check(beforePin.SequenceEqual(File.ReadAllBytes(ini)) && Pinned(upscale) == "fsr" &&
            LauncherPresets.Capture()!.Settings["upscaler"] == "fsr", "explicit pin leaves the shared file untouched");
        var mixed = capture with { Settings = new() { ["upscaler"] = "xess", ["hdr"] = "on" } };
        LauncherSettingsStore.FailSave = true;
        check(Rejected(() => LauncherPresets.Apply(LauncherPresets.Preview(mixed, "en"), mixed.Settings.Keys, true))
            && Pinned(upscale) == "fsr" && beforePin.SequenceEqual(File.ReadAllBytes(ini)),
            "failed pin persistence rolls back both the previous pin and shared file");
        check(Rejected(() => LauncherPresets.Apply(LauncherPresets.Preview(mixed, "en"), mixed.Settings.Keys))
            && Pinned(upscale) == "fsr" && beforePin.SequenceEqual(File.ReadAllBytes(ini)),
            "failed unpin persistence restores previous pin and shared file");
        LauncherSettingsStore.FailSave = false;
        LauncherPresets.Apply(LauncherPresets.Preview(mixed, "en"), mixed.Settings.Keys, true);
        check(Pinned(upscale) == "xess" && Shared("upscaler") == "dlss" && Shared("hdr") == "on",
            "mixed apply pins supported fields and writes ordinary fields normally");
        LauncherPresets.Apply(LauncherPresets.Preview(Graphics("default"), "en"), ["upscaler"], true);
        check(Pinned(upscale) is null && Shared("upscaler") is null && Pinned(reflex) == "boost",
            "engine defaults cannot be force-pinned");
        int space = 256 - settings.PortProfileValuesFor(repo).Count;
        for (int i = 0; i < space; i++) settings.SetPortProfileValue(repo, $"other{i}", "on");
        check(Rejected(() => LauncherPresets.Apply(LauncherPresets.Preview(Graphics("fsr"), "en"), ["upscaler"], true))
            && Pinned(upscale) is null, "reject profile overflow before publishing");
        for (int i = 0; i < space; i++) settings.SetPortProfileValue(repo, $"other{i}", null);

        settings.Ui.SelectedRepo = "test/builds";
        settings.Ui.SelectedVersion = "build-b";
        LauncherRuntime.RepositoryCatalog = new RepositoryCatalog
        {
            Repositories = [new RepositoryRecord { Repo = "test/builds", Versions = [
                new RepositoryVersion { Name = "build-a", LaunchProfileJson = "\"vodka-08\"" },
                new RepositoryVersion { Name = "build-b", LaunchProfileJson = "\"larp-d\"" },
                new RepositoryVersion { Name = "classic", LaunchProfileJson = "false" }
            ] }]
        };
        var alternate = new PresetData(1, "test/builds", "build-a", "vodka-08", new()
        {
            ["resolution"] = "1280x720", ["vsync"] = "false", ["hdr"] = "on"
        });
        var migrated = LauncherPresets.Preview(alternate, "en");
        check(migrated.Compatibility == "partial" && migrated.Changes.Single(c => c.Supported).Key == "resolution",
            "same repo different declared profiles: reject changed option type or section");
        LauncherPresets.Apply(migrated, ["resolution"]);
        check(LauncherPresets.Capture()!.Settings["resolution"] == "1280x720", "compatible field writes to the target repository");
        check(LauncherPresets.Compatibility(alternate with { EndpointId = "vodka" }, LauncherPresets.Capture()!) == "incompatible",
            "unrecognised endpoint does not inherit the source build's compatibility");
        settings.Ui.SelectedVersion = "classic";
        check(LauncherPresets.Capture() is null, "explicit launchProfile false respected");
        settings.Ui.SelectedRepo = "local";
        check(LauncherPresets.Capture() is null, "classic/local ports remain untouched");
    }
}
