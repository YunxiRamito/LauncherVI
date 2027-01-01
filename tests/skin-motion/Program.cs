using LauncherVI;

int checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    checks++;
}

foreach (var (id, expected) in new (string?, SkinMotionPreset)[]
{
    (null, SkinMotionPreset.Native), ("plain", SkinMotionPreset.Native),
    ("iv-classic", SkinMotionPreset.Classic), ("v-classic", SkinMotionPreset.Layers),
    ("v-legacy-classic", SkinMotionPreset.Layers), ("v-new-classic", SkinMotionPreset.Layers),
    ("ol-classic", SkinMotionPreset.Layers), ("vi-classic", SkinMotionPreset.Coast),
    ("minecraft-loading", SkinMotionPreset.Blocks)
})
{
    Check(SkinMotionPolicy.Resolve(true, "theme", null, id) == expected, $"default family {id}");
    foreach (var preset in Enum.GetValues<SkinMotionPreset>())
    {
        var name = preset.ToString().ToLowerInvariant();
        Check(SkinMotionPolicy.Resolve(true, "theme", name, id) == preset, $"recommendation {id}/{name}");
        Check(SkinMotionPolicy.Resolve(true, name, "blocks", id) == preset, $"manual override {id}/{name}");
        Check(SkinMotionPolicy.Resolve(false, name, "slide", id) == SkinMotionPreset.None, $"reduced {id}/{name}");
        Check(!SkinMotionPolicy.UseMedia(name, null, true, true), $"manual media disabled {id}/{name}");
    }
}

foreach (var preset in Enum.GetValues<SkinMotionPreset>())
{
    var name = preset.ToString().ToLowerInvariant();
    Check(Wordmark(name, "slide", media: true) == (preset == SkinMotionPreset.Native),
        $"wordmark respects manual preset {preset}");
    Check(Wordmark("theme", name) == (preset == SkinMotionPreset.Native),
        $"wordmark respects explicit theme preset {preset}");
    var spec = SkinMotionPolicy.Spec(preset);
    Check(preset == SkinMotionPreset.None ? spec.EnterMs == 0 && spec.ExitMs == 0
        : spec.EnterMs is > 0 and <= 350 && spec.ExitMs is > 0 and <= 250, $"durations {preset}");
    Check(spec.X1 is >= 0 and <= 1 && spec.X2 is >= 0 and <= 1 &&
        spec.Y1 is >= 0 and <= 1 && spec.Y2 is >= 0 and <= 1, $"bezier {preset}");
    Check(spec.Scale is >= .9 and <= 1 && spec.PressScale is >= .9 and <= 1, $"scale {preset}");
}

static bool Wordmark(string? choice = "theme", string? recommendation = null, bool media = false,
    bool enabled = true, bool protocol = false, bool probe = false) =>
    SkinMotionPolicy.UseWordmark(choice, recommendation, enabled,
        SkinMotionPolicy.UseMedia(choice, recommendation, enabled, media), protocol, probe);

Check(Wordmark(), "wallpaper or appearance-only skin without an intro");
Check(Wordmark(null) && Wordmark(""), "legacy defaults without a preset");
Check(!Wordmark(media: true), "theme intro media takes priority");
Check(!Wordmark("theme", "none", media: true), "theme explicitly disables its intro");
Check(Wordmark("theme", "native", media: true), "theme explicitly selects native over media");
Check(Wordmark("native", "none"), "manual native overrides a disabled recommendation");
Check(!Wordmark(enabled: false) && !Wordmark("native", enabled: false), "disabled motion always wins");
Check(!Wordmark(protocol: true), "protocol activation");
Check(!Wordmark(probe: true), "probe activation");

Check(SkinMotionPolicy.UseMedia("theme", null, true, true), "legacy media");
Check(SkinMotionPolicy.UseMedia("theme", "coast", true, true), "themed media");
Check(!SkinMotionPolicy.UseMedia("theme", "native", true, true), "native recommendation");
Check(!SkinMotionPolicy.UseMedia("theme", "none", true, true), "disabled recommendation");
Check(!SkinMotionPolicy.UseMedia("theme", "classic", false, true), "disabled by system");
Check(!SkinMotionPolicy.UseMedia("theme", "classic", true, false), "no assets");
Check(SkinMotionPolicy.SoundAliases("click").Alias == "selected", "legacy click");
Check(SkinMotionPolicy.SoundAliases("selected").Alias == "click", "new click");
Check(SkinMotionPolicy.SoundAliases("select").Extracted == "vi-01-select", "selection");
Check(SkinMotionPolicy.SoundAliases("toggleOn").Alias == "toggle", "legacy on");
Check(SkinMotionPolicy.SoundAliases("toggleOff").Alias == "toggle", "legacy off");
Check(SkinMotionPolicy.SoundAliases("toggle") == ("toggleOn", "toggleOff", "vi-05-toggle"), "legacy generic switch can use split assets");
Check(SkinMotionPolicy.SoundAliases("sliderDrag").Alias == "progress", "legacy drag");
Check(SkinMotionPolicy.SoundAliases("sliderRelease").Alias == "progress", "legacy release");
Check(SkinMotionPolicy.SoundAliases("success") == default, "no fake success");
Check(SkinMotionPolicy.SoundAliases("error") == default, "no fake error");

var gate = new SliderSoundGate();
Check(gate.Allow("sliderDrag", 0), "first drag at startup");
Check(!gate.Allow("progress", 50), "coalesce old drag event");
Check(!gate.Allow("sliderDrag", 119), "throttle drag");
Check(gate.Allow("sliderRelease", 119), "release is never throttled");
Check(gate.Allow("error", 119), "unrelated event");
Check(gate.Allow("sliderDrag", 120), "resume after interval");
var preview = new MultiplayerPlayback();
Check(preview.Preview(true, false) && !preview.Preview(true, true), "Preview starts playing and can be paused");
Check(!preview.Preview(false, true) && !preview.Preview(true, false) && preview.Paused,
    "A hidden preview cannot consume a stale toggle or undo a manual pause");
Check(preview.Preview(true, true) && !preview.Preview(false, false) && preview.Preview(true, false),
    "Visible preview resumes after a temporary suspension");
var official = new MultiplayerPlayback();
Check(official.Official(false, false, false) is null && official.Official(true, false, false) is null,
    "Bringing back a manually paused official film leaves the native player alone");
Check(official.Official(false, false, true) is false && official.Official(false, false, false) is null &&
    official.Official(true, false, false) is true && official.Official(true, false, false) is null,
    "Repeated suspension resumes the official film only once");
Check(official.Official(false, false, true) is false && official.Official(false, true, false) is false &&
    official.Official(true, false, false) is null, "Reduced motion clears a pending automatic resume");
Console.WriteLine($"Skin motion / sound checks passed ({checks}).");
