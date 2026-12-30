using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal static partial class Program
{
    // Author-facing check. Exercise the real importer in an empty store. Never echo content,
    // execute resources, connect to a catalogue, or touch the user's installed packs.
    private static async Task<int> ValidateThemeAsync(string testRoot, string[] args)
    {
        int Failure(int code, string reason)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = reason }));
            return code;
        }

        if (args is not ["--validate-theme", string path] || string.IsNullOrWhiteSpace(path))
            return Failure(2, "usage");
        try
        {
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", Path.Combine(testRoot, "validation"));
            // Audit authors' future-targeted packages without weakening ordinary installations.
            var store = new LauncherThemePackStore(new Version(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue));
            var pack = await store.InstallArchiveAsync(Path.GetFullPath(path));
            var reloaded = store.LoadInstalled().Single();
            if (reloaded.Id != pack.Id) return Failure(1, "invalid-package");
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, schemaVersion = pack.SchemaVersion }));
            return 0;
        }
        catch (LauncherThemePackValidationException) { return Failure(1, "invalid-package"); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or LauncherThemePackStoreException or NotSupportedException or System.Security.SecurityException)
        {
            return Failure(3, "unavailable");
        }
    }

    private static async Task CheckSkinAsync(string root)
    {
        const string id = "studio-coast";
        const string layout = """<Layout page="home"><Slot id="home.launch" anchor="bottomRight" x="-24" y="-24"/></Layout>""";
        const string styles = """<Styles><Style target="home.launch" cornerRadius="12"/></Styles>""";
        var skinRoot = Path.Combine(root, "skins");
        var previous = Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR");
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", skinRoot);
        var store = new LauncherThemePackStore();
        static object Theme(object skin) => new { schemaVersion = 2, id, displayName = "海岸", skin };
        static byte[] Bytes(string data) => Encoding.UTF8.GetBytes(data);
        string Package(object manifest, params (string Name, byte[] Data)[] files)
        {
            string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".vitheme");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var json = archive.CreateEntry("theme.json").Open())
                json.Write(manifest is string raw ? Bytes(raw) : JsonSerializer.SerializeToUtf8Bytes(manifest));
            foreach (var (name, data) in files)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(data);
            }
            return path;
        }

        int badCount = 0;
        async Task Reject(string description, object manifest, params (string Name, byte[] Data)[] files)
        {
            string path = Package(manifest, files);
            try { await store.UpgradeArchiveAsync(path, id); }
            catch (LauncherThemePackValidationException)
            {
                badCount++;
                return;
            }
            throw new InvalidOperationException("FAIL theme validation accepted " + description);
        }

        try
        {
            await CheckMinimumVersionsAsync(root, manifest => Package(manifest));
            const long limit = 128L * 1024 * 1024;
            LauncherThemePackStore.ValidateArchiveSize(limit, root);
            AssertThrows<LauncherThemePackValidationException>(
                () => LauncherThemePackStore.ValidateArchiveSize(limit + 1, root), "128 MiB + one byte rejected");
            Assert(LauncherThemePackStore.MaxExpandedBytes == 2 * limit &&
                LauncherThemePackStore.MaxSingleFileBytes == limit / 2, "expanded and per-file limits");

            var appearance = new
            {
                mode = "user", windowStyle = "custom", cornerRadius = 13.5,
                light = new { accent = "#A42260", background = "#FFFFFF", text = "#121212" },
                dark = new { accent = "#FF99BF", background = "#191728", text = "#F8F8FC" }
            };
            var visualPath = Package(Theme(new { appearance }));
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.InstallArchiveAsync(visualPath, id, expectedSchema: 1), "mismatched catalogue schema on install");
            var fixedPath = Package(Theme(new { appearance = new { mode = "dark", appearance.light, appearance.dark } }));
            var singlePath = Package(Theme(new { appearance = new { appearance.light } }));
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.InstallArchiveAsync(fixedPath, id, expectedSchema: 2, expectedTags: ["dualMode"]),
                "fixed appearance cannot advertise selectable dual mode");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.InstallArchiveAsync(singlePath, id, expectedSchema: 2, expectedTags: ["dualMode"]),
                "a lone palette cannot advertise dual mode");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.InstallArchiveAsync(visualPath, id, expectedSchema: 2, expectedTags: ["dualMode", "animation"]),
                "an appearance-only package cannot advertise animation");
            Assert(store.LoadInstalled().Count == 0, "invalid catalogue claims do not publish an installed directory");
            var installed = await store.InstallArchiveAsync(visualPath, id, expectedSchema: 2, expectedTags: ["dualMode"]);
            Assert(installed.GameVariant == "custom" && installed.Skin?.Appearance.CornerRadius == 13.5 &&
                installed.Skin.Appearance.Dark?.Accent == "#FF99BF" && installed.Skin.Appearance.Light?.Accent == "#A42260" &&
                installed.Skin.Appearance.SupportsDualMode && !installed.HasSounds && !installed.HasAnimations,
                "appearance-only theme accepts both palettes without fake sounds or animations");

            // A large installed v1 theme remains readable alongside v2. Never extract a new
            // archive at this size. File lengths alone suffice to exercise the inventory budget.
            var legacy = Path.Combine(skinRoot, "classic-large");
            Directory.CreateDirectory(legacy);
            var frames = Enumerable.Range(0, 4).Select(i => $"frame-{i}.png").ToArray();
            foreach (var name in frames)
            {
                using var file = File.Create(Path.Combine(legacy, name));
                file.SetLength(LauncherThemePackStore.MaxSingleFileBytes);
            }
            var legacyManifest = new { schemaVersion = 1, id = "classic-large", displayName = "Large classic",
                gameVariant = "vi", loadingTextLayout = "VI", frameDurationMilliseconds = 100,
                launcherIntroFrames = frames, gameLaunchLoopFrames = frames, buttonSounds = Array.Empty<object>() };
            File.WriteAllText(Path.Combine(legacy, "theme.json"), JsonSerializer.Serialize(legacyManifest));
            Assert(store.LoadInstalled().Count == 2, "a pre-existing v1 directory must not hide the other themes");
            File.WriteAllText(Path.Combine(legacy, "theme.json"), JsonSerializer.Serialize(new
                { schemaVersion = 2, id = "classic-large", displayName = "Large skin", launcherIntroFrames = frames }));
            AssertThrows<LauncherThemePackValidationException>(() => store.LoadInstalled(), "v2 directories retain the 256 MiB cap");
            File.WriteAllText(Path.Combine(legacy, "theme.json"), JsonSerializer.Serialize(legacyManifest));
            bool removed;
            using (var locked = File.Open(Path.Combine(legacy, frames[^1]), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { removed = store.Uninstall("classic-large"); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { removed = false; }
                Assert(removed ? !Directory.Exists(legacy) : frames.All(name => File.Exists(Path.Combine(legacy, name))) &&
                    File.Exists(Path.Combine(legacy, "theme.json")), "an open resource must never leave a partially deleted theme");
                Assert(store.LoadInstalled().Count == (removed ? 1 : 2), "other themes stay usable after an uninstall conflict");
            }
            if (!removed) Assert(store.Uninstall("classic-large"), "uninstall after releasing the reader");
            Assert(store.LoadInstalled().Count == 1 && !Directory.EnumerateDirectories(skinRoot, ".staging-*").Any(),
                "delayed deletion was reclaimed when the last reader closed");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(fixedPath, id, expectedSchema: 2, expectedTags: ["dualMode"]),
                "a tagged update cannot lock appearance");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(singlePath, id, expectedSchema: 2, expectedTags: ["sound"]),
                "a theme without audio cannot advertise sound");
            Assert(store.LoadInstalled().Single().Skin!.Appearance.SupportsDualMode,
                "a mismatched tag leaves the previously installed palettes available");
            var untagged = await store.UpgradeArchiveAsync(fixedPath, id, expectedSchema: 2, expectedTags: []);
            Assert(!untagged.Skin!.Appearance.SupportsDualMode && untagged.Skin.Appearance.Mode == "dark",
                "an untagged package can lock appearance even when both palettes exist");

            var legacyPath = Path.Combine(root, "same-id.vitheme");
            CreatePackage(legacyPath, id, "Previous visual", "intro.webp", "loop.webp");
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(legacyPath, id, expectedSchema: 1), "stale V1 catalogue downgrade");
            Assert(store.LoadInstalled().Single().SchemaVersion == 2, "stale updates keep the active V2 skin");
            Assert((await store.UpgradeArchiveAsync(legacyPath, id)).SchemaVersion == 1,
                "local restores can deliberately return to a V1 pack");
            Assert((await store.UpgradeArchiveAsync(visualPath, id, expectedSchema: 2)).SchemaVersion == 2,
                "catalogue updates can migrate V1 to V2");

            var motion = await store.UpgradeArchiveAsync(Package(Theme(new
            {
                animations = new { intro = "classic", loading = "blocks", page = "coast", dialog = "fade", control = "slide" }
            })), id, expectedSchema: 2, expectedTags: ["animation"]);
            Assert(motion.Skin?.Animations.Count == 5 && !motion.HasSounds, "animation-only theme");
            var disabled = Package(Theme(new { animations = new { page = "none", loading = "none" } }));
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(disabled, id, expectedSchema: 2, expectedTags: ["animation"]),
                "disabled presets cannot advertise animation");
            byte[] webp = new byte[30];
            "RIFF0000WEBPVP8X"u8.CopyTo(webp);
            webp[16] = 10;
            var background = Theme(new { backgrounds = new { home = "scene.webp" }, assets = new[] { "scene.webp" } });
            var stillWebp = await store.UpgradeArchiveAsync(Package(background, ("scene.webp", webp)), id);
            Assert(!stillWebp.HasAnimations, "static WebP is not an animation");
            webp[20] = 2;
            var animated = await store.UpgradeArchiveAsync(Package(background, ("scene.webp", webp)), id,
                expectedSchema: 2, expectedTags: ["animation"]);
            Assert(animated.HasAnimations && store.LoadInstalled().Single().HasAnimations,
                "animated WebP is recognized with shared asset references and after reload");
            static byte[] IconHeader(int width, int height)
            {
                byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 0, 0, 0, 0, 0];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
                return bytes;
            }
            var iconOnly = Theme(new { launcherIcon = "brand/icon.png" });
            await store.UpgradeArchiveAsync(Package(iconOnly, ("brand/icon.png", IconHeader(16, 16))), id);
            Assert(store.LoadInstalled().Single().Skin!.LauncherIcon == "brand/icon.png", "icon-only skin reload");
            var sharedIcon = Theme(new { launcherIcon = "icon.png", assets = new[] { "icon.png" } });
            await store.UpgradeArchiveAsync(Package(sharedIcon, ("icon.png", IconHeader(1024, 1024))), id);
            await Reject("missing icon", iconOnly);
            await Reject("icon outside package", Theme(new { launcherIcon = "../icon.png" }));
            foreach (var malformed in new[] { IconHeader(15, 15), IconHeader(1025, 1025), IconHeader(32, 48),
                IconHeader(64, 64)[..23], new byte[24] })
                await Reject("invalid launcher icon", iconOnly, ("brand/icon.png", malformed));
            byte[] oversizedIcon = IconHeader(16, 16);
            Array.Resize(ref oversizedIcon, LauncherSkinValidation.MaxIconBytes + 1);
            await Reject("oversized icon", iconOnly, ("brand/icon.png", oversizedIcon));
            const string iconIndex = "icons/slots.json";
            var artTheme = Theme(new { assets = new[] { iconIndex, "face.png" } });
            const string map = """{"overview":"album","settings.general":"face.png","navigation.home":"face.png"}""";
            await store.UpgradeArchiveAsync(Package(artTheme, (iconIndex, Bytes(map)), ("face.png", IconHeader(256, 256))), id);
            var album = store.LoadInstalled().Single().Skin!;
            Assert(album.AlbumOverview && album.SlotIcons.Count == 2 && album.SlotIcons["settings.general"] == "face.png",
                "album and slot images survive install and reload");
            var navigationOnlyPackage = Package(Theme(new { assets = new[] { iconIndex, "face.png" } }),
                (iconIndex, Bytes("""{"navigation.home":"face.png"}""")), ("face.png", IconHeader(16, 16)));
            await store.UpgradeArchiveAsync(navigationOnlyPackage, id);
            var navigationOnly = store.LoadInstalled().Single().Skin!;
            Assert(!navigationOnly.AlbumOverview && navigationOnly.SlotIcons.Count == 1 &&
                navigationOnly.SlotIcons["navigation.home"] == "face.png",
                "icons can be used without album mode and do not retain prior mappings");
            foreach (string bad in new[] { "[]", "{", """{"overview":"album"}""",
                """{"settings.general":"../face.png"}""", """{"settings.general":"not-listed.png"}""",
                """{"settings.general":"face.png","settings.general":"face.png"}""",
                """{"titlebar.caption":"face.png"}""", """{"settings.general":false}""",
                """{"overview":"cards","settings.general":"face.png"}""",
                """{"overview":"album","settings.general":"face.png","overview":"album"}""", "{}" })
                await Reject("bad icon map", artTheme, (iconIndex, Bytes(bad)), ("face.png", IconHeader(32, 32)));
            await Reject("rectangular slot icon", artTheme, (iconIndex, Bytes(map)), ("face.png", IconHeader(90, 60)));
            await Reject("large icon map", artTheme, (iconIndex, Bytes(map.PadRight(16385))), ("face.png", IconHeader(32, 32)));
            const string navXml = """<Layout dock="bottom"><Slot id="navigation.home"/></Layout>""";
            object Nav(string name) => Theme(new { layouts = new Dictionary<string, string> { [name] = "nav.xml" } });
            const string nested = "navigation.settings.personalization";
            var subpage = await store.UpgradeArchiveAsync(Package(Nav(nested), ("nav.xml", Bytes(navXml))), id);
            Assert(subpage.Skin!.NavigationBars[nested].Bottom, "subpage navigation survives import");
            foreach (string key in new[] { "navigation.navigation.home", "navigation.unknown.home",
                "navigation.settings.general.more", "navigation.home.", "navigation.database." + new string('a', 65) })
                await Reject("invalid nested navigation", Nav(key), ("nav.xml", Bytes(navXml)));

            byte[] wave = Bytes("RIFF1234WAVE");
            byte[] m4a = Bytes("0123ftypM4A ");
            var audio = await store.UpgradeArchiveAsync(Package(Theme(new
            {
                sounds = new { click = "c.wav", toggleOn = "c.wav", toggleOff = "off.m4a", sliderDrag = "d.mp3" }
            }), ("c.wav", wave), ("off.m4a", m4a), ("d.mp3", "ID3"u8.ToArray())),
                id, expectedSchema: 2, expectedTags: ["sound"]);
            Assert(audio.ButtonSounds.Count == 4 && audio.ButtonSounds.All(sound => sound.ProfileId == "skin") &&
                audio.ButtonSounds.Single(sound => sound.Id == "toggleOn").RelativePath == "c.wav",
                "sound-only theme exposes case-sensitive events, including shared files");
            var other = SoundSource("other");
            var manual = ThemeSoundSelection.From(other, LauncherThemeDefaults.SoundProfileId);
            LauncherThemePack[] soundPacks = [other, audio];
            Assert(LauncherThemeDefaults.EffectiveSound(soundPacks, audio, "theme", manual) == (audio, "skin"),
                "theme audio follows the active V2 skin");
            Assert(LauncherThemeDefaults.EffectiveSound(soundPacks, audio, "manual", manual) == (other, manual.ProfileId),
                "manual audio keeps the selected provider across skin changes");
            Assert(LauncherThemeDefaults.EffectiveSound(soundPacks, audio, "off", manual) is (null, null),
                "off suppresses both active and manually selected sounds");

            var manifest = Theme(new
            {
                layoutVersion = 3, layouts = new { home = "layouts/home.xml" }, styles = new[] { "styles/theme.xml" },
                imageAspectRatio = 16d / 9,
                backgrounds = new Dictionary<string, string> { ["default"] = "web/index.html", ["settings.personalization"] = "images/sea.gif",
                    ["default.dark"] = "images/night.png", ["default.light"] = "images/day.jpg" },
                assets = new[] { "web/main.js", "web/app.css", "fonts/sample.woff2" },
                sounds = new { click = "c.wav" },
                appearance = new { homeLayout = "centered", settingsLayout = "tiles", widgetStyle = "bevel", material = "glass",
                    light = new { accent = "#123456" }, dark = new { text = "#FEFEFE" } }
            });
            var archive = Package(manifest, ("layouts/home.xml", Bytes(layout)), ("styles/theme.xml", Bytes(styles)),
                ("web/index.html", Bytes("<canvas></canvas>")), ("web/main.js", Bytes("void 0;")),
                ("web/app.css", Bytes("body { margin: 0 }")), ("fonts/sample.woff2", Bytes("wOF2")),
                ("images/night.png", new byte[] { 137,80,78,71,13,10,26,10 }), ("images/day.jpg", new byte[]{ 255,216,255,224 }),
                ("images/sea.gif", Bytes("GIF89a")), ("c.wav", wave));
            await AssertThrowsAsync<LauncherThemePackValidationException>(
                () => store.UpgradeArchiveAsync(archive, id, expectedSchema: 1), "mismatched catalogue schema on update");
            Assert(store.LoadInstalled().Single().ButtonSounds.Count == 4, "rejected schema preserves installed data");
            foreach (string preset in new[] { "tabs", "sidebar" })
            {
                var detail = await store.UpgradeArchiveAsync(Package(Theme(new { appearance = new { settingsLayout = preset } })), id);
                Assert(detail.Skin?.Appearance.SettingsLayout == preset, $"persistent categories {preset}");
            }
            var updated = await store.UpgradeArchiveAsync(archive, id, expectedSchema: 2,
                expectedTags: ["animation", "sound", "dualMode"]);
            var reopened = store.LoadInstalled().Single();
            Assert(reopened.HasAnimations && reopened.HasSounds && reopened.Skin!.Appearance.SupportsDualMode,
                "animated backgrounds, sound and two minimal palettes with default mode match all three tags");
            Assert(updated.RootPath == reopened.RootPath && reopened.Skin?.LayoutVersion == 3 &&
                LauncherSkinValidation.ReadXml(reopened.RootPath, reopened.Skin.Layouts["home"]) == layout &&
                reopened.Skin.Backgrounds["settings.personalization"] == "images/sea.gif" &&
                reopened.Skin.Backgrounds["default.light"] == "images/day.jpg" &&
                 reopened.Skin.ImageAspectRatio == 16d / 9 &&
                 reopened.Skin.Appearance is { HomeLayout: "centered", SettingsLayout: "tiles", WidgetStyle: "bevel", Material: "glass" } &&
                reopened.Skin.Assets.Count == 3, "XML, styles, offline resources and media survive publication and reload");
            Assert(reopened.Skin!.ParsedLayouts["home"].Single().Id == "home.launch" &&
                reopened.Skin.ParsedStyles.Single().CornerRadius == 12 &&
                !JsonSerializer.Serialize(reopened.Skin).Contains("Parsed", StringComparison.Ordinal),
                "runtime receives validated layout and style snapshots only");
            AssertThrows<LauncherThemePackValidationException>(
                () => LauncherSkinValidation.ResolveResourcePath(reopened.RootPath, "../theme.json"), "runtime path traversal");

            await Reject("empty", Theme(new { }));
            await Reject("only native defaults", Theme(new { appearance = new { homeLayout = "native",
                settingsLayout = "native", widgetStyle = "native", material = "native" } }));
            await Reject("unknown surface", Theme(new { appearance = new { material = "mica" } }));
            await Reject("null surface", Theme(new { appearance = new { material = (string?)null } }));
            await Reject("unknown home layout", Theme(new { appearance = new { homeLayout = "hidden" } }));
            await Reject("unknown settings layout", Theme(new { appearance = new { settingsLayout = "cards" } }));
            await Reject("null widget style", Theme(new { appearance = new { widgetStyle = (string?)null } }));
            await Reject("unknown widget style", Theme(new { appearance = new { widgetStyle = "solid" } }));
            await Reject("empty palette", Theme(new { appearance = new { dark = new { } } }));
            await Reject("unsupported schema", new { schemaVersion = 3, id, displayName = "Test", skin = new { appearance } });
            await Reject("legacy schema with skin", new { schemaVersion = 1, id, displayName = "Test", skin = new { appearance } });
            await Reject("duplicate properties", """{"schemaVersion":2,"id":"studio-coast","displayName":"Test","skin":{"appearance":{"mode":"dark","mode":"light"}}}""");
            await Reject("unknown field", Theme(new { appearance, execute = "no" }));
            await Reject("invalid UTF16 key", """{"schemaVersion":2,"id":"studio-coast","displayName":"Test","skin":{"\uD800":true}}""");
            await Reject("invalid UTF16 value", """{"schemaVersion":2,"id":"studio-coast","displayName":"\uD800","skin":{"appearance":{"mode":"dark"}}}""");
            const string index = "media/scenes-v2/index.json", scene = "media/scenes-v2/00.json";
            var layered = new { schemaVersion = 2, id, displayName = "Test", gameVariant = "vi",
                skin = new { appearance }, optionalFiles = new[] { index, scene } };
            await Reject("non-numeric scene count", layered,
                (index, Bytes("""[{"refs":{"id":"00"},"count":"1","fps":24}]""")), (scene, Bytes("{}")));
            await Reject("non-numeric frame rate", layered,
                (index, Bytes("""[{"refs":{"id":"00"},"count":1,"fps":null}]""")), (scene, Bytes("{}")));
            await Reject("non-object scene", layered,
                (index, Bytes("""[{"refs":{"id":"00"},"count":1,"fps":24}]""")), (scene, Bytes("[]")));
            await Reject("invalid layout version", Theme(new { appearance, layoutVersion = 0 }));
            await Reject("null collection", Theme(new { appearance, layouts = (object?)null }));
            await Reject("null sound", Theme(new { sounds = new { click = (string?)null } }));
            await Reject("unknown preset", Theme(new { animations = new { loading = "other" } }));
            await Reject("unknown event", Theme(new { sounds = new { opened = "c.wav" } }), ("c.wav", wave));
            await Reject("invalid window style", Theme(new { appearance = new { windowStyle = "other" } }));
            await Reject("invalid mode", Theme(new { appearance = new { mode = "other" } }));
            await Reject("radius too large", Theme(new { appearance = new { windowStyle = "custom", cornerRadius = 49 } }));
            await Reject("radius missing", Theme(new { appearance = new { windowStyle = "custom" } }));
            await Reject("native style and radius", Theme(new { appearance = new { windowStyle = "windows11", cornerRadius = 5 } }));
            await Reject("color missing #", Theme(new { appearance = new { dark = new { accent = "AA3344" } } }));
            await Reject("undeclared file", Theme(new { appearance }), ("extra.js", Bytes("void 0;")));
            await Reject("missing file", Theme(new { backgrounds = new { home = "empty.jpg" } }));
            await Reject("invalid magic", Theme(new { backgrounds = new { home = "invalid.png" } }), ("invalid.png", wave));
            await Reject("executable asset", Theme(new { appearance, assets = new[] { "a.exe" } }), ("a.exe", wave));
            await Reject("optional executable", new { schemaVersion = 2, id, displayName = "Test", skin = new { appearance },
                optionalFiles = new[] { "a.dll" } }, ("a.dll", wave));
            await Reject("bare assets", Theme(new { assets = new[] { "a.css" } }), ("a.css", Bytes("p {}")));
            await Reject("URL", Theme(new { backgrounds = new { home = "https://example.invalid/test.png" } }));
            await Reject("missing page", Theme(new { backgrounds = new { other = "a.gif" } }), ("a.gif", Bytes("GIF89a")));
            await Reject("animated poster", Theme(new { backgrounds = new Dictionary<string, string> { ["default.dark"] = "a.gif" } }), ("a.gif", Bytes("GIF89a")));
            foreach (double ratio in new[] { 0.249, 4.001 })
                await Reject("out-of-range image aspect", Theme(new { imageAspectRatio = ratio, backgrounds = new { home = "a.gif" } }), ("a.gif", Bytes("GIF89a")));
            await Reject("aspect without images", Theme(new { imageAspectRatio = 2, backgrounds = new { home = "a.html" } }), ("a.html", Bytes("<p>Ready</p>")));
            await Reject("fragment", Theme(new { backgrounds = new { home = "a#b.gif" } }), ("a#b.gif", Bytes("GIF89a")));
            await Reject("encoded path", Theme(new { backgrounds = new { home = "%2e%2e/a.gif" } }), ("%2e%2e/a.gif", Bytes("GIF89a")));
            await Reject("case collision", Theme(new { appearance }), ("d.txt", wave), ("D.txt", wave));
            await Reject("reserved legacy name", Theme(new { appearance, assets = new[] { "LPT².wav" } }), ("LPT².wav", wave));
            await Reject("reserved padded name", Theme(new { appearance, assets = new[] { "NUL .wav" } }), ("NUL .wav", wave));
            // Nine explicit entries imply more than 4,096 actual file-system entries.
            var deep = Enumerable.Range(0, 9).Select(i => i + "/" + new string('d', 460).Replace("d", "d/") + "x.wav").ToArray();
            await Reject("implicit directory budget", Theme(new { appearance, assets = deep }), deep.Select(name => (name, wave)).ToArray());
            await Reject("invalid HTML encoding", Theme(new { backgrounds = new { home = "page.htm" } }), ("page.htm", [0xff, 0xff]));
            await Reject("oversize HTML", Theme(new { backgrounds = new { home = "page.htm" } }),
                ("page.htm", new byte[LauncherSkinValidation.MaxHtmlBytes + 1]));

            var page = Theme(new { layouts = new { home = "home.xml" } });
            await Reject("invalid XML encoding", page, ("home.xml", [0xff, 0xff]));
            await Reject("oversize XML", page, ("home.xml", new byte[SkinLayoutXml.MaxBytes + 1]));
            await Reject("forbidden XML DTD", page, ("home.xml", Bytes("<!DOCTYPE Layout>" + layout)));
            await Reject("unknown XML attribute", page, ("home.xml", Bytes(layout.Replace("<Slot ", "<Slot onClick=\"no\" "))));
            await Reject("protected slot", page, ("home.xml", Bytes(layout.Replace("home.launch", "system.close"))));
            await Reject("wrong page", page, ("home.xml", Bytes(layout.Replace("page=\"home\"", "page=\"database\""))));
            await Reject("XAML object", page, ("home.xml", Bytes("<Layout><ObjectDataProvider/></Layout>")));
            await Reject("missing font", Theme(new { styles = new[] { "a.xml" } }),
                ("a.xml", Bytes("""<Styles><Style target="home.launch" fontFamily="Missing" fontAsset="fonts/a.ttf"/></Styles>""")));
            var many = Enumerable.Range(0, 49).Select(i => $"s{i}.xml").ToArray();
            await Reject("XML count", Theme(new { styles = many }), many.Select(name => (name, Bytes(styles))).ToArray());
            var large = Bytes(styles.PadRight(SkinLayoutXml.MaxBytes, ' '));
            await Reject("combined XML budget", Theme(new { styles = many[..17] }),
                many[..17].Select(name => (name, large)).ToArray());
            Assert(store.LoadInstalled().Single().Skin?.LayoutVersion == 3, "failed update preserves original theme");
            AssertNoStagingDirectories(skinRoot, "skin checks clean all staging directories");
            Assert(store.Uninstall(id), "skin uninstall");
            Console.WriteLine($"PASS skin-only, motion, sound, UI, update, rollback and {badCount} invalid package checks");
        }
        finally { Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", previous); }
    }
}
