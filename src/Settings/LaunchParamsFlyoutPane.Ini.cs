using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

// Prepare edits separately from the documents driving the controls. A failed
// edit must not hitch a ride on the next successful save of another option.
internal static class FlyoutIniEdit
{
    internal static bool TrySave(PortLaunchProfile profile, PortProfileOption option, string value,
        string? installDir, ref PortIniDocument? settings, ref ControlsIniDocument? controls, out string error)
    {
        bool isControls = option.Target.Equals("controls-ini", StringComparison.OrdinalIgnoreCase);
        var spec = isControls ? profile.Storage.ControlsIni : profile.Storage.SettingsIni;
        string key = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
        try
        {
            // Resolve once: controls.ini may have fallback paths. Only ENOENT
            // means a new file; the display loader tolerates unreadable INIs.
            string path = isControls
                ? LauncherPortIniStore.ResolveControlsIniPath(profile, installDir: installDir)
                : LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: installDir);
            string content;
            try { content = File.ReadAllText(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { content = ""; }

            string delimiter = spec?.Delimiter is { Length: > 0 } d ? d : " = ";
            PortIniDocument candidate = PortIniDocument.Parse(content, delimiter);
            if (isControls)
            {
                var document = new ControlsIniDocument(path, candidate, spec?.KeysSection ?? "");
                document.SetSetting(key, value, option.Section, option.DefaultValue, spec?.ElideDefault ?? false);
                bool saved = document.TrySaveAtomic(out error);
                controls = saved ? document : new ControlsIniDocument(path,
                    PortIniDocument.Parse(content, delimiter), document.KeysSection);
                return saved;
            }

            string defaultKeyword = option.DefaultValue.Length > 0
                ? option.DefaultValue : spec?.DefaultKeyword ?? "default";
            candidate.SetOrElide(option.Section, key, value, defaultKeyword, spec?.ElideDefault ?? true);
            bool committed = candidate.TrySaveAtomic(path, out error);
            settings = committed ? candidate : PortIniDocument.Parse(content, delimiter);
            return committed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }
}
