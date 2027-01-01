using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

// Only inspect the effective launch plan. The profile editor may have saved values that
// were superseded by the contract, recovery or a one-shot override.
internal static class LaunchPreflight
{
    internal enum Space { Unknown, Normal, Low, Critical }

    internal static Space DiskSpace(long available) => available switch
    {
        < 0 => Space.Unknown,
        < 256L * 1024 * 1024 => Space.Critical,
        < 2L * 1024 * 1024 * 1024 => Space.Low,
        _ => Space.Normal,
    };

    // ResolveShaderCacheDir may redirect the cache to a different drive. Use the final
    // process environment (including transient overrides), not the launcher's default.
    // Ambiguous, relative or unresolved paths cannot support a reliable disk warning.
    internal static string CacheDirectory(LaunchPlan plan, IEnumerable<string> keys)
    {
        string path = string.Empty;
        foreach (string key in keys)
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;
            var value = plan.Env.LastOrDefault(pair => key.Equals(pair.Key, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)
                || value.IndexOfAny(['{', '}', '%', '\0']) >= 0) return string.Empty;
            if (path.Length > 0 && !path.Equals(value, StringComparison.OrdinalIgnoreCase)) return string.Empty;
            path = value;
        }
        return path;
    }

    internal static Space CheckDisk(string path)
    {
        try
        {
            if (Path.GetPathRoot(path) is { Length: 3 } root)
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Fixed)
                    return DiskSpace(drive.AvailableFreeSpace);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return Space.Unknown;
    }

    internal static bool MissingWorkdir(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return !File.GetAttributes(path).HasFlag(FileAttributes.Directory); }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { return true; }
        // An unreadable directory is not necessarily unusable as the child's working directory.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Use only documented overrides with an unambiguous off value. Never rewrite the saved
    // profile, menu files, argv, DLSS library search paths, or an arbitrary user variable.
    internal static LaunchPlan? WithoutDlss(LaunchPlan plan) => WithoutDlss(plan, out _);

    internal static LaunchPlan? WithoutDlss(LaunchPlan plan, out bool explicitDlss)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in plan.Env) env[pair.Key] = pair.Value;
        bool changed = false;
        bool locked = false;
        string? Effective(string key) => LaunchPlan.ArgumentValue(key, plan.Args) ?? env.GetValueOrDefault(key);

        void Replace(string key, string off, params string[] enabled)
        {
            if (Effective(key) is not { } value || !enabled.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)) return;
            if (LaunchPlan.ArgumentValue(key, plan.Args) != null) { locked = true; return; }
            env[key] = off;
            changed = true;
        }

        Replace("LARP_UPSCALER", "off", "dlss");
        // The generator selects an algorithm, not an enabled state. Leave the preference
        // alone when the multiplier is off or inherited from the game's own settings.
        string? generator = Effective("LARP_FRAME_GENERATOR") ?? Effective("LARP_GENERATOR");
        if (string.Equals(generator?.Trim(), "dlss", StringComparison.OrdinalIgnoreCase))
            Replace("LARP_FRAME_GENERATION", "off", "2x", "3x", "4x", "5x", "6x");
        Replace("LEONIDA_UPSCALE", "off", "dlss");
        Replace("LEONIDA_FRAME_GEN", "0", "2", "3", "4", "5", "6");
        Replace("VICTORY_DLSS", "0", "1");
        Replace("VICTORY_DLSS_FRAMEGEN", "0", "1");
        Replace("VICTORY_DLSS_FG_MULT", "0", "2", "3", "4", "5", "6");
        explicitDlss = locked;
        return changed && !locked ? new LaunchPlan
        {
            Exe = plan.Exe, Workdir = plan.Workdir, Env = env,
            Args = [.. plan.Args], Context = new(plan.Context, plan.Context.Comparer),
            Notes = [.. plan.Notes],
        } : null;
    }
}
