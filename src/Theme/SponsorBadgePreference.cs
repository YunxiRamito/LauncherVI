namespace LauncherVI.Plugins;

// The account API saves color and rank tags. Follow is a per-message option,
// so keep the sender's default locally, scoped to the current account.
internal static class SponsorBadgePreference
{
    private static string Key(long uid) => FormattableString.Invariant($"sponsorTagFollowColor.{uid}");

    internal static bool Read(IPluginSettings? settings, long uid) =>
        uid > 0 && settings?.GetFlag(Key(uid)) == true;

    internal static void Save(IPluginSettings settings, long uid, bool follow)
    {
        if (uid <= 0 || Read(settings, uid) == follow) return;
        settings.SetFlag(Key(uid), follow);
        settings.Save();
    }

    internal static bool ShouldSend(bool follow, bool granted, IReadOnlyList<string>? equipped) =>
        follow && granted && (equipped is null || equipped.Contains("sponsor", StringComparer.Ordinal));

    // A null color means the original gold foil. "default" is a distinct danmaku palette.
    internal static string? Color(bool follow, string? color) =>
        !follow ? null : string.IsNullOrWhiteSpace(color) ? "default" : color;
}
