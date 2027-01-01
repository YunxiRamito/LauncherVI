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
var idleHint = ReturnHint.For(false, false, false);
var hoveredHint = ReturnHint.For(true, false, false);
Check(idleHint is { Shade: 0, Arrow: > 0 and <= .08 }, "idle return hint leaves the poster clear");
Check(hoveredHint.Shade * 144 / 255 is > .42 and < .48 && hoveredHint.Arrow is > .75 and < .9,
    "hover raises a translucent arrow and soft veil");
Check(ReturnHint.For(false, true, false) == new ReturnHint(0, 1), "keyboard only reveals the arrow");
Check(ReturnHint.For(true, false, true) == new ReturnHint(0, 1), "high contrast suppresses the veil");
var hintSpec = ReturnHint.Fade;
Check(hintSpec.EnterMs is >= 200 and <= 250 && hintSpec.ExitMs < hintSpec.EnterMs &&
    hintSpec.X1 > 0 && hintSpec.Y1 == 0 && hintSpec.X2 < 1 && hintSpec.Y2 == 1, "gentle interruptible hint fade");
foreach (var width in new[] { 1302, 938, 1760, 650 })
    Check(Math.Abs(PosterFrame.ReturnWidth(width) / width - .105) < .0001, "return target follows the edge stripe");
// Moving the pointer over a returning page may change hover, never travel.
foreach (var (origin, hover) in new[]
{
    (PosterFrame.Dusk, new PosterFrame(0, 0, 0, 1)),
    (PosterFrame.Bay, new PosterFrame(0, 0, 1, 0))
})
{
    foreach (int at in new[] { 260, 300, 330 })
    {
        float duration = origin.TravelTime(default);
        var samples = Enumerable.Range(0, (int)duration + 1).Select(ms =>
            PosterFrame.Sample(origin, hover, ms / duration).WithHover(default, hover,
                (ms - at) / Math.Max(140, duration - at))).ToArray();
        Check(samples.Select((frame, ms) => frame.Direction == PosterFrame.Sample(origin, default, ms / duration).Direction)
            .All(ok => ok), "hover does not reset the return curve");
        Check(samples.Zip(samples.Skip(1)).All(pair => origin == PosterFrame.Dusk
            ? pair.First.Split >= pair.Second.Split : pair.First.Split <= pair.Second.Split), "continuous return");
    }
}
PosterFrame choice = default;
PosterFrame hoverLeft = new(0, 0, 1, 0), hoverRight = new(0, 0, 0, 1);
foreach (var (a, b, x, y) in new[]
{
    (choice, hoverLeft, choice, hoverRight),
    (hoverLeft, PosterFrame.Dusk, hoverRight, PosterFrame.Bay),
    (PosterFrame.Dusk, choice, PosterFrame.Bay, choice)
})
{
    Check(a.TravelTime(b) == x.TravelTime(y), "mirrored reveal duration");
    Check(Enumerable.Range(0, 121).All(n =>
        MathF.Abs(PosterFrame.Sample(a, b, n / 120f).Split +
                  PosterFrame.Sample(x, y, n / 120f).Split - 1) < .00001f), "mirrored clipping boundary");
}
Check(choice.Split == .5f && choice.Mark == choice.Split && choice.ArrowOpacity == 0, "entry gap");
Check(choice.LetterScale == .90f && choice.DividerOpacity == 1, "entry artwork proportions");
foreach (var end in new[] { PosterFrame.Dusk, PosterFrame.Bay })
{
    bool dusk = end == PosterFrame.Dusk;
    PosterFrame over = dusk ? new(0, 0, 1, 0) : new(0, 0, 0, 1);
    Check(over.Split == over.Mark && over.ArrowOpacity == 0, "hover follows divider");
    Check(end.Split == (dusk ? 1 : 0) && end.DividerOpacity == 0 && end.ArrowOpacity == 1, "end fills window");
    Check(end.Mark - 327 * end.LetterScale / 1672 > .11f &&
        end.Mark + 234 * end.LetterScale / 1672 < .89f, "wordmark clears both arrows");
    Check(choice.TravelTime(end) > end.TravelTime(choice) && end.TravelTime(end) == 0, "return timing");
    var samples = Enumerable.Range(0, 121).Select(n => PosterFrame.Sample(over, end, n / 120f)).ToArray();
    Check(samples[0] == over && samples[^1] == end, "exact transition endpoints");
    Check(samples.Zip(samples.Skip(1)).All(pair => dusk
        ? pair.First.Split <= pair.Second.Split : pair.First.Split >= pair.Second.Split), "no overshoot");
    Check(samples.All(f => f.Split is >= 0 and <= 1 && f.ArrowOpacity is >= 0 and <= 1 &&
        f.DividerOpacity is >= 0 and <= 1 && (dusk ? f.Mark <= f.Split : f.Mark >= f.Split)),
        "line overtakes only the opposite letter");
    Check(samples.Zip(samples.Skip(1)).Max(pair => MathF.Abs(pair.First.Split - pair.Second.Split)) < .007f,
        "bounded travel per sample");
    var mid = samples[50];
    Check(PosterFrame.Sample(mid, choice, 0) == mid && PosterFrame.Sample(mid, choice, 1) == choice &&
        mid.TravelTime(choice) < end.TravelTime(choice), "interrupt and reverse without reset");
}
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
