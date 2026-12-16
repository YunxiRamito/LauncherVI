using LauncherVI.Plugins;

namespace LauncherVI;

internal static class PluginStartupPolicy
{
    internal const string DanmakuId = "com.launcher.danmaku";

    internal static bool IsBundledDanmaku(PluginManifest manifest, string folderName, bool isBuiltIn) =>
        isBuiltIn &&
        string.Equals(manifest.Id, DanmakuId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(folderName, manifest.Id, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(manifest.EntryAssembly, "LauncherV.Danmaku.dll", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldDisable(PluginManifest manifest, string folderName, bool isBuiltIn,
        bool initiallyDisabled, bool listed, bool? explicitChoice, bool settingsReadFailed, bool awaitingWelcome = false)
    {
        // 旧版首次扫描会把所有插件加入禁用列表。只有玩家操作开关才会另存布尔偏好。
        // 仅内置弹幕可忽略旧的自动禁用记录。无法读取偏好时不推断玩家意愿。
        if (IsBundledDanmaku(manifest, folderName, isBuiltIn))
        {
            if (awaitingWelcome)
                return true; // 首次运行等欢迎屏确认后再初始化和联网。
            if (manifest.DefaultEnabled)
                return explicitChoice == false || (explicitChoice is null && settingsReadFailed);
        }

        return initiallyDisabled || listed || (!manifest.DefaultEnabled && explicitChoice != true);
    }
}
