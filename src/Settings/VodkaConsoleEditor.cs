using LauncherVI.Engine;

namespace LauncherVI;

// Both menus use the same two-file edit and restore the previous selection on failure.
internal static class VodkaConsoleEditor
{
    private static readonly VodkaConsolePreset Session = new();

    internal static bool TrySave(string repo, PortLaunchProfile profile, PortProfileOption option,
        string selected, string? installDir, ref PortIniDocument? ini, out string error)
    {
        var settings = LauncherRuntime.Settings;
        string? previous = settings.GetPortProfileValue(repo, option.Key);
        bool SaveConsole(string console)
        {
            settings.SetPortProfileValue(repo, option.Key, console == option.DefaultValue ? null : console);
            if (LauncherSettingsStore.Save(settings)) return true;
            settings.SetPortProfileValue(repo, option.Key, previous);
            return false;
        }

        string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: installDir);
        return Session.TrySave(profile, path, previous ?? option.DefaultValue, selected,
            LauncherGpuVendors.Detect() == LauncherRepositoryBrands.Nvidia, SaveConsole, ref ini, out error);
    }
}
