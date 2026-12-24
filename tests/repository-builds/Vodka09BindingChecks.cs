using LauncherVI.Engine;

internal static class Vodka09BindingChecks
{
    internal static void Run(PortLaunchProfile profile, Action<bool, string> check)
    {
        var source = LauncherPortProfiles.FindById("vodka-08")!.KeybindSchema!;
        var schema = profile.KeybindSchema!;
        var actions = schema.Groups.SelectMany(g => g.Actions).ToDictionary(a => a.Key);
        var options = schema.Settings.ToDictionary(o => o.Key);
        check(profile.Id == "vodka-09" && schema.DualSlot && !source.DualSlot
            && !source.Groups.SelectMany(g => g.Actions).Any(a => a.Key == "Horn")
            && source.Settings.All(o => o.Key != "AutoPadLayout"), "0.9 bindings do not mutate 0.8");
        var again = Vodka09Bindings.Extend(schema)!;
        check(again.Groups.Sum(g => g.Actions.Count) == actions.Count
            && again.Settings.Count == options.Count && Vodka09Bindings.Extend(null) is null,
            "0.9 bindings are idempotent");
        string[] locales = ["zh-CN", "zh-Hant", "en", "ja"];
        foreach (var key in new[] { "AircraftBumperYaw", "AircraftTenkeyless", "AutoPadLayout" })
        {
            var o = options[key];
            check(o.Target == "controls-ini" && o.Kind == "toggle" && o.TargetKey == key
                && o.DefaultValue == (key == "AutoPadLayout" ? "1" : "0")
                && locales.All(l => o.Labels.ContainsKey(l) && o.Descriptions.ContainsKey(l)), key + " toggle");
        }
        var expected = new Dictionary<string, string>
        {
            ["Horn"] = "N", ["AircraftRollLeft"] = "", ["AircraftRollRight"] = "", ["AircraftFire"] = "",
            ["AircraftPitchForward"] = "Shift", ["AircraftPitchBack"] = "Ctrl", ["AircraftGear"] = "G",
        };
        check(expected.All(kv => actions[kv.Key].DefaultBinding == kv.Value && actions[kv.Key].WriteNoneWhenEmpty
            && locales.All(l => actions[kv.Key].Labels.ContainsKey(l) && actions[kv.Key].Descriptions.ContainsKey(l))),
            "0.9 aircraft and vehicle defaults and translations");
        check(actions.Values.Count(a => Vodka09Bindings.SingleKey(a.Key)) == 12
            && Vodka09Bindings.SingleKey("AircraftGear") && Vodka09Bindings.SingleKey("AircraftFire")
            && !Vodka09Bindings.SingleKey("AircraftRollLeft") && !Vodka09Bindings.SingleKey("AircraftPitchBack")
            && actions["Focus"].DefaultBinding == "CapsLock" && actions["Focus"].DefaultSecondary == "Mouse4"
            && actions["A"].DefaultSecondary == "Enter", "single-key actions and split secondary defaults");
        var ini = LauncherControlsIni.Parse("", writeNoneKeys: actions.Values.Where(a => a.WriteNoneWhenEmpty).Select(a => a.Key));
        var forward = actions["AircraftPitchForward"];
        var back = actions["AircraftPitchBack"];
        check(Vodka09Bindings.WritePitch(ini, forward, "Num8, P") && ini.GetBinding(back.Key) == "Ctrl"
            && ini.GetBinding(forward.Key) == "Num8, P", "first pitch edit preserves the stock peer");
        check(Vodka09Bindings.WritePitch(ini, back, "") && ini.GetSetting(back.Key) == "none"
            && ini.GetBinding(forward.Key) == "Num8, P", "clearing pitch writes explicit none");
        check(Vodka09Bindings.WritePitch(ini, back, back.DefaultBinding) && ini.GetBinding(back.Key) == "Ctrl"
            && ini.GetBinding(forward.Key) == "Num8, P", "resetting pitch leaves a custom peer untouched");
        var partial = LauncherControlsIni.Parse("AircraftPitchForward = Num8\n");
        check(Vodka09Bindings.MissingPitchIsUnbound(partial, back.Key)
            && Vodka09Bindings.WritePitch(partial, forward, "Up") && partial.GetSetting(back.Key) is null,
            "a partial pitch mapping does not re-enable the absent peer");

        var doc = LauncherControlsIni.Parse("; keep\nCamera = 75\n", writeNoneKeys:
            actions.Values.Where(a => a.WriteNoneWhenEmpty).Select(a => a.Key));
        var edits = new KeybindAssignments(profile, doc);
        var up = new KeybindAssignments.Slot(actions["MoveUp"]);
        var down = new KeybindAssignments.Slot(actions["MoveDown"]);
        var movement = schema.Groups.First(g => g.Actions.Contains(up.Action));
        check(edits.Conflicts(movement, up, "s").SequenceEqual([down]) && !edits.IsModified(up.Action)
            && !edits.Conflicts(movement, up, "W").Any(), "checking a conflict is case-insensitive and does not write");
        edits.Assign(up, "S", down);
        check(edits.Value(up) == "S" && edits.Value(down) == "W" && edits.IsModified(down.Action)
            && doc.Serialize().Contains("; keep") && doc.GetSetting("Camera") == "75", "swap both directions without touching settings");
        edits.Assign(down, "S", up);
        check(!edits.IsModified(up.Action) && doc.GetSetting(up.Action.Key) == null
            && doc.GetSetting(down.Action.Key) == null, "swapping back elides both defaults");
        edits.Assign(new(up.Action, true), "Mouse5");
        check(edits.Read(up.Action) == ("W", "Mouse5") && !edits.HasSecondary(actions["Headlights"]),
            "custom secondary and single-key actions");
        edits.Assign(up, "Mouse5", new(up.Action, true));
        check(edits.Read(up.Action) == ("Mouse5", "W"), "swap primary and secondary on one action");
        edits.Assign(new(up.Action, true), "");
        check(edits.Read(up.Action) == ("Mouse5", ""), "clear secondary without clearing primary");
        edits.Assign(new(forward), "Num8");
        check(edits.Read(back).Primary == "Ctrl", "shared editor preserves the aircraft pitch peer");
        edits.ResetAll();
        check(edits.Value(up) == "W" && !edits.IsModified(forward) && doc.GetSetting("Camera") == "75",
            "reset all affects only keyboard bindings");
    }
}
