using System.Runtime.CompilerServices;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherVI;

// Minimized windows keep their elements loaded. Associate each content root with
// its own visibility source without retaining the window or requiring a specific App.
internal static class LoopingMotion
{
    private static readonly ConditionalWeakTable<UIElement, IHostWindowState> Hosts = new();

    internal static void Register(UIElement root, IHostWindowState host) => Hosts.Add(root, host);

    internal static void Track(FrameworkElement element, Action<bool> setVisible)
    {
        IHostWindowState? host = null;
        void Changed(object? sender, bool minimized) => setVisible(!minimized);
        void Detach()
        {
            if (host is not null) host.MinimizedChanged -= Changed;
            host = null;
        }

        element.Loaded += (_, _) =>
        {
            Detach();
            if (element.XamlRoot?.Content is { } root && Hosts.TryGetValue(root, out host))
                host.MinimizedChanged += Changed;
            setVisible(host?.IsMinimized != true);
        };
        element.Unloaded += (_, _) =>
        {
            Detach();
            setVisible(false);
        };
    }
}
