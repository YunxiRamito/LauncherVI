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
    }
}
