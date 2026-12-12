namespace LauncherVI.Engine;

/// <summary>
/// Where the "UI settings" files live, and how to read them while they are moving.
///
/// <c>appearance.json</c> and <c>connection.json</c> were pinned to
/// <c>%LOCALAPPDATA%\Ramirinko\LauncherVI</c>, which means "migrate the data directory" never
/// carried them along. The plan (docs/settings-consolidation-plan.md) moves them under
/// <see cref="LauncherPaths.DataDir"/> in three steps.
///
/// <para><b>This is step 1</b>: reads prefer the new location and fall back to the old one;
/// writes stay where they were. Nothing moves yet, so no user data is touched — the code just
/// becomes able to read a consolidated layout before anything writes it.</para>
/// </summary>
internal static class LauncherSettingsPaths
{
    /// <summary>The consolidated location under the data directory.</summary>
    internal static string Current(string fileName) => Path.Combine(LauncherPaths.DataDir, fileName);

    /// <summary>
    /// Read path for <paramref name="fileName"/>: new location first, old location second.
    ///
    /// Callers must keep their own environment-variable override working (isolated test runs set
    /// it): when the override is present it wins outright and no fallback is attempted.
    /// </summary>
    internal static string ForRead(string fileName, string? environmentOverride, Func<string> legacyPath)
    {
        if (!string.IsNullOrEmpty(environmentOverride))
            return legacyPath();

        string current = Current(fileName);
        return File.Exists(current) ? current : legacyPath();
    }
}
