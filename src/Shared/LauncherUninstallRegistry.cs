using System.IO;
using System.Security;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

/// <summary>
/// 热更新只替换安装目录里的启动器文件，不会重跑 Inno Setup，因此 Windows「应用和功能」里的
/// <c>DisplayVersion</c> 会停留在当初安装器写入的旧版本号。启动时按本机安装目录核对并同步它，
/// 仅在精确匹配 Launcher VI 的 Inno Setup AppId 且 <c>InstallLocation</c> 指向当前运行目录时写入。
/// </summary>
internal static class LauncherUninstallRegistry
{
    // Keep both product identities in sync with bootstrap/installer/installer.iss.
#if LAUNCHER_PREVIEW
    internal const string UninstallSubKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{96350D70-841F-41AE-95D7-020230C7BCA5}_is1";
#else
    internal const string UninstallSubKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E4A1D2C-5F3B-4C7E-9A16-2B0D7C41E5A9}_is1";
#endif

    internal static bool ShouldUpdateDisplayVersion(
        string? registeredInstallLocation,
        string? currentAppDir,
        string? registeredDisplayVersion,
        string? targetDisplayVersion)
    {
        if (string.IsNullOrWhiteSpace(targetDisplayVersion)
            || string.IsNullOrWhiteSpace(registeredInstallLocation)
            || string.IsNullOrWhiteSpace(currentAppDir))
            return false;

        string target = targetDisplayVersion.Trim();
        if (string.Equals(registeredDisplayVersion?.Trim(), target, StringComparison.Ordinal))
            return false;

        string? normalizedRegistered = NormalizeDirectory(registeredInstallLocation);
        string? normalizedCurrent = NormalizeDirectory(currentAppDir);
        if (normalizedRegistered is null || normalizedCurrent is null)
            return false;

        return string.Equals(normalizedRegistered, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
    }

    internal static void SyncDisplayVersion(string? displayVersion = null, string? currentAppDir = null)
    {
        if (!OperatingSystem.IsWindows())
            return;

        string target = string.IsNullOrWhiteSpace(displayVersion)
            ? LauncherBuildInfo.DisplayVersion
            : displayVersion.Trim();
        string appDir = string.IsNullOrWhiteSpace(currentAppDir)
            ? AppContext.BaseDirectory
            : currentAppDir;

        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(appDir))
            return;

        // 默认每用户安装落在 HKCU；用户若选过全机器安装则落在 HKLM（无管理员权限时静默跳过）。
        if (TrySyncHive(Registry.CurrentUser, appDir, target))
            return;
        TrySyncHive(Registry.LocalMachine, appDir, target);
    }

    private static bool TrySyncHive(RegistryKey hive, string currentAppDir, string targetDisplayVersion)
    {
        try
        {
            string? registeredInstallLocation;
            string? registeredDisplayVersion;
            using (RegistryKey? readKey = hive.OpenSubKey(UninstallSubKey, writable: false))
            {
                if (readKey is null)
                    return false;
                registeredInstallLocation = readKey.GetValue("InstallLocation") as string;
                registeredDisplayVersion = readKey.GetValue("DisplayVersion") as string;
            }

            if (!ShouldUpdateDisplayVersion(registeredInstallLocation, currentAppDir,
                    registeredDisplayVersion, targetDisplayVersion))
                return false;

            using RegistryKey? writeKey = hive.OpenSubKey(UninstallSubKey, writable: true);
            if (writeKey is null)
                return false;

            writeKey.SetValue("DisplayVersion", targetDisplayVersion, RegistryValueKind.String);
            LauncherLog.Write("startup",
                $"已同步系统卸载列表版本号：{(string.IsNullOrWhiteSpace(registeredDisplayVersion) ? "（空）" : registeredDisplayVersion.Trim())} → {targetDisplayVersion}");
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException
                                          or IOException or ArgumentException)
        {
            return false;
        }
    }

    private static string? NormalizeDirectory(string path)
    {
        try
        {
            string trimmed = path.Trim().Trim('"');
            if (trimmed.Length == 0)
                return null;
            string full = Path.GetFullPath(trimmed);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
