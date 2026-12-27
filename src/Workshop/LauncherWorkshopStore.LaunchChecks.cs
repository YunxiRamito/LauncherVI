using System.Globalization;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    // Best effort only. Reuse the installer's build matching, VISE detection and transitive
    // dependency rules. No catalog fetch, migration, hashing or automatic repair on launch.
    internal static string? LaunchModWarning(ModTargetBuild build, string language, string dependencyFormat,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (HasStandaloneViceHook(build.Directory) && ViseCoreElsewhere(build.Directory, null, includeDisabled: false))
            return LoaderConflictMessage(language);

        var registry = LauncherWorkshopRegistry.Default();
        var gate = LauncherWorkshopRegistry.MutationGate;
        if (!Monitor.TryEnter(gate)) return null;
        List<WorkshopInstalledRecord> records;
        try { records = registry.ReadInventory(); }
        finally { Monitor.Exit(gate); }

        var checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in records)
        {
            token.ThrowIfCancellationRequested();
            if (!mod.Enabled || !MatchesTargetBuild(mod, build)) continue;
            foreach (string id in Requires(mod))
            {
                token.ThrowIfCancellationRequested();
                if (checkedIds.Contains(id) || !IsRecordPresentOnDisk(mod)) continue;
                if (MissingDependency(records, build, mod.Id, [id]) is { } missing)
                    return string.Format(CultureInfo.CurrentCulture, dependencyFormat,
                        CleanName(mod.EffectiveDisplayName), CleanName(missing));
                checkedIds.Add(id);
            }
        }
        return null;

        static string CleanName(string name) =>
            new(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                .Take(80).ToArray());
    }
}
