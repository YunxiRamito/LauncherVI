namespace LauncherVI;

// The preview has a launcher-owned pause toggle. The official film uses
// native controls, so only undo a pause issued by the shell itself.
internal sealed class MultiplayerPlayback
{
    private bool _resumeWhenVisible;
    internal bool Paused { get; private set; }

    internal bool Preview(bool visible, bool toggle)
    {
        if (toggle && visible) Paused = !Paused;
        return visible && !Paused;
    }

    // A null result leaves the transport controls alone.
    internal bool? Official(bool visible, bool reduceMotion, bool playing)
    {
        if (reduceMotion)
        {
            _resumeWhenVisible = false;
            return false;
        }
        if (!visible && playing)
        {
            _resumeWhenVisible = true;
            return false;
        }
        if (!visible || !_resumeWhenVisible) return null;
        _resumeWhenVisible = false;
        return true;
    }
}
