using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

internal static class ModBindingChecks
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private static Dictionary<string, JsonElement> Values(ModMenu menu)
    {
        var values = menu.Read();
        foreach (var field in menu.Inputs) values.TryAdd(field.Key, field.Default);
        return values;
    }

    internal static void Run(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "bindings")).FullName;
        using var profiles = JsonDocument.Parse(typeof(ModMenu).Assembly.GetManifestResourceStream("LauncherVI.ModConfigProfiles")!);
        JsonElement Profile(string id)
        {
            string? baseline = id switch
            {
                "community.jf-pc-native-controls" => "1.3.1",
                "community.leonidasub" => "0.2.1",
                _ => null,
            };
            return profiles.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id &&
                (baseline == null || p.GetProperty("version").GetString() == baseline));
        }
        void Put(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        WorkshopInstalledRecord Install(string id, string folder, string anchor)
        {
            var profile = Profile(id);
            var r = new WorkshopInstalledRecord { Kind = "mod", Id = id, Version = profile.GetProperty("version").GetString()!,
                Sha256 = profile.GetProperty("sha256").GetString()!, InstalledPath = Path.Combine(root, folder), Files = [anchor] };
            Put(Path.Combine(r.InstalledPath, anchor), "placeholder");
            return r;
        }
        ModMenu Resolve(params WorkshopInstalledRecord[] records) => ModMenu.Resolve(records) ??
            throw new InvalidDataException("Profile not available: " + records[0].Id);
        var a = Install("community.jf-pc-native-controls", "a", "mods/native_input.dll");
        var b = Install(a.Id, "b", "mods/native_input.dll");
        string Jf(WorkshopInstalledRecord r) => Path.Combine(r.InstalledPath, "mods/native-input/native-input.ini");
        Put(Jf(a), "# abc\nMenuKey=F7\nPhoneOnly=0\nOther=37");
        var menu = Resolve(a, b);
        var values = Values(menu);
        Require(menu.MissingConfig && !File.Exists(Jf(b)), "created missing config");
        Put(Jf(b), "MenuKey=F2\nPhoneOnly=0\n");
        values = Values(menu);
        Require(!menu.MissingConfig && values["MenuKey"].GetString() == "F7", "first read");
        values["PhoneOnly"] = JsonSerializer.SerializeToElement(true);
        File.AppendAllText(Jf(b), "# external");
        try { menu.Save(values); throw new Exception("stale config written"); }
        catch (Exception e) when (e is IOException or InvalidDataException) { }
        Require(File.ReadAllText(Jf(a)).Contains("PhoneOnly=0"), "partial save");
        values = Values(menu);
        values["PhoneOnly"] = JsonSerializer.SerializeToElement(true);
        menu.Save(values);
        Require(File.ReadAllText(Jf(a)) == "# abc\nMenuKey=F7\nPhoneOnly=1\nOther=37" &&
            File.ReadAllText(Jf(b)) == "MenuKey=F7\nPhoneOnly=1\n# external", "shared JF writes");
        a.Sha256 = new string('0', 64);
        Require(ModMenu.Resolve([a]) == null, "unapproved digest");
        var rows = ModMenu.ResolveRows([a, b]);
        Require(rows.Count == 1 && rows.ContainsKey(b), "a matching ID exposed a menu on an unsupported release");

        var icons = Install("community.controller-icons", "icons", "larp-button-icons.ini");
        var styles = new[] { "Pack", "Xbox", "PlayStation", "Keyboard" };
        string stylePath = Path.Combine(icons.InstalledPath, icons.Files[0]);
        Put(stylePath, "style=Pack\r\npack=ps-classic\r\n");
        icons.FileHashes[icons.Files[0]] = LauncherWorkshopStore.ComputeFileSha256(stylePath);
        menu = Resolve(icons);
        Require(menu.Inputs.Single().Choices!.SequenceEqual(styles), "controller styles");
        foreach (var style in styles)
        {
            Require(menu.Fields.Count(f => f.VisibleWhen?.EqualsValue.GetString() == style &&
                f.Label.Count == 4) == 1, "controller preview " + style);
            values = Values(menu);
            values["style"] = JsonSerializer.SerializeToElement(style);
            menu.Save(values);
            Require(File.ReadAllText(stylePath) == $"style={style}\r\npack=ps-classic\r\n", "controller style write");
        }
        Require(ModMenu.ModifiedConfigs(icons).Contains(icons.Files[0]), "controller update protection");

        var vise = Install("community.vise", "vise", "bin/vise/vise_core.dll");
        var viseConfig = Path.Combine(vise.InstalledPath, "bin/vise/vise.ini");
        Put(viseConfig, "[vise]\ntick_hz = 60\ngame_tick = frame\nlog_level = info\nenable_luau_watch = true\n");
        menu = Resolve(vise);
        values = Values(menu);
        values["log_level"] = JsonSerializer.SerializeToElement("debug");
        values["enable_luau_watch"] = JsonSerializer.SerializeToElement(false);
        menu.Save(values);
        Require(File.ReadAllText(viseConfig) ==
            "[vise]\ntick_hz = 60\ngame_tick = frame\nlog_level = debug\nenable_luau_watch = false\n", "VISE settings");

        var kerosene = Install("community.kerosene", "kerosene", "plugins/Kerosene.asi");
        var keroseneConfig = Path.Combine(kerosene.InstalledPath, "plugins/Kerosene/settings.ini");
        menu = Resolve(kerosene);
        values = Values(menu);
        Require(menu.HasBindings && menu.MissingConfig && !File.Exists(keroseneConfig), "kerosene created missing config");
        var keroseneWrongHash = Install("community.kerosene", "kerosene-bad", "plugins/Kerosene.asi");
        keroseneWrongHash.Sha256 = new string('0', 64);
        Require(ModMenu.Resolve([keroseneWrongHash]) == null, "kerosene accepted unreviewed digest");
        Put(keroseneConfig, "language=en-US\npad_input=1\nmenu_sound_volume=80\nmenu_width=0.250\ncustom_key=keep\n");
        values = Values(menu);
        Require(!menu.MissingConfig && values["language"].GetString() == "en-US" &&
            values["pad_input"].GetBoolean() && values["menu_sound_volume"].GetInt32() == 80, "kerosene first read");
        values["language"] = JsonSerializer.SerializeToElement("zh-CN");
        values["pad_input"] = JsonSerializer.SerializeToElement(false);
        values["menu_sound_volume"] = JsonSerializer.SerializeToElement(65);
        values["menu_width"] = JsonSerializer.SerializeToElement(0.28);
        menu.Save(values);
        var savedKerosene = File.ReadAllText(keroseneConfig);
        Require(savedKerosene.Contains("language=zh-CN") &&
            savedKerosene.Contains("pad_input=0") &&
            savedKerosene.Contains("menu_sound_volume=65") &&
            savedKerosene.Contains("menu_width=0.28") &&
            savedKerosene.Contains("experimental=1") &&
            savedKerosene.Contains("snow2=0") &&
            savedKerosene.Contains("custom_key=keep"), "kerosene settings: " + savedKerosene);

        var honor = Install("community.no-honor", "honor", "scripts/no_honor.luau");
        var store = Path.Combine(honor.InstalledPath, "scripts/.data/no_honor.json");
        menu = Resolve(honor);
        values = Values(menu);
        Require(!menu.MissingConfig && values["enabled"].GetBoolean() && !File.Exists(store), "script first run");
        values["enabled"] = JsonSerializer.SerializeToElement(false);
        menu.Save(values);
        Require(File.ReadAllText(store) == """{"enabled":false}""", "script initialize");

        // The reviewed flat script keeps one Boolean in the VISE script's own storage.
        var honor111 = Install(honor.Id, "honor-111", "bin/vise/scripts/no_honor.luau");
        honor111.Version = "1.1.1";
        Require(ModMenu.Resolve([honor111]) == null, "No Honor accepted the previous digest under a new version");
        honor111.Sha256 = "5eda8980e60c35a0849c46e3dfd80cb974610393dd7466d3ed2d935858367b93";
        var currentHonor = ModMenu.ResolveRows([honor111]);
        Require(currentHonor.ContainsKey(honor111), "No Honor 1.1.1 missing its reviewed menu");
        var honorMenu = currentHonor[honor111];
        string honorStore = Path.Combine(honor111.InstalledPath, "bin/vise/scripts/.data/no_honor.json");
        var toggle = honorMenu.Inputs.Single();
        Require(toggle is { Key: "enabled", Type: "toggle" } && toggle.Default.GetBoolean() &&
            !Values(honorMenu)["enabled"].GetBoolean() && !File.Exists(honorStore),
            "No Honor inherits the 1.1.0 shared preference without creating script storage");
        Put(honorStore, """{"enabled":false,"other":42}""");
        var honorValues = Values(honorMenu);
        Require(!honorValues["enabled"].GetBoolean(), "No Honor prior user preference");
        honorValues["enabled"] = JsonSerializer.SerializeToElement(true);
        honorMenu.Save(honorValues);
        using (var saved = JsonDocument.Parse(File.ReadAllBytes(honorStore)))
            Require(saved.RootElement.GetProperty("enabled").GetBoolean() &&
                saved.RootElement.GetProperty("other").GetInt32() == 42, "No Honor JSON write or unrelated key");
        honor111.Version = "1.1.2";
        Require(!ModMenu.ResolveRows([honor, honor111]).ContainsKey(honor111),
            "No Honor projected a reviewed menu onto an unknown version");

        // The six player configs were created after installation and are absent from the package manifests.
        honor.InstallLayout = LauncherWorkshopCatalogParser.LayoutVisePlugins;
        honor.Dependencies = [LauncherWorkshopCatalogParser.ViseRuntimeId];
        Put(Path.Combine(honor.InstalledPath, "scripts/.data/unrelated.json"), "{}");
        Put(Path.Combine(b.InstalledPath, "mods/native-input/other.ini"), "Other=1");
        b.Version = "1.3.3";
        b.Sha256 = "e31e77299dcc2a734a5068895453d00151d80c7076dfef3f33911e238402ae0c";
        Put(Path.Combine(b.InstalledPath, "mods/native-input/native-bindings.ini"), "Jump=Space");
        Put(Path.Combine(b.InstalledPath, "mods/native-input/bindings.ini"), "Sensitivity=2");
        var hud = new WorkshopInstalledRecord { Kind = "mod", Id = "community.gps-hud", Version = "1.6.0",
            InstalledPath = Path.Combine(root, "hud"), Files = ["plugins/GpsArrows.asi"],
            InstallLayout = LauncherWorkshopCatalogParser.LayoutVisePlugins,
            Dependencies = [LauncherWorkshopCatalogParser.ViseRuntimeId] };
        var gps = new WorkshopInstalledRecord { Kind = "mod", Id = "community.x3gps", Version = "0.3.2",
            InstalledPath = Path.Combine(root, "gps"), Files = ["mods/x3GPS.dll"] };
        Put(Path.Combine(hud.InstalledPath, hud.Files[0]), "hud");
        Put(Path.Combine(hud.InstalledPath, "plugins/GpsArrows.ini"), "size=2");
        Put(Path.Combine(gps.InstalledPath, gps.Files[0]), "gps");
        Put(Path.Combine(gps.InstalledPath, "mods/x3gps.ini"), "arrows=0");
        foreach (bool existing in new[] { false, true })
        {
            var upgrade = new InstalledBuild { Repo = "sample/config", Version = "2", BuildId = "new",
                Directory = Path.Combine(root, existing ? "existing" : "fresh") };
            Put(Path.Combine(upgrade.Directory, "bin/vise/vise_core.dll"), "fixture");
            var ledger = new LauncherWorkshopRegistry(Path.Combine(root, $"upgrade-{existing}.json"));
            foreach (var source in new[] { b, honor, hud, gps })
            {
                source.TargetRepo = upgrade.Repo;
                source.TargetVersion = "1";
                source.TargetBuildId = "old";
                source.FileHashes[source.Files[0]] = LauncherWorkshopStore.ComputeFileSha256(
                    Path.Combine(source.InstalledPath, source.Files[0]));
                ledger.Upsert(source);
            }
            string newStore = Path.Combine(upgrade.Directory, "bin/vise/scripts/.data/no_honor.json");
            string newIni = Path.Combine(upgrade.Directory, "mods/native-input/native-input.ini");
            if (existing)
            {
                Put(newStore, """{"enabled":true}""");
                Put(newIni, "MenuKey=F9");
            }
            var migrated = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(upgrade, ledger, _ => null);
            Require(migrated.MigratedCount == 4, "config migration failed " + string.Join(", ", migrated.Warnings));
            Require(migrated.Configs.Copied == (existing ? 4 : 6) && migrated.Configs.Preserved == (existing ? 2 : 0) &&
                migrated.Configs.Missing == 0 && migrated.Configs.Failed == 0, "unexpected config counts " + migrated.Configs);
            string Read(string file) => File.ReadAllText(Path.Combine(upgrade.Directory, file));
            Require(Read("mods/native-input/native-bindings.ini") == "Jump=Space" &&
                Read("mods/native-input/bindings.ini") == "Sensitivity=2", "JF bindings or mouse settings lost");
            Require(Read("bin/vise/plugins/GpsArrows.ini") == "size=2" &&
                Read("mods/x3gps.ini") == "arrows=0", "GPS settings did not follow plugin locations");
            Require(File.ReadAllText(newStore) == (existing ? """{"enabled":true}""" : File.ReadAllText(store)),
                "script state did not follow the new VISE prefix or overwrote existing state");
            Require(File.ReadAllText(newIni) == (existing ? "MenuKey=F9" : File.ReadAllText(Jf(b))),
                "native preferences missing or overwritten");
            Require(!File.Exists(Path.Combine(upgrade.Directory, "bin/vise/scripts/.data/unrelated.json")) &&
                !File.Exists(Path.Combine(upgrade.Directory, "mods/native-input/other.ini")), "unrelated settings copied");
            var copies = ledger.Load().Where(r => r.TargetBuildId == upgrade.BuildId).ToArray();
            Require(copies.Length == 4 && copies.All(r => r.Files.Count == 1 && r.FileHashes.Count == 1 &&
                LauncherWorkshopStore.GetModHealth(r, true) == ModHealth.Ready), "player settings became package files");
        }

        {
            InstalledBuild Build(string id, int day, string repo = "sample/preference")
            {
                var entry = new InstalledBuild { Repo = repo, Version = id, BuildId = id, FileName = "game.exe",
                    Directory = Path.Combine(root, id), InstalledAt = $"2026-12-{day:D2}T00:00:00Z" };
                Put(Path.Combine(entry.Directory, entry.FileName), "game");
                return entry;
            }
            var used = Build("used", 1);
            var newer = Build("newer", 2);
            var upgrade = Build("upgrade", 3);
            InstalledBuild[] builds = [upgrade, used, Build("foreign", 4, "sample/foreign"), newer];
            Require(LauncherWorkshopStore.PreferredModDirectory(upgrade, used.Directory, builds) == used.Directory,
                "last launched build should beat newer installs");
            Require(LauncherWorkshopStore.PreferredModDirectory(upgrade, null, builds) == newer.Directory,
                "fallback should select the newest other build in this repository");

            var ledger = new LauncherWorkshopRegistry(Path.Combine(root, "choices.json"));
            foreach (var entry in new[] { newer, used })
            {
                var source = Install(b.Id, entry.BuildId, "mods/native_input.dll");
                source.TargetRepo = entry.Repo;
                source.TargetVersion = entry.Version;
                source.TargetBuildId = entry.BuildId;
                source.InstalledAt = entry.InstalledAt;
                source.FileHashes[source.Files[0]] = LauncherWorkshopStore.ComputeFileSha256(
                    Path.Combine(entry.Directory, source.Files[0]));
                Put(Jf(source), entry == used ? "MenuKey=F7" : "MenuKey=F9");
                ledger.Upsert(source);
            }
            var chosen = ledger.Load().Single(r => r.TargetBuildId == used.BuildId);
            var records = ledger.Load();
            Require(LauncherWorkshopStore.DefaultModSources(upgrade, used.Directory, records, null, null)
                .Single().Value.TargetBuildId == used.BuildId, "silent update ignored the last launch");
            Require(LauncherWorkshopStore.DefaultModSources(upgrade, used.Directory, records,
                new HashSet<string> { chosen.Id }, null).Count == 0, "silent update ignored opt-out");
            Require(LauncherWorkshopStore.DefaultModSources(upgrade, null, records, null, null).Count == 0,
                "silent update combined unrelated old versions");
            Require(ModMenu.AvailableConfigs(chosen).SequenceEqual(["mods/native-input/native-input.ini"]),
                "preview listed missing configuration files");
            var sources = new Dictionary<string, WorkshopInstalledRecord> { [chosen.Id] = chosen };
            ModMigrationSummary Migrate(InstalledBuild destination) => LauncherWorkshopStore.MigrateModsOnRepoUpgrade(
                destination, ledger, _ => null, selectedIds: new HashSet<string> { chosen.Id }, sources: sources);
            var preferredCopy = Migrate(upgrade);
            Require(preferredCopy.MigratedCount == 1 && preferredCopy.Configs is { Copied: 1, Missing: 2, Failed: 0 } &&
                File.ReadAllText(Path.Combine(upgrade.Directory, "mods/native-input/native-input.ini")) == "MenuKey=F7",
                "migration ignored confirmed source");
            var conflict = Build("blocked-config", 6);
            Directory.CreateDirectory(Path.Combine(conflict.Directory, "mods/native-input/native-input.ini"));
            var partial = Migrate(conflict);
            Require(partial.MigratedCount == 1 && partial.Configs is { Copied: 0, Missing: 2, Failed: 1 } &&
                partial.Warnings.Count == 1 && File.Exists(Jf(chosen)), "config conflict hid failure or lost source");
            File.Delete(Path.Combine(used.Directory, chosen.Files[0]));
            var retry = Build("retry", 5);
            var skipped = Migrate(retry);
            Require(skipped.MigratedCount == 0 && skipped.SkippedCount == 1 &&
                !File.Exists(Path.Combine(retry.Directory, chosen.Files[0])) &&
                !ledger.Load().Any(r => r.TargetBuildId == retry.BuildId), "invalid source silently replaced");
        }

        var cars = Install("community.palmshift", "cars", "bin/scripts/palmshift_rt.luau");
        var garage = Path.Combine(cars.InstalledPath, "bin/scripts/.data/palmshift_rt.json");
        menu = Resolve(cars);
        values = Values(menu);
        const string journal = """{"owner":"99999999999999999","bank": [3.00,42], "rt_language":4.0}""";
        Put(garage, journal);
        try { menu.Save(values); throw new Exception("new script state overwritten"); }
        catch (IOException) { }
        Require(File.ReadAllText(garage) == journal, "script state race");
        values = Values(menu);
        Require(values["rt_language"].GetString() == "Español", "script language index read");
        values["rt_language"] = JsonSerializer.SerializeToElement("Deutsch");
        menu.Save(values);
        Require(File.ReadAllText(garage) == journal.Replace("4.0}", "6}"), "script transaction data lost");

        var draft = new ModConfigEdit(Path.Combine(honor.InstalledPath, "scripts"), ".data/draft.json",
            "json", "", "enabled", "true", "boolean", CreateNew: true);
        try { ModConfigFiles.Apply([draft], () => throw new IOException()); throw new Exception("commit failed"); }
        catch (IOException) { }
        Require(!File.Exists(Path.Combine(draft.Root, draft.File)), "first save rollback");
        try { ModConfigFiles.Apply([draft with { File = "settings.json" }], () => { }); throw new Exception("arbitrary file created"); }
        catch (InvalidDataException) { }

        var editor = Install("community.modmee-character-editor", "editor", "bin/vise/plugins/modmee.asi");
        var ini = Path.Combine(editor.InstalledPath, "bin/vise/plugins/modmee.ini");
        Put(ini, "editor_key=F11\ngame_dir=G:\\Games");
        menu = Resolve(editor);
        values = Values(menu);
        Require(!menu.Inputs.Single().Choices!.Contains("F4"), "reserved key");
        values["editor_key"] = JsonSerializer.SerializeToElement("F12");
        menu.Save(values);
        Require(File.ReadAllText(ini) == "editor_key=F12\ngame_dir=G:\\Games", "Modmee path lost");

        var panda = Install("pandamart", "panda", "mods/pandamart.ini");
        var config = Path.Combine(panda.InstalledPath, panda.Files[0]);
        Put(config, "[empire]\nsale_at_operation_percent=60\ndistance_bonus_percent_per_km=5\nprice=500000000");
        panda.FileHashes[panda.Files[0]] = LauncherWorkshopStore.ComputeFileSha256(config);
        menu = Resolve(panda);
        values = Values(menu);
        values["sale_at_operation_percent"] = JsonSerializer.SerializeToElement(72);
        menu.Save(values);
        Require(File.ReadAllText(config).Contains("percent=72") && File.ReadAllText(config).EndsWith("price=500000000") &&
            ModMenu.ModifiedConfigs(panda).Contains(panda.Files[0]), "Panda config protection");
        var world = Install("community.worldsmith", "world", "mods/worldsmith.dll");
        Require(Resolve(world).Inputs.Single().Config?.Key == "menu_corner", "WorldSmith profile");
        // Check the catalog digests independently of the embedded list. For WorldSmith, only
        // resolve the field metadata, never read or write a player's actual LocalAppData.
        foreach (var (id, version, anchor, configFile, count, digest) in new[] {
            ("community.modmee-character-editor", "0.43.8", "bin/vise/plugins/modmee.asi", "modmee.ini", 1,
                "9f8fe3320ede91b59f802ab1aa8c74aa45be1503f36392efe24f2ea19fd1e6b2"),
            ("pandamart", "8", "plugins/pandamart.ini", "pandamart.ini", 2,
                "2d94928f734d1322f9f81bba1fbfa65606c979722c25d1f4d044420919123a99"),
            ("community.worldsmith", "2026.12.30", "mods/worldsmith.dll", "settings.txt", 1,
                "8fd94a55e9cce76b04d8e82c1aae6f9bf4b12658483bd10c7bc2265e28cc6c05"),
            ("community.leonidasub", "1.2.3", "bin/vise/plugins/LeonidaSub.asi", "LeonidaSub.toml", 7,
                "d740ab442b4c53f8e6a50fed8a744184e91d6921ff38b54d2fd5ab705641d5f3"),
            ("community.palmshift", "2.0.0", "bin/vise/scripts/palmshift_rt.luau", ".data/palmshift_rt.json", 1,
                "5b8ab23e25a0b87f7bd7830fa27e974a4fed9449c508a3b52292240876b2211c"),
            ("community.vise", "1.3.0", "bin/vise/vise_core.dll", "vise.ini", 2,
                "6ccfe692140db20804863ea00f34e36051d4f6ddcc837b55236e2cd2c4de8220") })
        {
            var release = Install(id, "reviewed-" + id, anchor);
            if (id == "pandamart") release.Id = "PandaMart";
            release.Version = version;
            Require(ModMenu.Resolve([release]) == null, id + " accepted old digest under a new version");
            release.Sha256 = digest;
            var reviewed = ModMenu.ResolveRows([release]);
            Require(reviewed.TryGetValue(release, out var current) && current.Inputs.Count() == count &&
                current.Inputs.All(f => f.Config?.File == configFile), id + " missing reviewed bindings");
            if (id == "community.modmee-character-editor")
            {
                var pluginConfig = Path.Combine(release.InstalledPath, "bin/vise/plugins", configFile);
                Put(pluginConfig, "editor_key=INSERT\n");
                var shortcuts = current!.Read();
                Require(shortcuts["editor_key"].GetString() == "F12", "Modmee lost the earlier saved preference");
                shortcuts["editor_key"] = JsonSerializer.SerializeToElement("HOME");
                current.Save(shortcuts);
                Require(File.ReadAllText(pluginConfig) == "editor_key=HOME\n", "Modmee named shortcut");
            }
            if (id == "community.leonidasub")
            {
                var pluginConfig = Path.Combine(release.InstalledPath, "bin/vise/plugins", configFile);
                Put(pluginConfig, "[general]\nui_language=\"ja\"\nlanguage=\"en\"\n");
                var language = current!.Read();
                Require(language["ui_language"].GetString() == "ja" && language["language"].GetString() == "en",
                    "LeonidaSub 1.2.3 language options");
            }
            if (id == "community.palmshift")
            {
                var storage = Path.Combine(release.InstalledPath, "bin/vise/scripts", configFile);
                const string state = """{"pending":{"cost":123.00},"rt_language":6,"favorites":[3,7]}""";
                Put(storage, state);
                var settingsToSave = Values(current!);
                settingsToSave["rt_language"] = JsonSerializer.SerializeToElement("Español");
                current!.Save(settingsToSave);
                Require(File.ReadAllText(storage) == state.Replace(":6,", ":4,"), "PalmShift 2.0.0 lost player data");
            }
            release.Version = "9.9.9";
            Require(ModMenu.Resolve([release]) == null, id + " accepted a reviewed digest under an unknown version");
        }
        var subs = Install("community.leonidasub", "sub", "bin/plugins/LeonidaSub.asi");
        foreach (var (id, version, anchor) in new[] {
            ("community.leonidasub", "0.2.2", "plugins/LeonidaSub.asi"),
            ("community.vi-emotes", "2.0.1", "scripts/vi_emotes.luau") })
        {
            var release = Install(id, "new-" + version, anchor);
            release.Version = version;
            Require(ModMenu.Resolve([release]) == null, "new version accepted old hash");
            release.Sha256 = Profile(id).GetProperty("compatibleReleases").GetProperty(version).GetString()!;
            Require(Resolve(release).HasBindings, "reviewed release missing bindings");
            release.Version = "9.9.9";
            Require(ModMenu.Resolve([release]) == null, "unreviewed version accepted");
        }
        string toml = Path.Combine(subs.InstalledPath, "bin/plugins/LeonidaSub.toml");
        Put(toml, "[general]\nlanguage=\"zh-Hans\"\n[render]\nopacity=1.0 # keep\nhdr_white_level = { mode = \"auto\" }\n");
        menu = Resolve(subs);
        Require(!menu.Inputs.Single(f => f.Key == "ui_language").Choices!.Contains("ja"),
            "new interface languages offered on legacy LeonidaSub");
        values = Values(menu);
        values["opacity"] = JsonSerializer.SerializeToElement(0.75);
        menu.Save(values);
        Require(File.ReadAllText(toml).Contains("opacity=0.75 # keep"), "subtitle opacity");
        string extra = Path.Combine(root, "extra");
        string json = Path.Combine(extra, "scripts/.data/vi_emotes.json");
        Put(Path.Combine(extra, "scripts/vi_emotes.luau"), "fixture");
        Put(json, """{"settings":{"music":true,"sync_radius":220,"unknown":27},"version":10}""");
        var build = new InstalledBuild { Directory = extra, Extras = new() { ["emotes"] = new() { Target = extra,
            SourceSha256 = Profile("community.vi-emotes").GetProperty("sha256").GetString()!,
            Files = [new() { RelativePath = "scripts/vi_emotes.luau" }] } } };
        menu = ModMenu.ExtraMenus([build]).Single().Menu;
        values = Values(menu);
        values["music"] = JsonSerializer.SerializeToElement(false);
        menu.Save(values);
        using var result = JsonDocument.Parse(File.ReadAllBytes(json));
        var settings = result.RootElement.GetProperty("settings");
        Require(!settings.GetProperty("music").GetBoolean() && settings.GetProperty("unknown").GetInt32() == 27
            && result.RootElement.GetProperty("version").GetInt32() == 10, "Emotes state lost");
        build.Extras["emotes"].SourceSha256 = "";
        Require(!ModMenu.ExtraMenus([build]).Any(), "unrecognized extra");

        const string declaration = """
            {"schema":1,"fields":[{"key":"flip","type":"toggle","label":{"en":"Enabled"},"default":true,
              "binding":{"format":"ini","file":"mods/demo.ini","key":"flag","trueValue":"on","falseValue":"off"}}]}
            """;
        var reg = new LauncherWorkshopRegistry(Path.Combine(root, "ledger.json"));
        var target = new ModTargetBuild("sample/binding", "1", "a", Path.Combine(root, "native"));
        Directory.CreateDirectory(target.Directory);
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text)
            {
                using var stream = zip.CreateEntry("mods/" + name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
            Add("demo.vi-menu.json", declaration);
            Add("demo.ini", "flag=on\nscore=370");
            Add("demo.dll", "fixture");
        }
        var data = bytes.ToArray();
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new { items = new[] {
            new { id = "demo", kind = "mod", packageMode = "mod-package", version = "1.0", installLayout = "mods-dir",
                package = new { url = "workshop/demo.zip", sha256 = Hash(data), sizeBytes = data.Length } } } })).Items.Single();
        using var client = new HttpClient(new MockZipHandler(() => data));
        WorkshopInstalledRecord Deploy(ModTargetBuild build)
        {
            var op = LauncherWorkshopStore.SyncModAcrossReposAsync(item, [build], [], null, default, reg, client, _ => null)
                .GetAwaiter().GetResult();
            Require(op.Ok, op.Summary);
            return reg.FindForTarget("mod", "demo", build.Repo, build.Directory)!;
        }
        var record = Deploy(target);
        menu = Resolve(record);
        values = Values(menu);
        values["flip"] = JsonSerializer.SerializeToElement(false);
        menu.Save(values);
        var second = target with { Repo = "sample/other", Directory = Directory.CreateDirectory(Path.Combine(root, "other")).FullName };
        var next = Deploy(second);
        Require(File.ReadAllText(Path.Combine(next.InstalledPath, "mods/demo.ini")) == "flag=off\nscore=370", "did not inherit preferences");
        var path = Path.Combine(target.Directory, "mods/demo.ini");
        File.AppendAllText(path, "\ncustom=1");
        record = Deploy(target);
        Require(File.ReadAllText(path).EndsWith("custom=1"), "reinstall reset config");
        string file = "mods/demo.vi-menu.json";
        foreach (string bad in new[] { "mods/../demo.ini", "mods/other.ini", "mods/COM1.ini", "mods/demo.json" })
        {
            var badBody = declaration.Replace("mods/demo.ini", bad);
            Put(Path.Combine(target.Directory, file), badBody);
            record.FileHashes[file] = Hash(Encoding.UTF8.GetBytes(badBody));
            Require(ModMenu.Resolve([record]) == null, "unsafe binding " + bad);
        }
        Put(Path.Combine(target.Directory, file), declaration);
        record.FileHashes[file] = Hash(Encoding.UTF8.GetBytes(declaration));
        Require(LauncherWorkshopStore.UninstallModRecord(record, reg, _ => null).Ok && File.Exists(path) &&
            !File.Exists(Path.Combine(target.Directory, "mods/demo.dll")), "uninstall lost edited config");
    }
}
