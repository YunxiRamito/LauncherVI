using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using static LauncherVI.Ai.AiDeepSettings;

internal static class DeepSettingsChecks
{
    internal static void Run(Action<bool, string> check)
    {
        using var reader = new StreamReader(typeof(DeepSettingsChecks).Assembly.GetManifestResourceStream("AiV2ContextChecks.Profiles")!);
        var catalog = LauncherPortProfiles.ParseCatalog(reader.ReadToEnd()).ToDictionary(p => p.Id);
        var tools = new JsonArray();
        Advertise(tools);
        check(tools.Single()!["name"]!.ToString() == "configure_game_option", "Tool schema");
        foreach (string invalid in new[] { """{"kind":"keybind","value":"Z"}""",
            """{"kind":"graphics","key":"hdr","value":true}""", """{"kind":"fps_display","slot":"primary"}""",
            """{"kind":"graphics","key":"hdr","path":"local"}""", """{"kind":"keybind","key":"Jump","value":"K\nA"}""" })
            check(Parse(JsonNode.Parse(invalid)!.AsObject()) == null, "Reject invalid input " + invalid);
        var stored = new Dictionary<string, string>();
        Result GraphicsFor(string id, Request request, PortIniDocument? ini = null)
        {
            var profile = catalog[id];
            return Graphics(request, profile, Options(profile, request), stored, ini, "en");
        }
        foreach ((string id, string key) in new[] { ("vodka", "perfOverlay"), ("mandy", "fpsLine"), ("larp-upstream", "extra_perf_overlay") })
        {
            var request = new Request("fps_display", "", "on", false);
            var change = GraphicsFor(id, request).Pending;
            check(change?.Key == key && change.After == (id == "larp-upstream" ? "1" : "true"), "Real overlay " + id);
            stored[key] = change!.After;
            check(GraphicsFor(id, request).Pending == null, "Avoid repeated writes " + id);
            check(GraphicsFor(id, request with { Value = "off" }).Pending?.Remove == true, "Restore defaults " + id);
        }
        foreach (string id in new[] { "revictory", "vida", "larp-d" })
            check(GraphicsFor(id, new("fps_display", "", "on", false)).Error == "no_fps_display", "No fake overlay " + id);
        foreach (var id in catalog.Keys)
        {
            check(GraphicsFor(id, new("graphics", "", null, false)).Data != null, "Discovery " + id);
            check(GraphicsFor(id, new("graphics", "skipIntro", "on", false)).Error != null, "Reject non-graphics " + id);
        }
        check(GraphicsFor("wingvin", new("graphics", "display.upscaler", "fsr4", false)).Pending is
            { Before: "inherit", After: "fsr4" }, "WingVIn graphics use the audited --set template");
        stored["display.upscaler"] = "fsr4";
        check(GraphicsFor("wingvin", new("graphics", "display.upscaler", "inherit", false)).Pending?.Remove == true,
            "WingVIn graphics reset restores the portable profile");
        stored.Remove("display.upscaler");
        check(GraphicsFor("wingvin", new("graphics", "profile", "Player", false)).Error == "unsupported_option" &&
            GraphicsFor("wingvin", new("graphics", "run.precompile", "off", false)).Error == "unsupported_option",
            "WingVIn graphics cannot select a save profile or change launch policy");
        check(GraphicsFor("mandy", new("fps_display", "fpsCap", "30", false)).Error != null, "FPS cap is not a display");
        check(GraphicsFor("vodka", new("graphics", "resolution", "9x9", false)).Error == "invalid_choice", "Profile choices only");
        check(GraphicsFor("vodka", new("graphics", "resolution", "1920x1080", false)).Pending?.After == "1920x1080", "Resolution preset");
        var graphic = GraphicsFor("vodka", new("graphics", "hdr", "on", false), PortIniDocument.Parse("[picture]\nhdr = off"));
        check(graphic.Pending is { Section: "picture", Before: "off", After: "on" }, "Actual INI target");
        var profile = catalog["vodka"];
        Result Key(string value, string ini = "", string key = "Headlights") =>
            Binding(new("keybind", key, value, false), profile, PortIniDocument.Parse(ini), "zh-CN");
        check(Key("F11", "Headlights = H, Mouse5", "车灯").Pending?.After == "F11, Mouse5", "Retain alternate binding");
        check(Key("W").Error == "binding_conflict", "Detect declared default in another action");
        foreach (string other in new[] { "F11", "X, F11", "0x7A" })
            check(Key("F11", "Another = " + other).Error == "binding_conflict", "Conflict including file alias " + other);
        check(Key("LShift", "Another = Shift").Error == "binding_conflict", "Generic modifiers overlap side-specific ones");
        check(Key("Mouse4", "Another = XButton1").Error == "binding_conflict", "Mouse alias");
        check(Key("F11", "Headlights = H, F11").Error == "binding_conflict", "Do not overwrite sibling slot");
        check(Key("Q, E").Error == "invalid_binding" && Key("none").Error == "invalid_binding", "No compound key or accidental clear");
        check(Key("F11", key: "Head").Error != null, "Exact action required");
        var dual = new PortLaunchProfile { Storage = profile.Storage, KeybindSchema = new PortKeybindSchema
            { DualSlot = true, Groups = [new() { Actions = [
                new() { Key = "Jump", DefaultBinding = "J", DefaultSecondary = "Mouse4" },
                new() { Key = "Run", DefaultBinding = "R", DefaultSecondary = "K" }
            ] }] } };
        var secondary = new Request("keybind", "Jump", "X", true);
        check(Binding(secondary, dual, new(), "en").Pending?.After == "J, X", "Secondary change preserves primary");
        check(Binding(secondary with { Value = "K" }, dual, new(), "en").Error == "binding_conflict",
            "Check the other action's secondary slot");
        var (ok, json, _) = AiKeyBindings.Project(profile.KeybindSchema!, null, "", "en", "Headlights", 0);
        check(ok && JsonNode.Parse(json)!["bindings"]![0]!["key"]!.ToString() == "Headlights", "Lookup exports the exact action ID");
        var scratch = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new Exception("Run with workspace.ps1");
        var path = AiProfileFile.Resolve(profile, true, scratch, scratch);
        check(AiProfileFile.Resolve(catalog["larp-d"], true, scratch, scratch) == Path.Combine(scratch, "bindings.ini"),
            "Shared bindings use the fixed data location");
        check(AiProfileFile.Resolve(catalog["revictory"], true, scratch, scratch) ==
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "revictory", "bindings.txt"),
            "Only the declared ReVIctory file is eligible; no user files opened");
        check(AiProfileFile.Resolve(profile, false, scratch, scratch) ==
            Path.Combine(scratch, LauncherPortIniStore.DefaultTitleId, "settings.ini"), "Expected game settings file");
        var redirected = new PortLaunchProfile { Id = "vodka", Storage = new PortProfileStorage
            { ControlsIni = new PortIniStorageSpec { BaseDir = "dataDir", RelativePath = "other.ini" } } };
        bool blocked = false;
        try { AiProfileFile.Resolve(redirected, true, scratch, scratch); }
        catch (InvalidDataException) { blocked = true; }
        check(blocked, "Unrecognized profile path denied before access");
        var file = AiProfileFile.Read(path);
        var approved = Key("F11").Pending!;
        check(!file.Apply(approved, () => false) && !File.Exists(path), "Cancellation cannot create a file");
        check(file.Apply(approved, () => true) && AiProfileFile.Read(path).Parse().Get("", "Headlights") == "F11", "Create and verify");
        check(!file.Apply(approved, () => true), "No stale overwrite");
        File.WriteAllText(path, "# keep\nHeadlights = H\nOther = Z\n");
        var updated = AiProfileFile.Read(path);
        check(updated.Apply(approved, () => true) && File.ReadAllText(path) == "# keep\nHeadlights = F11\nOther = Z\n",
            "Atomic edit preserves comments and other bindings");
        File.Delete(path);
        CheckNextLaunch(catalog, scratch, check);
    }

    private static void CheckNextLaunch(IReadOnlyDictionary<string, PortLaunchProfile> catalog,
        string scratch, Action<bool, string> check)
    {
        var dataDir = Directory.CreateDirectory(Path.Combine(scratch, "deep-settings-data")).FullName;
        var installDir = Directory.CreateDirectory(Path.Combine(scratch, "deep-settings-install")).FullName;
        var gameDir = Directory.CreateDirectory(Path.Combine(scratch, "deep-settings-game")).FullName;
        var basePlan = new LaunchPlan { Exe = Path.Combine(installDir, "fixture.exe"), Workdir = installDir };
        IReadOnlyDictionary<string, string> ReadValues(PortLaunchProfile profile) =>
            LauncherSettingsStore.Load(persistMigration: false).PortProfileValuesFor(profile.Id);
        void SaveValue(PortLaunchProfile profile, string key, string? value)
        {
            bool saved = LauncherSettingsStore.TryReplaceSettings(() =>
            {
                var settings = LauncherSettingsStore.Load(persistMigration: false);
                settings.SetPortProfileValue(profile.Id, key, value);
                return LauncherSettingsStore.Save(settings);
            });
            check(saved, profile.Id + " saves " + key);
        }
        LaunchPlan Plan(PortLaunchProfile profile) =>
            LauncherPortProfiles.ApplyToLaunchPlan(profile, basePlan, ReadValues(profile), installDir, dataDir, gameDir,
                applySidecars: false);

        foreach (var (id, env, defaultValue) in new (string, string, string?)[]
        {
            ("vodka", "LARP_PERF_OVERLAY", "0"),
            ("mandy", "LEONIDA_FPS_LINE", null),
            ("larp-upstream", "LARP_PERF_OVERLAY", null)
        })
        {
            var profile = catalog[id];
            var enable = new Request("fps_display", "", "on", false);
            var options = Options(profile, enable);
            var pending = Graphics(enable, profile, options, ReadValues(profile), null, "en").Pending!;
            check(Plan(profile).Env.GetValueOrDefault(env) == defaultValue, id + " preview leaves launch plan unchanged");
            SaveValue(profile, pending.Key, pending.After);
            check(Plan(profile).Env.GetValueOrDefault(env) == "1", id + " enabled display reaches game environment");
            var disable = Graphics(enable with { Value = "off" }, profile, options, ReadValues(profile), null, "en").Pending!;
            SaveValue(profile, disable.Key, disable.Remove ? null : disable.After);
            check(Plan(profile).Env.GetValueOrDefault(env) == defaultValue, id + " disabled display restores launch default");
        }

        var coroq = catalog["coroq"];
        var discover = new Request("graphics", "", null, false);
        check(Options(coroq, discover).Length == 6 && Options(coroq, discover with { Kind = "fps_display" }).Length == 0,
            "Only the six supported Coroq graphics controls are offered");
        check(Options(new PortLaunchProfile { Id = "other", Pages = coroq.Pages }, discover)
            .All(o => !o.TargetKey.StartsWith("COROQ_", StringComparison.Ordinal)),
            "A different profile cannot opt into Coroq variables by copying their names");
        foreach (var (key, target, value, expected) in new[]
        {
            ("frame_rate", "COROQ_FRAME_RATE", "90", "90"),
            ("upscaler", "COROQ_UPSCALER", "dlss", "dlss"),
            ("upscaler_mode", "COROQ_UPSCALER_SCALE", "quality", "quality"),
            ("texture_detail", "COROQ_TEXTURE_DETAIL", "full", "full"),
            ("reflex", "COROQ_REFLEX", "boost", "boost"),
            ("ray_reconstruction", "COROQ_DLSS_RR", "on", "1"),
        })
        {
            var request = discover with { Key = key, Value = value };
            var options = Options(coroq, request);
            var before = Plan(coroq).Env.GetValueOrDefault(target);
            var preview = Graphics(request, coroq, options, ReadValues(coroq), null, "en").Pending;
            check(preview?.Key == key && Plan(coroq).Env.GetValueOrDefault(target) == before,
                "Preview cannot change the Coroq launch environment " + key);
            SaveValue(coroq, key, preview!.After);
            check(Plan(coroq).Env.GetValueOrDefault(target) == expected, "Approved Coroq setting reaches " + target);
            var reset = Graphics(request with { Value = preview.Before }, coroq, options, ReadValues(coroq), null, "en").Pending;
            check(reset?.Remove == true, "Returning to the default removes the override " + key);
            SaveValue(coroq, key, null);
            check(Plan(coroq).Env.GetValueOrDefault(target) == before, "Restored Coroq environment " + key);
        }

        var vodka = catalog["vodka"];
        var resolution = new Request("graphics", "resolution", "1920x1080", false);
        var resolutionChange = Graphics(resolution, vodka, Options(vodka, resolution), ReadValues(vodka), null, "en").Pending!;
        SaveValue(vodka, resolutionChange.Key, resolutionChange.After);
        check(Plan(vodka).Env.GetValueOrDefault("LARP_RESOLUTION") == "1920x1080",
            "Graphics choice reaches the next launch environment");
        var values = ReadValues(vodka);

        string settingsPath = AiProfileFile.Resolve(vodka, false, dataDir, installDir);
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        const string initialSettings = "# keep\n[picture]\nhdr = off\n[untested]\nextra = unchanged\n";
        File.WriteAllText(settingsPath, initialSettings);
        var snapshot = AiProfileFile.Read(settingsPath);
        var hdr = new Request("graphics", "hdr", "on", false);
        var hdrOptions = Options(vodka, hdr);
        var hdrChange = Graphics(hdr, vodka, hdrOptions, values, snapshot.Parse(), "en").Pending!;
        check(!snapshot.Apply(hdrChange, () => false) && File.ReadAllText(settingsPath) == initialSettings,
            "Cancelled graphics change preserves settings.ini");
        File.AppendAllText(settingsPath, "# concurrent edit\n");
        check(!snapshot.Apply(hdrChange, () => true) &&
            File.ReadAllText(settingsPath) == initialSettings + "# concurrent edit\n",
            "Stale graphics confirmation preserves concurrent change");
        check(AiProfileFile.Read(settingsPath).Apply(hdrChange, () => true), "Save approved HDR setting");
        _ = Plan(vodka);
        var settings = LauncherPortIniStore.LoadSettings(vodka, dataDir, installDir);
        check(LauncherPortProfiles.ResolveEffectiveValue(vodka, hdrOptions.Single(), values, settings) == "on" &&
            File.ReadAllText(settingsPath) == initialSettings.Replace("hdr = off", "hdr = on") + "# concurrent edit\n",
            "Next launch reads the updated INI and preserves unrelated configuration");
        var restore = Graphics(hdr with { Value = "default" }, vodka, hdrOptions, values, settings, "en").Pending!;
        check(restore.Remove && AiProfileFile.Read(settingsPath).Apply(restore, () => true) &&
            LauncherPortIniStore.LoadSettings(vodka, dataDir, installDir).Get("picture", "hdr") == null,
            "Restoring HDR default removes only the INI override");

        var larp = catalog["larp-d"];
        string bindingsPath = AiProfileFile.Resolve(larp, true, dataDir, installDir);
        File.WriteAllText(bindingsPath, "MoveUp = W\n");
        var bindings = AiProfileFile.Read(bindingsPath);
        var binding = Binding(new("keybind", "MoveUp", "F11", false), larp, bindings.Parse(), "en").Pending!;
        check(bindings.Apply(binding, () => true), "Save approved Larp-D binding");
        foreach (var profile in new[] { vodka, larp })
        {
            var launch = Plan(profile);
            check(launch.Env.TryGetValue("LARP_MNK_BINDINGS", out var deliveredPath) &&
                deliveredPath == bindingsPath && PortIniDocument.Load(deliveredPath).Get("", "MoveUp") == "F11",
                profile.Id + " launch points to the updated shared bindings file");
        }
        SaveValue(larp, "mnkEnabled", "false");
        check(!Plan(larp).Env.ContainsKey("LARP_MNK_BINDINGS"),
            "Larp-D does not send the shared binding when keyboard mapping is disabled");
    }
}
