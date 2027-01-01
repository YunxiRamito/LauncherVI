namespace LauncherVI;

internal static class PluginRescan
{
    internal static void Run(ModuleManager modules, Func<int> scan, Action surface, Action overlays, Action<int> report)
    {
        modules.Plugin.TryRun("plugins.scan", () =>
        {
            int added = scan();
            if (added == 0) return;
            modules.Plugin.TryRun("plugins.home-surface", surface);
            modules.Widgets.TryRun("plugins.overlays", overlays);
            modules.Plugin.TryRun("plugins.summary", () => report(added));
        });
    }
}
