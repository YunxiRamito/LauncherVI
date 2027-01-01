using LauncherVI;
using LauncherVI.Engine;
using Store = LauncherVI.LauncherWallpaperStore;
using Library = LauncherVI.LauncherWallpaperEngine;

int passed = 0;
void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {++passed} {name}");
}

{
    var session = new WallpaperAccentSession();
    var pending = new TaskCompletionSource<string?>();
    var source = new ActiveWallpaper("test", default, "first", "", "", "", "", 0, 30, "");
    void Apply(string hex) => session.Set(hex);
    var old = session.SyncAsync(source, (_, _) => pending.Task, Apply, default);
    session.Invalidate();
    Apply("#112233");
    pending.SetResult("#ffffff");
    await old;
    await session.SyncAsync(source, (_, _) => throw new Exception("duplicate source"), Apply, default);
    Check(session.Color == "#112233", "renderer wins over delayed extraction");
    await session.SyncAsync(source with { MainPath = "second" }, (_, _) => Task.FromResult<string?>(null), Apply, default);
    Check(session.Color == null, "new wallpaper never inherits stale accent");
}
string root = LauncherPaths.DataDir;
try
{
    Check(HiddenVisualPolicy.Select(gameRunning: true, minimized: true, inTray: false) == VisualRelease.Game,
        "taskbar minimization during play releases only rebuildable visuals");
    Check(HiddenVisualPolicy.Select(true, true, true) == VisualRelease.Game &&
        HiddenVisualPolicy.Select(true, false, true) == VisualRelease.Game,
        "a game in the tray never requests aggressive collection");
    Check(HiddenVisualPolicy.Select(true, false, false) == VisualRelease.None,
        "switching back during play cancels the pending trim");
    Check(HiddenVisualPolicy.Select(false, true, false) == VisualRelease.None &&
        HiddenVisualPolicy.Select(false, true, true) == VisualRelease.Tray,
        "game exit restores ordinary taskbar and tray behavior");
    Check(!HiddenVisualPolicy.NeedsRenderer(visible: false, gameRunning: true, hasPoster: false) &&
        !HiddenVisualPolicy.NeedsRenderer(false, false, true),
        "hidden or unpainted shell defers renderer recreation");
    Check(!HiddenVisualPolicy.NeedsRenderer(true, true, true) && HiddenVisualPolicy.NeedsRenderer(true, true, false),
        "during play restore a posterless video frame but reuse an existing poster");
    Check(HiddenVisualPolicy.NeedsRenderer(true, false, true) && HiddenVisualPolicy.NeedsRenderer(true, false, false),
        "a visible shell resumes dynamic wallpaper after the last game exits");

    string outside = Path.Combine(root, "input.png");
    File.WriteAllBytes(outside, Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAACXBIWXMAAAABAAAAAQBPJcTWAAAAEElEQVR4nGNgGAWjYBTAAAADEAABPywr7AAAAABJRU5ErkJggg=="));
    var importer = new WallpaperImport();
    foreach (var mode in new[] { "dismiss", "stale", "cancel", "missing", "close", "reject", "preview" })
    {
        using var stop = new CancellationTokenSource();
        int started = 0, applied = 0, errors = 0, checks = 0;
        bool current = true;
        await importer.RunAsync(() =>
        {
            var nested = importer.RunAsync(() => throw new Exception("nested picker"), () => true,
                () => { }, _ => false, _ => { }, default);
            Check(nested.IsCompletedSuccessfully, "nested import suppressed " + mode);
            if (mode == "stale") current = false;
            return mode switch { "dismiss" => null, "missing" => outside + ".missing", _ => outside };
        }, () => current && (mode != "close" || ++checks < 4), () =>
        {
            started++;
            if (mode == "cancel") stop.Cancel();
        }, _ => { applied++; return mode == "preview"; }, _ => errors++, stop.Token);
        int copies = Directory.Exists(Store.WallpapersDir) ? Directory.GetFiles(Store.WallpapersDir).Length : 0;
        Check(started == (mode is "dismiss" or "stale" ? 0 : 1) &&
            applied == (mode is "preview" or "reject" ? 1 : 0) && errors == (mode == "missing" ? 1 : 0) &&
            copies == (mode == "preview" ? 1 : 0), "import ownership " + mode);
    }
    Store.RemoveImportedCopy(Path.GetFileName(Directory.GetFiles(Store.WallpapersDir).Single()));
    var first = await Store.ImportCustomFileAsync(outside);
    var prefs = new LauncherAppearanceSettings("custom", first.StoredFileName, 98, 50, "unknown");
    var active = await Store.ResolveActiveAsync(prefs, CancellationToken.None)
        ?? throw new InvalidOperationException("custom image could not be resolved");
    Check(active is { Kind: WallpaperMediaKind.Image, DimPercent: 80, Fps: 60, Fit: "stretch" }, "image and bounds");
    var adjusted = active.WithOptions(prefs with { WallpaperDimPercent = -5, WallpaperFps = 18, WallpaperFit = "contain" });
    Check(adjusted is { DimPercent: 0, Fps: 15, Fit: "contain" } && adjusted.MainPath == active.MainPath,
        "latest options apply to an asynchronously resolved source");
    File.SetLastWriteTimeUtc(active.MainPath, active.CustomWriteTimeUtc.AddMinutes(-1));
    var replaced = await Store.ResolveActiveAsync(prefs, CancellationToken.None);
    Check(replaced is not null && replaced.CustomWriteTimeUtc != active.CustomWriteTimeUtc,
        "same-path custom replacement can recover from a failed decode");
    try
    {
        await Store.ResolveActiveAsync(prefs, new CancellationToken(canceled: true));
        throw new InvalidOperationException("canceled resolution was executed");
    }
    catch (OperationCanceledException) { }
    Check(Store.ResolveActive(prefs with { WallpaperSource = "../input.png" }) is null, "relative path restricted to imports");
    Check(Store.ResolveActive(prefs with { WallpaperMode = "none" }) is null, "default has no wallpaper");
    Check(Store.ResolveActive(prefs with { WallpaperMode = "material" }) is null, "material ignores stale imported media");
    Check(Store.ResolveActive(prefs with { WallpaperMode = "unknown" }) is null, "unknown modes cannot load media");
    string unrelated = Path.Combine(Store.WallpapersDir, "custom-family.jpg");
    File.WriteAllBytes(unrelated, [7]);
    string video = Path.Combine(root, "sample.mp4");
    File.WriteAllBytes(video, []);
    try { await Store.ImportCustomFileAsync(video); throw new Exception("empty import accepted"); }
    catch (InvalidDataException) { }
    Check(Store.ResolveActive(prefs) != null, "invalid replacement preserves previous selection");
    foreach (string name in new[] { "broken.png", "broken.mp4" })
    {
        string broken = Path.Combine(root, name);
        File.WriteAllBytes(broken, [1, 2, 3]);
        try { await Store.ImportCustomFileAsync(broken); throw new Exception("undecodable import accepted"); }
        catch (InvalidDataException) { }
        Check(Store.ResolveActive(prefs) != null && File.Exists(broken) && Directory.GetFiles(Store.WallpapersDir).Length == 2,
            "decode failure preserves previous selection and cleans only the new copy " + name);
    }
    // Video decoding is platform-owned and covered by app smoke validation.
    Check(Store.ResolveActive(prefs) != null, "image remains selected after decode checks");
    string dir = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
    string project = Path.Combine(dir, "project.json");
    File.WriteAllText(project, """{"type":"image","file":"../input.png"}""");
    Check(Library.TryReadProject(dir) is null, "external project asset ignored");
    string preview = Path.Combine(dir, "preview.jpg");
    File.WriteAllBytes(preview, [2]);
    foreach (var (file, type) in new[] { ("scene.pkg", WallpaperMediaKind.Scene), ("index.html", WallpaperMediaKind.Web),
        ("movie.webm", WallpaperMediaKind.Video), ("cover.webp", WallpaperMediaKind.Image) })
    {
        File.WriteAllText(project, $$"""{"type":"{{type.ToString().ToLowerInvariant()}}","file":"{{file}}","preview":"preview.jpg"}""");
        string asset = Path.Combine(dir, file);
        File.WriteAllBytes(asset, [1]);
        var item = Library.TryReadProject(dir);
        Check(item?.Kind == type && item.MainPath == asset, $"local {type} metadata");
        foreach (var (fit, posterFit) in new[] { ("stretch", "cover"), ("cover", "cover"), ("contain", "contain") })
        {
            var wallpaper = await Store.ResolveActiveAsync(
                prefs with { WallpaperMode = "we", WallpaperSource = dir, WallpaperFit = fit }, CancellationToken.None);
            Check(wallpaper is not null && wallpaper.Kind == type && wallpaper.PreviewPath == preview &&
                wallpaper.Fit == fit && wallpaper.FallbackFit == (type == WallpaperMediaKind.Image ? fit : posterFit),
                $"{type} {fit}: preserve renderer fit and size the fallback image independently");
        }
        File.Delete(asset);
    }
    File.WriteAllText(project, "invalid");
    Check(Library.TryReadProject(dir) == null, "corrupt metadata ignored");
}
finally { Directory.Delete(root, recursive: true); }

namespace LauncherVI
{
    internal sealed record LauncherAppearanceSettings(string WallpaperMode, string WallpaperSource,
        int WallpaperDimPercent, int WallpaperFps, string WallpaperFit, string? WallpaperTitle = null);
    internal static class LauncherAppearanceFile
    {
        internal static string FilePath() => Path.Combine(LauncherPaths.DataDir, "appearance.json");
    }
}

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static readonly string DataDir = Directory.CreateTempSubdirectory("launcher-wallpaper-").FullName;
    }
    internal static class LauncherLog { internal static void Write(string area, string message) { } }
}
