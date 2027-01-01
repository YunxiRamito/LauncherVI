namespace LauncherVI;

// Owned by one window. Windows on the same UI thread share only the dialog queue.
internal sealed class WindowChromeState(SemaphoreSlim dialogs)
{
    internal SemaphoreSlim Dialogs { get; } = dialogs;
    internal bool? Rounded { get; private set; }
    internal double? Radius { get; private set; }

    internal void Set(bool? rounded, double? radius) => (Rounded, Radius) = (rounded, radius);
    internal double Resolve(bool fallback, double design) =>
        (Rounded ?? fallback) ? Radius ?? design : 0;
}
