namespace LauncherVI.Plugins;

/// <summary>
/// The three player-controlled switches that gate plugin capabilities.
/// </summary>
internal readonly record struct CapabilityGrants(bool AllowThemeOverrides, bool AllowMods, bool AllowStorage);

/// <summary>
/// One place that answers "may this plugin do X".
///
/// Before this existed the same question was answered in four places with slightly different
/// rules: the facade's switch, the host's <c>CanThemeOverride</c>/<c>CanLoadMods</c>/<c>CanUseStorage</c>,
/// the storage service's captured <c>allowWrite</c> lambda, and one inline check inside
/// <c>RestoreBrushOverrides</c>. They could not drift apart by design, only by accident.
///
/// Rules, in order: free capability → allowed; unknown name → denied; not declared → denied;
/// declared and gated → the player's switch decides.
/// </summary>
internal static class PluginCapabilityPolicy
{
    internal static bool Decide(PluginManifest manifest, string capability, CapabilityGrants grants,
        out string reason)
    {
        reason = string.Empty;
        if (manifest is null)
        {
            reason = "插件清单缺失";
            return false;
        }
        if (string.IsNullOrWhiteSpace(capability))
        {
            reason = "能力名为空";
            return false;
        }

        if (PluginCapabilities.IsFree(capability))
            return true;

        if (!PluginCapabilities.IsKnown(capability))
        {
            reason = $"未知能力 {capability}";
            return false;
        }

        if (!manifest.HasCapability(capability))
        {
            reason = $"清单没有声明 {capability}";
            return false;
        }

        return capability switch
        {
            PluginCapabilities.ThemeOverride when !grants.AllowThemeOverrides
                => Deny("玩家在设置里关掉了「允许插件改主题」", out reason),
            PluginCapabilities.ModsLaunch when !grants.AllowMods
                => Deny("玩家在设置里关掉了「允许插件挂载 Mod」", out reason),
            PluginCapabilities.StorageWrite when !grants.AllowStorage
                => Deny("玩家在设置里关掉了「允许插件写自己的数据目录」", out reason),
            _ => true,
        };
    }

    internal static bool Decide(PluginManifest manifest, string capability, CapabilityGrants grants)
        => Decide(manifest, capability, grants, out _);

    private static bool Deny(string message, out string reason)
    {
        reason = message;
        return false;
    }
}
