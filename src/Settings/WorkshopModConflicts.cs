using LauncherVI.Engine;

namespace LauncherVI;

internal enum WorkshopDllIssue { Occupied, Changed, Unverified, OriginalSdlRequired, Unsupported, SamePlan }

internal sealed record WorkshopModConflict(
    ModTargetBuild Build, WorkshopItem Incoming, string RelativePath, WorkshopDllIssue Issue,
    WorkshopInstalledRecord? Owner = null, WorkshopItem? Other = null)
{
    internal bool CanManage => Issue == WorkshopDllIssue.Occupied && Owner?.SourceType == "workshop" &&
        LauncherWorkshopStore.MatchesTargetBuild(Owner, Build) &&
        LauncherWorkshopRegistry.SameNormalizedPath(Owner.InstalledPath, Build.Directory);

    // Only declared root proxies are known before download. The store still checks
    // actual staged files at deployment time. Never infer collisions by name alone.
    internal static WorkshopModConflict? Find(WorkshopItem item, ModTargetBuild build,
        IReadOnlyList<WorkshopInstalledRecord> records, Dictionary<string, WorkshopItem>? planned = null)
    {
        if (item.Kind != "mod" || !LauncherWorkshopStore.ShouldUseProxyLayout(item.InstallLayout, build.Repo, build.Directory))
            return null;
        bool xbox = LauncherWorkshopStore.IsXboxTrigger(item.Id);
        string relative = xbox ? "SDL3.dll" : "";
        try
        {
            bool installed = records.Any(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.MatchesTargetBuild(r, build) && LauncherWorkshopStore.IsRecordPresentOnDisk(r));
            if (xbox && installed) return null; // Keep existing installs manageable even on older runners.
            if (xbox && !LauncherWorkshopStore.SupportsXboxTrigger(build))
                return new(build, item, relative, WorkshopDllIssue.Unsupported);
            string prefix = "";
            if (LauncherWorkshopStore.IsViseRuntimePackage(item) &&
                LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out string exe))
            {
                string folder = Path.GetDirectoryName(Path.GetRelativePath(build.Directory, exe)) ?? "";
                if (folder.Length > 0) prefix = folder + "/";
            }
            IReadOnlyList<string> proxies = xbox ? ["SDL3.dll"] : item.EffectiveProxyFiles;
            foreach (string file in proxies.Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                relative = prefix + file;
                if (!LauncherPaths.TryResolveInside(build.Directory, relative, out string path) ||
                    LauncherPaths.HasReparsePoint(build.Directory, Path.GetDirectoryName(path)!))
                    return new(build, item, relative, WorkshopDllIssue.Unverified);
                if (planned is not null && !planned.TryAdd(path, item) &&
                    !planned[path].Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase))
                    return new(build, item, relative, WorkshopDllIssue.SamePlan, Other: planned[path]);
                if (xbox && LauncherWorkshopStore.CanInstallXboxTrigger(build, records)) continue;

                // Both names must remain exclusive: uninstall and re-enable also use the disabled name.
                foreach (string suffix in new[] { LauncherWorkshopStore.DisabledSuffix, "" })
                {
                    string actual = path + suffix;
                    if (!Path.Exists(actual) && new FileInfo(actual).LinkTarget is null) continue;
                    if (!LauncherPaths.TryResolveFileInside(build.Directory, actual, out string resolved))
                        return new(build, item, relative + suffix, WorkshopDllIssue.Unverified);
                    var matches = (from record in records
                                   where record.Kind == "mod" && record.Enabled == (suffix.Length == 0)
                                   from rel in record.Files
                                   where LauncherPaths.TryResolveInside(record.InstalledPath, rel, out string full) &&
                                       full.Equals(path, StringComparison.OrdinalIgnoreCase)
                                   select (record, rel)).Take(2).ToArray();
                    if (matches.Length != 1 ||
                        !matches[0].record.FileHashes.TryGetValue(matches[0].rel.Replace('\\', '/'), out string? hash) ||
                        hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                        return new(build, item, relative + suffix, xbox ? WorkshopDllIssue.OriginalSdlRequired : WorkshopDllIssue.Unverified);
                    var owner = matches[0].record;
                    if (!hash.Equals(LauncherWorkshopStore.ComputeFileSha256(resolved), StringComparison.OrdinalIgnoreCase))
                        return new(build, item, relative + suffix, WorkshopDllIssue.Changed, owner);
                    if (owner.SourceType != "workshop" || !owner.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) ||
                        !LauncherWorkshopStore.MatchesTargetBuild(owner, build))
                        return new(build, item, relative + suffix, WorkshopDllIssue.Occupied, owner);
                }
                if (xbox) return new(build, item, relative, WorkshopDllIssue.OriginalSdlRequired);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(build, item, relative, WorkshopDllIssue.Unverified);
        }
    }
}
