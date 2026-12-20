using LauncherVI;
using static LauncherVI.WorkshopDllIssue;

internal static class WorkshopModConflictChecks
{
    internal static void Run(string testRoot)
    {
        static void Assert(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
        }

        string root = Path.Combine(testRoot, "conflicts");
        var first = new ModTargetBuild("gamingwithhomie/larp", "1.0", "build-a", Path.Combine(root, "one"), "larp.exe");
        var second = first with { Version = "2.0", BuildId = "build-b", Directory = Path.Combine(root, "two") };
        Directory.CreateDirectory(first.Directory);
        Directory.CreateDirectory(second.Directory);
        var incoming = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"id":"sample.new","kind":"mod","packageMode":"mod-package",
              "installLayout":"proxy-root","proxyFiles":["WINMM.dll"]}]}
            """).Items.Single();
        string path = Path.Combine(first.Directory, "winmm.dll");
        File.WriteAllText(path, "known file");
        string digest = LauncherWorkshopStore.ComputeFileSha256(path);
        WorkshopInstalledRecord Owner(string id, string file) => new()
        {
            Kind = "mod", Id = id, TargetRepo = first.Repo, InstalledPath = first.Directory, Files = [file],
            InstallLayout = "proxy-root", ProxyFiles = [file], FileHashes = new(StringComparer.OrdinalIgnoreCase) { [file] = digest },
        };
        var rec = Owner("sample.current", "winmm.dll");
        Assert(WorkshopModConflict.Find(incoming, first, [rec]) is { Issue: Occupied, CanManage: true }, "Case-insensitive collision");
        Assert(WorkshopModConflict.Find(incoming, second, [rec]) is null, "Must ignore another build folder");
        Assert(WorkshopModConflict.Find(incoming with { InstallLayout = "mods-dir" }, first, [rec]) is null, "Not a root proxy");
        Assert(WorkshopModConflict.Find(incoming with { Id = rec.Id }, first, [rec]) is null, "Same owner update");
        Assert(WorkshopModConflict.Find(incoming, first, []) is { Issue: Unverified, CanManage: false }, "Untracked DLL");
        Assert(WorkshopModConflict.Find(incoming, first, [rec, rec]) is { Issue: Unverified, CanManage: false }, "Ambiguous owner");
        File.WriteAllText(path, "changed file");
        Assert(WorkshopModConflict.Find(incoming, first, [rec]) is { Issue: Changed, CanManage: false }, "Hash mismatch");
        File.WriteAllText(path, "known file");
        File.Move(path, path + ".disabled");
        rec.Enabled = false;
        rec.DisabledFiles = ["winmm.dll.disabled"];
        Assert(WorkshopModConflict.Find(incoming, first, [rec]) is { Issue: Occupied, CanManage: true }, "Disabled DLL");
        var plan = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        Assert(WorkshopModConflict.Find(incoming, second, [rec], plan) is null &&
            WorkshopModConflict.Find(incoming with { Id = "dep" }, second, [rec], plan)?.Issue == SamePlan, "Conflicting dependency");

        var xbox = incoming with { Id = "community.larp-xbox-trigger", ProxyFiles = ["SDL3.dll"] };
        Assert(WorkshopModConflict.Find(xbox, first, [rec])?.Issue == Unsupported, "Missing runner");
        File.WriteAllText(Path.Combine(first.Directory, "larp.exe"), "mock");
        Assert(WorkshopModConflict.Find(xbox, first, [rec])?.Issue == OriginalSdlRequired, "Missing original SDL");
        string sdlPath = Path.Combine(first.Directory, "SDL3.dll");
        File.WriteAllText(sdlPath, "known file");
        var sdl = Owner("sample.controller", "sdl3.dll");
        Assert(WorkshopModConflict.Find(xbox, first, [sdl]) is { Issue: Occupied, CanManage: true }, "Other SDL owner");
        Assert(File.ReadAllText(path + ".disabled") == "known file" && File.ReadAllText(sdlPath) == "known file", "Read-only checks");
    }
}
