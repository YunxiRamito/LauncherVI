using LauncherVI;
using System.Text.Json;

int checks = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
    checks++;
}

var compact = SkinEditorScope.For("sea", 1, "home", 799);
var medium = SkinEditorScope.For("sea", 1, "home", 800);
var wide = SkinEditorScope.For("sea", 1, "home", 1200);
Check(medium == SkinEditorScope.For("sea", 1, "home", 1199), "Medium boundary");
Check(compact != medium && medium != wide && wide != compact, "Width buckets");
var key = new SkinEditorKey(medium, "home.launch");
var area = new SkinFrame(20, 60, 800, 500);
var box = new SkinFrame(80, 110, 160, 80);
var peer = new SkinFrame(450, 150, 100, 60);
var document = area with { Height = 1000 };
Check(SkinEditorGeometry.Place(box, document, 80, 950, 1, [], false, out var dragged, area)
    && dragged.Frame.Bottom == area.Bottom, "Drag ends at the visible viewport");
var scrolled = document with { Y = document.Y - 500 };
var shifted = box with { Y = box.Y - 500 };
var moved = SkinEditorGeometry.Resolve([("row", shifted, scrolled, dragged.Offset)],
    [new SkinFrame(80, 0, 160, 60)], new Dictionary<string, SkinFrame> { ["row"] = area });
Check(moved.TryGetValue("row", out var row) && row.Frame.Y == dragged.Frame.Y - 500,
    "Saved position follows document past the viewport and behind fixed headers");
Check(SkinEditorGeometry.Place(shifted, scrolled, 80, 90, 1, [], true, out var redrag, area)
    && redrag.Frame.Y >= area.Y, "Moved row remains editable after its original position scrolls out");
Check(SkinEditorGeometry.Place(box, area, -200, 1000, 1, [], false, out var left), "Clamp");
Check(left.Frame.X == area.X && left.Frame.Bottom == area.Bottom, "Correct clamp edges");
Check(SkinEditorGeometry.Project(box, area, left.Offset, [], out var exact) && exact.Frame == left.Frame, "Offset round trip");
Check(SkinEditorGeometry.Place(box, area, 344, 267, 1, [], true, out var center), "Center align");
Check(center.VerticalGuide == 420 && center.HorizontalGuide == 310, "Center guide");
Check(SkinEditorGeometry.Place(box, area, 446, 301, 1, [peer], true, out var aligned) &&
    aligned.Frame.X == peer.X && aligned.VerticalGuide == peer.X, "Align with another slot");
Check(SkinEditorGeometry.Place(box, area, 446, 301, 1, [peer], false, out var fine) &&
    fine.Frame.X == 446 && fine.VerticalGuide is null, "Fine movement bypasses snapping");
Check(SkinEditorGeometry.Place(box, area, 292, 140, 1, [peer], true, out var edge) &&
    edge.Frame.Right <= peer.X, "Peer edge");
Check(!SkinEditorGeometry.Place(box, area, 406, 141, 1, [peer], true, out _), "Overlapping control");
Check(!SkinEditorGeometry.Place(box, area, double.NaN, 141, 1, [], true, out _), "Bad pointer location");
Check(!SkinEditorGeometry.Place(box, default, 124, 141, 1, [], true, out _), "No layout yet");
Check(!SkinEditorGeometry.Place(box, area with { Y = 130 }, 120, 180, 1, [], true, out _), "Clipped component");
Check(SkinEditorGeometry.Place(box, area, 60, 100, 3, [], false, out var large) &&
    large.Offset.Scale == 2 && large.Frame.Width == 320, "Bounded scaling");
Check(SkinEditorGeometry.Place(box, area, 60, 100, 0, [], false, out var small) &&
    small.Offset.Scale == .6 && small.Frame.Height == 48, "Minimum scaling");
Check(SkinEditorGeometry.MinimumScale(box with { Height = 32 }) == 1, "Preserve touch targets");
var savedScale = new SkinEditorOffset(.5, .5, 1.5);
Check(SkinEditorGeometry.Project(box, area with { Width = 220 }, savedScale, [], out var limited) &&
    limited.Frame.Width == 220 && limited.Frame.Right <= 240, "Window shrunk");
Check(SkinEditorGeometry.Project(box, area, savedScale, [], out var restored) && restored.Offset == savedScale,
    "Temporary clamp never mutates the saved offset");

var adjacent = box with { X = box.Right };
var swap = SkinEditorGeometry.Resolve([("a", box, area, new(.2, 0, 1)), ("b", adjacent, area, new(-.2, 0, 1))]);
Check(swap["a"].Frame == adjacent && swap["b"].Frame == box, "Restored swap");
Check(SkinEditorGeometry.Resolve([("a", box, area, new(.2, 0, 1))], [adjacent]).Count == 0,
    "Undo a temporary overlap when a non-editable control reappears");
Check(SkinEditorGeometry.Resolve([("a", box, area, new(.2, 0, 1)),
    ("b", adjacent, area, SkinEditorOffset.Identity)]).Count == 0, "Do not cover a fixed component");
Check(SkinEditorGeometry.Resolve([("a", box, area, new(.2, 0, 1)), ("b", adjacent, area, new(.2, 0, 1)),
    ("c", adjacent with { X = adjacent.Right }, area, SkinEditorOffset.Identity)]).Count == 0,
    "A fallback never lands on the next adjusted slot");
var model = SkinEditorModel.Parse(null);
var themeB = key with { Scope = medium with { Theme = "other" } };
var future = key with { Scope = medium with { LayoutVersion = 2 } };
var settings = key with { Scope = medium with { Page = "settings.personalization" }, Slot = "settings.scale" };
var narrow = key with { Scope = compact };
Check(model.Set(key, left.Offset), "Main edit");
Check(model.Get(InvalidKey()) == SkinEditorOffset.Identity, "No unexpected fallback");
foreach (var id in new[] { themeB, future, settings, narrow })
{
    Check(model.Get(id) == SkinEditorOffset.Identity, "Scope isolation");
    Check(model.Set(id, savedScale), "Insert");
}
Check(!model.Set(InvalidKey(), left.Offset), "Invalid identifier");
Check(!model.Set(key, new(double.PositiveInfinity, 0, 1)), "Invalid offset");
var draft = model.Fork();
draft.Reset(SkinEditorReset.Component, medium, key.Slot);
Check(!draft.CanRedo && draft.CanUndo && draft.Count == 4 && model.Count == 5, "Draft isolation and reset slot");
draft.Undo();
Check(draft.Get(key) == left.Offset && draft.CanRedo && !draft.CanUndo, "Undo");
draft.Redo();
Check(draft.Get(key) == SkinEditorOffset.Identity, "Redo");
draft.Undo();
draft.Reset(SkinEditorReset.Page, medium, null);
Check(!draft.CanRedo && draft.Count == 3 && draft.Get(narrow) == SkinEditorOffset.Identity &&
    draft.Get(settings) == savedScale && draft.Get(future) == savedScale, "Page reset across widths");
draft.Reset(SkinEditorReset.Theme, medium, null);
Check(draft.Count == 1 && draft.Get(themeB) == savedScale, "Reset all pages of this theme alone");
draft.Undo();
draft.Undo();
Check(draft.Count == model.Count && draft.Equivalent(model), "Undo batched resets");
Check(model.HasScope(medium) && !model.HasScope(wide), "Apply only adjustments for the current page and width");
var json = model.Serialize();
var copy = SkinEditorModel.Parse(json);
Check(copy.Count == 5 && !copy.CanUndo && copy.Get(key) == left.Offset, "Persisted copy");
foreach (var invalid in new string[] { "", "{}", new string(' ', SkinEditorModel.MaxBytes + 1),
    json.Replace("home.launch", "../unsafe"), json.Replace("\"schemaVersion\":1", "\"schemaVersion\":3"),
    json.Replace("\"scale\":1.5", "\"scale\":9"), json.Replace("compact", "medium") })
{
    bool rejected = false;
    try { SkinEditorModel.Parse(invalid); }
    catch (Exception ex) when (ex is InvalidDataException or JsonException) { rejected = true; }
    Check(rejected, "Malformed, duplicate, oversized or newer file");
}
for (int i = 1; i <= 75; i++) copy.Set(key, new SkinEditorOffset(0, i / 100d, 1));
for (int i = 0; i < 64; i++) copy.Undo();
Check(!copy.CanUndo && copy.CanRedo, "Bounded history");
Check(!copy.Equivalent(model) && copy.Get(key).Y == .11, "Earlier unsaved changes survive 64 undos");

if (Environment.GetEnvironmentVariable("GTAVI_TMP") is { Length: > 0 } scratch)
{
    string file = Path.Combine(scratch, $"layout-{Guid.NewGuid():N}.json");
    var store = new SkinEditorStore();
    try
    {
        Check(store.Load(file) && store.Saved.Count == 0, "Start without creating preferences");
        Check(!File.Exists(file), "No automatic write");
        string current = file;
        int writes = 0;
        var session = new SkinEditorSession(() => current, (_, _) => { writes++; throw new IOException(); });
        session.Load();
        var empty = session.Begin()!;
        Check(session.Commit(empty) && writes == 0, "Unchanged layout needs no write");
        File.WriteAllText(file, "{}");
        Check(!session.Commit(empty), "Reject stale unchanged draft");
        File.Delete(file);
        var editing = session.Begin()!;
        Check(editing.Set(key, left.Offset), "Edit the active draft");
        Check(!session.Commit(empty), "Reject superseded draft");
        current = file + ".moved";
        session.Load();
        Check(!session.Commit(editing) && writes == 0, "Moved root rejects pending edits");
        current = file;
        Check(!session.Commit(editing) && writes == 1 && session.Saved.Count == 0,
            "Failed layout write preserves snapshot");
        Check(session.Draft == editing && editing.CanUndo, "Failed write retains draft and undo");
        session.End();
        Check(session.Draft == null && !session.Commit(editing) && writes == 1, "Closing invalidates late save");
        Check(!store.Save(file, model, (_, _) => throw new IOException()) && store.Saved.Count == 0,
            "Write failure leaves saved state unchanged");
        Check(store.Save(file, model, File.WriteAllText) && store.Saved.Count == model.Count, "Save");
        var second = new SkinEditorStore();
        Check(second.Load(file) && second.Saved.Get(key) == left.Offset && !second.Saved.CanUndo, "Load a fresh session");
        Check(!second.Save(file + ".old", model, File.WriteAllText), "Data directory changed");
        File.WriteAllText(file, "{}");
        Check(!second.Save(file, model, File.WriteAllText) && File.ReadAllText(file) == "{}", "External change preserved");
        Check(!second.Load(file, refresh: true) && !second.Save(file, draft, File.WriteAllText), "Do not overwrite unknown format");
    }
    finally { File.Delete(file); }
}

var random = new Random(232);
for (int i = 0; i < 1000; i++)
{
    var dx = random.Next(-200, 1050);
    var dy = random.Next(-200, 750);
    if (!SkinEditorGeometry.Place(box, area, dx, dy, random.NextDouble() * 3, [peer], i % 2 == 0, out var result)) continue;
    if (!area.Covers(result.Frame) || result.Frame.Overlaps(peer) || !result.Offset.Valid)
        throw new InvalidOperationException("Unsafe result");
}
Console.WriteLine($"{checks} layout checks and 1000 deterministic pointer positions passed.");
SkinEditorKey InvalidKey() => key with { Slot = "../other" };
