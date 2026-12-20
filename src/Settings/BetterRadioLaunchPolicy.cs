using System;
using System.IO;
using System.Linq;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class BetterRadioLaunchPolicy
{
    internal static bool SupportsNativeMods(BetterRadioBridge.Target build)
    {
        if (!BetterRadioBridge.ValidDirectory(build)) return false;
        try
        {
            // Preview the chosen build, which may differ from the repo's active version.
            // RegisterInstalledPort would change the player's selection.
            var port = new InstalledPort
            {
                Repo = build.Repo,
                Version = build.Version,
                PortDir = build.Directory,
                Exe = build.FileName,
            };
            var settings = LauncherRuntime.Settings;
            var adapter = LauncherRuntime.AdapterFor(build.Repo);
            var version = LauncherRuntime.RepositoryCatalog?.Find(build.Repo)?.Versions.FirstOrDefault(v =>
                string.Equals(v.Name, build.Version, StringComparison.OrdinalIgnoreCase));

            LaunchPlan? plan = version == null ? null : LauncherLaunch.BuildContractLaunchPlan(
                version, settings, port, adapter, out _, applySidecars: false);
            if (plan == null && adapter != null)
                plan = LauncherLaunch.BuildLaunch(adapter, settings, port, LauncherRuntime.GameExePath(),
                    LauncherPrecompile.PortCacheDir(settings, build.Repo), applySidecars: false);

            return plan != null && string.Equals(Path.GetFullPath(plan.Exe), port.ExePath,
                StringComparison.OrdinalIgnoreCase) && AllowsNativeMods(plan);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException
            or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool AllowsNativeMods(LaunchPlan plan)
    {
        // Match LauncherProcess.StartInfo's Windows environment overlay, including explicit empty values.
        const string off = "LARP_NO_MODS";
        const string extra = "LARP_MODS_DIR";
        string? disabled = Environment.GetEnvironmentVariable(off);
        string? directory = Environment.GetEnvironmentVariable(extra);
        foreach (var (key, value) in plan.Env)
        {
            if (key.Equals(off, StringComparison.OrdinalIgnoreCase)) disabled = value;
            if (key.Equals(extra, StringComparison.OrdinalIgnoreCase)) directory = value;
        }
        if (disabled?.Trim() == "1" || !string.IsNullOrEmpty(directory)) return false;

        // Both contract and adapter launchers emit enabled custom settings as --set NAME=VALUE
        // when the runtime accepts that option. Other runtimes receive them through Env above.
        for (int i = 0; i < plan.Args.Count; i++)
        {
            string arg = plan.Args[i];
            string setting;
            if (arg == "--set" && i + 1 < plan.Args.Count) setting = plan.Args[++i];
            else if (arg.StartsWith("--set=", StringComparison.Ordinal)) setting = arg[6..];
            else continue;

            int separator = setting.IndexOf('=');
            if (separator <= 0) continue;
            string key = setting[..separator].Trim();
            string value = setting[(separator + 1)..];
            if (key.Equals(off, StringComparison.OrdinalIgnoreCase) && value.Trim() == "1") return false;
            if (key.Equals(extra, StringComparison.OrdinalIgnoreCase) && value.Length > 0) return false;
        }
        return true;
    }
}
