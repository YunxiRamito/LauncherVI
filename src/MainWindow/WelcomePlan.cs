namespace LauncherVI;

// Stable topic IDs survive normal version updates. Add a new ID only for new content.
internal readonly record struct WelcomePlan(bool Theme, bool Danmaku, bool Scout, bool Directory)
{
    internal bool Any => Theme || Danmaku || Scout || Directory;

    internal static WelcomePlan Create(HashSet<string> seen, bool firstRun, bool themeAvailable,
        bool themeUsed, string consent)
    {
        // Earlier launchers had no visit flag. Preserve evidence even after a theme is removed.
        if (themeUsed) seen.Add("theme");
        if (consent is "accepted" or "declined") seen.Add("scout");
        return new(
            (firstRun || themeAvailable) && !seen.Contains("theme"),
            firstRun && !seen.Contains("danmaku"),
            !seen.Contains("scout") && consent == "unset",
            firstRun && !seen.Contains("directory"));
    }

    internal void Complete(HashSet<string> seen)
    {
        // Explicitly skipping dismisses the remaining topics without granting consent.
        if (Theme) seen.Add("theme");
        if (Danmaku) seen.Add("danmaku");
        if (Scout) seen.Add("scout");
        if (Directory) seen.Add("directory");
    }
}
