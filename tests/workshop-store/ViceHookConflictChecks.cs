using System.IO.Compression;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class ViceHookConflictChecks
{
    internal static void Run(string root)
    {
        static void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }

        string dir = Directory.CreateDirectory(Path.Combine(root, "vicehook-conflicts")).FullName;
        var reg = new LauncherWorkshopRegistry(Path.Combine(dir, "mods.json"));
        string old = Directory.CreateDirectory(Path.Combine(dir, "v1")).FullName;
        string next = Directory.CreateDirectory(Path.Combine(dir, "v2")).FullName;
        var target = new ModTargetBuild("demo/hook", "v1", "default", old, "game.exe");
        var build = new InstalledBuild { Repo = target.Repo, Version = "v2", BuildId = "default",
            Directory = next, FileName = "game.exe" };
        string zip = Path.Combine(dir, "legacy.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var file in new[] { "mods/other.asi", "mods/ViceHook.dll" })
            {
                using var entry = archive.CreateEntry(file).Open();
                entry.Write("sample"u8);
            }
        }
        bool Import() => LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: reg,
            runningProcessChecker: _ => null).Ok;
        bool Toggle(string id, bool enable) => LauncherWorkshopStore.SetModEnabled(
            reg.Load().Single(r => r.InstalledPath == old && r.Id == id), enable, reg, _ => null).Ok;
        bool Migrate() => LauncherWorkshopStore.MigrateModsOnRepoUpgrade(build, reg, _ => null).MigratedCount == 1;

        string core = Path.Combine(Directory.CreateDirectory(Path.Combine(old, "bin/vise")).FullName, "vise_core.dll");
        File.WriteAllText(core, "core");
        Require(!Import() && !Directory.Exists(Path.Combine(old, "mods")) && reg.Load().Count == 0,
            "a legacy bundle installed beside VISE or wrote its sibling before checking the loader");
        File.Move(core, core + ".disabled");
        Require(Import(), "an inactive VISE core blocked the standalone loader");
        string hookId = reg.Load().Single().Id;
        string newCore = Path.Combine(next, "vise_core.dll");
        string newHook = Path.Combine(next, "mods/ViceHook.dll");
        File.WriteAllText(newCore, "core");
        Require(!Migrate() && !Directory.Exists(Path.Combine(next, "mods")), "migration bypassed the loader check");
        File.Delete(newCore);
        Require(Migrate() && File.Exists(newHook), "standalone migration failed without VISE");
        File.Delete(newHook);
        File.WriteAllText(newCore, "core");
        Require(!Migrate() && !File.Exists(newHook), "repair reactivated a conflicting loader");
        File.Delete(newCore);
        Require(Migrate() && File.Exists(newHook), "standalone repair failed after removing VISE");

        const string vise = "community.vise";
        var runtime = new WorkshopInstalledRecord { Kind = "mod", Id = vise, TargetRepo = target.Repo,
            TargetBuildId = "default", TargetVersion = "v1", InstalledPath = old, Enabled = false,
            Files = ["bin/vise/vise_core.dll", "bin/vise/ViceHook.dll"], InstallLayout = "proxy-root" };
        foreach (string file in runtime.Files)
        {
            string path = Path.Combine(old, file + ".disabled");
            File.WriteAllText(path, "sample");
            runtime.DisabledFiles.Add(file + ".disabled");
            runtime.FileHashes[file] = LauncherWorkshopStore.ComputeFileSha256(path);
        }
        reg.Upsert(runtime);
        Require(!Toggle(vise, true) && !File.Exists(core), "VISE enabled over an active standalone hook");
        Require(Toggle(hookId, false) && Toggle(vise, true) && File.Exists(core), "VISE bridge was mistaken for standalone");
        Require(!Toggle(hookId, true) && File.Exists(Path.Combine(old, "mods/other.asi.disabled")),
            "toggle reactivated a conflicting bundle or partly renamed it");
        Require(Toggle(vise, false), "could not disable VISE");
        string manual = Path.Combine(Directory.CreateDirectory(Path.Combine(old, "bin/mods")).FullName, "ViceHook.dll");
        File.WriteAllText(manual, "manual");
        Require(!Toggle(vise, true) && !File.Exists(core), "missed an untracked bin/mods loader");
        File.Delete(manual);
        Require(Toggle(hookId, true) && Toggle(hookId, true), "failed to switch back or repeat an enable");

        string legacyDir = Directory.CreateDirectory(Path.Combine(dir, "legacy", "mods")).FullName;
        File.WriteAllText(Path.Combine(dir, "legacy", "vise_core.dll"), "manual");
        File.WriteAllText(Path.Combine(legacyDir, "ViceHook.dll.disabled"), "legacy");
        var legacy = new WorkshopInstalledRecord { Kind = "mod", Id = "legacy", TargetRepo = target.Repo,
            InstalledPath = legacyDir, Enabled = false, Files = ["ViceHook.dll"], DisabledFiles = ["ViceHook.dll.disabled"] };
        reg.Upsert(legacy);
        var toggle = LauncherWorkshopStore.SetModEnabled(reg.Load().Single(r => r.Id == "legacy"), true, reg, _ => null);
        Require(!toggle.Ok && toggle.Message.Contains("ViceHook"), "a v1 mods/ ledger missed the parent VISE core");
    }
}
