using System.IO;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    // Only explicit pickers see this target. It is not a downloaded build and must never
    // enter the repository index, presets, automatic migrations or update selection.
    internal static IReadOnlyList<ModTargetBuild> LoadManualModTargets()
    {
        var builds = LoadDeployedBuilds();
        return CustomModTarget() is { } custom ? [.. builds, custom] : builds;
    }

    // Read-only adapter for the Mods pane's folder selector.
    internal static InstalledBuild? CustomModBuild() => CustomModTarget() is { } target ? new()
    {
        Repo = target.Repo, BuildId = target.BuildId, Directory = target.Directory,
        FileName = target.FileName, Source = "custom"
    } : null;

    private static ModTargetBuild? CustomModTarget()
    {
        try
        {
            string path = CustomModExecutable;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            string full = Path.GetFullPath(path);
            string? drive = Path.GetPathRoot(full);
            string? dir = Path.GetDirectoryName(full);
            string name = Path.GetFileName(full);
            if (drive is not { Length: 3 } || drive[1] != ':' || dir == null || dir == drive ||
                name.Equals(XboxGameFile, StringComparison.OrdinalIgnoreCase) ||
                name.ToLowerInvariant() is "launchervi.exe" or "cmd.exe" or "powershell.exe" or "pwsh.exe" or
                    "wscript.exe" or "cscript.exe" or "rundll32.exe" ||
                LauncherPaths.IsInside(Environment.GetFolderPath(Environment.SpecialFolder.Windows), dir) ||
                LauncherPaths.IsInside(AppContext.BaseDirectory, dir) ||
                LauncherPaths.IsInside(dir, LauncherPaths.DataDir) ||
                (LauncherPaths.IsInside(LauncherPaths.DataDir, dir) &&
                    (!LauncherPaths.IsInside(LauncherPaths.DefaultPortsDir, dir) ||
                     LauncherWorkshopRegistry.SameNormalizedPath(dir, LauncherPaths.DefaultPortsDir))) ||
                LauncherPaths.HasReparsePoint(drive, dir) || !LauncherPaths.TryResolveFileInside(dir, name, out var exe))
                return null;

            // A selected EXE may live in bin/ of an adopted build. Never represent the
            // same deployment twice, even when the registered EXE is missing.
            if (LauncherInstalledBuilds.HasPendingInstall(dir) ||
                (Directory.GetParent(dir) is { } parent && LauncherInstalledBuilds.HasPendingInstall(parent.FullName)) ||
                LauncherInstalledBuilds.ReadForRemoval().Any(b => LauncherPaths.IsInside(b.Directory, dir) ||
                    LauncherPaths.IsInside(dir, b.Directory))) return null;

            var file = new FileInfo(exe);
            if (file.Length == 0) return null;
            // Keep ownership across updates at the same path. Pin the current selection
            // separately so replacing an EXE or adding a loader invalidates a pending plan.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes(exe.ToUpperInvariant()));
            return new(CustomModRepo, "", "custom-" + Convert.ToHexString(key)[..24], dir, name)
            {
                CustomSnapshot = (file.Length, file.LastWriteTimeUtc.Ticks, Directory.Exists(Path.Combine(dir, "DLL_Loader")))
            };
        }
        catch (Exception error) when (InventoryError(error)) { return null; }
    }

    // Filter the display copy only. Keep the old ledger and its files intact when
    // the user switches EXEs; selecting the original EXE restores management.
    internal static List<WorkshopInstalledRecord> VisibleModRecords(List<WorkshopInstalledRecord> records)
    {
        if (!records.Any(r => r.TargetRepo == CustomModRepo)) return records;
        var target = CustomModTarget();
        return records.Where(r => r.TargetRepo != CustomModRepo || target != null && MatchesTargetBuild(r, target)).ToList();
    }

    internal static bool IsCurrentCustomRecord(WorkshopInstalledRecord record) =>
        !string.Equals(record.TargetRepo, CustomModRepo, StringComparison.OrdinalIgnoreCase) ||
        (CustomModTarget() is { } target && MatchesTargetBuild(record, target));

    private static bool CustomLayout(string id, string layout) =>
        layout is LauncherWorkshopCatalogParser.LayoutModsDir or LauncherWorkshopCatalogParser.LayoutAutoLarp &&
        !IsViseRuntime(id) && !IsXboxTrigger(id) && !id.Equals(ViceHookId, StringComparison.OrdinalIgnoreCase) &&
        !id.Equals(EmotesId, StringComparison.OrdinalIgnoreCase) && !NeedsViceHookBridge(id);

    internal static bool SupportsCustomMod(WorkshopItem item) =>
        item.Kind == "mod" && item.PackageMode == "mod-package" && item.Pack == null &&
        CustomLayout(item.Id, item.InstallLayout) && IsCompatibleWorkshopPackage(item);
}
