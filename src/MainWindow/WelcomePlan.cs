namespace LauncherVI;

// Stable topic IDs survive normal version updates. Add a new ID only for new content.
internal readonly record struct WelcomePlan(bool Theme, bool Scout, bool Directory)
{
    internal bool Any => Theme || Scout || Directory;

    internal static WelcomePlan Create(HashSet<string> seen, bool firstRun, bool themeAvailable,
        bool themeUsed, string consent, bool themeSupported)
    {
        // Earlier launchers had no visit flag. Preserve evidence even after a theme is removed.
        if (themeUsed) seen.Add("theme");
        if (consent is "accepted" or "declined") seen.Add("scout");
        return new(
            themeSupported && (firstRun || themeAvailable) && !seen.Contains("theme"),
            !seen.Contains("scout") && consent == "unset",
            firstRun && !seen.Contains("directory"));
    }

    internal void Complete(HashSet<string> seen)
    {
        // Explicitly skipping dismisses the remaining topics without granting consent.
        if (Theme) seen.Add("theme");
        if (Scout) seen.Add("scout");
        if (Directory) seen.Add("directory");
    }
}

// Navigation (including a second click on Next with animations off) cannot
// opt in. Only changing the checkbox can arm the explicit confirmation.
internal sealed class WelcomeScoutChoice
{
    internal bool Selected { get; private set; }
    private bool _confirmed;
    private long _allowNextAt;

    // Keep the same double-click guard when the 400 ms page animation is disabled.
    internal void EnterPage(long now)
    {
        _confirmed = false;
        _allowNextAt = now + 400;
    }

    internal void SetSelected(bool selected)
    {
        Selected = selected;
        _confirmed = false;
    }

    internal bool TryContinue(long now)
    {
        if (now < _allowNextAt) return false;
        _confirmed = Selected;
        return true;
    }

    internal bool Accepted(bool completed) => completed && _confirmed && Selected;
}
