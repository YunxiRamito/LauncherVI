namespace LauncherVI;

// The window supplies only the receiving scopes. Store and deployment services keep
// their existing bindings, independent of whether a settings view is attached.
internal sealed record WorkshopReceivers(ModuleLifetime Mod, ModuleLifetime Plugin, ModuleLifetime Update,
    ModuleLifetime Workshop, ModuleLifetime Widgets);

public sealed partial class SettingsPane
{
    private bool _workshopBound;
    private readonly ModuleEvent<EventArgs> _pluginsChanged = new();
    internal IModuleNotifications<EventArgs> PluginsChanged => _pluginsChanged;

    private void BindWorkshopNotifications(WorkshopReceivers receivers)
    {
        if (_workshopBound) return;
        _workshopBound = true;
        receivers.Workshop.OnClose("workshop.unbind", () => _workshopBound = false);
        var licenses = new UrsaLicenseSession(receivers.Workshop.Token);
        WorkshopControl.PackLicenses = licenses;
        ModsControl.ReadPackLicense = licenses.PackLicenseLabel;
        receivers.Mod.OnClose("workshop.license-label", () => ModsControl.ReadPackLicense = null);
        WorkshopControl.TransferChanged.Subscribe(receivers.Mod, "workshop.mod-progress", ModsControl.ShowTransfer);
        WorkshopControl.TransferResult.Subscribe(receivers.Mod, "workshop.mod-result", ModsControl.ShowTransferResult);
        WorkshopControl.UpdatesChecked.Subscribe(receivers.Update, "workshop.update-center", ShowWorkshopUpdates);
        WorkshopControl.UpdatesChecked.Subscribe(receivers.Plugin, "workshop.plugin-updates",
            snapshot => PluginsControl.SetUpdates(snapshot.Plugins));
        WorkshopControl.UpdatesChecked.Subscribe(receivers.Mod, "workshop.mod-catalog",
            snapshot => ModsControl.SetCatalog(snapshot.Catalog, snapshot.Mods));
        WorkshopControl.ModUpdateProgressChanged.Subscribe(receivers.Mod, "workshop.mod-update-progress",
            progress => ModsControl.ShowUpdateProgress(progress.Update, progress.Phase, progress.Ratio, progress.Message));
        WorkshopControl.WorkshopCheckFailed.Subscribe(receivers.Update, "workshop.check-failed", ShowWorkshopCheckFailure);
        WorkshopControl.ModsChanged.Subscribe(receivers.Mod, "workshop.mods", _ => ModsControl.Refresh());
        WorkshopControl.PluginsChanged.Subscribe(receivers.Plugin, "workshop.plugins", _ => PluginsControl.Refresh());
        WorkshopControl.PluginsChanged.Subscribe(receivers.Plugin, "workshop.plugin-views", RefreshPluginViews);

        // The plugin and Mod management panes still raise native events. Adapt each once
        // and keep the originating pane out of the refresh path to avoid feedback loops.
        void RefreshPluginViews(EventArgs args)
        {
            receivers.Widgets.TryRun("plugins.widget-list", RebuildPluginWidgetsList);
            receivers.Mod.TryRun("plugins.companions", ModsControl.RefreshCompanions);
            _pluginsChanged.Publish(args);
        }
        void PluginSettingsChanged(object? sender, EventArgs args) =>
            receivers.Plugin.TryRun("plugins.notify", () =>
            {
                receivers.Workshop.TryRun("plugins.workshop", WorkshopControl.RefreshLocalStateIfLoaded);
                RefreshPluginViews(args);
            });
        void ModSettingsChanged(object? sender, EventArgs args) =>
            receivers.Workshop.TryRun("mods.workshop", WorkshopControl.RefreshLocalStateIfLoaded);
        void WidgetChanged(object? sender, EventArgs args) =>
            receivers.Widgets.TryRun("widgets.notify-plugins", () => _pluginsChanged.Publish(args));

        PluginsControl.PluginsChanged += PluginSettingsChanged;
        receivers.Plugin.OnClose("plugins.settings", () => PluginsControl.PluginsChanged -= PluginSettingsChanged);
        ModsControl.ModsChanged += ModSettingsChanged;
        receivers.Mod.OnClose("mods.settings", () => ModsControl.ModsChanged -= ModSettingsChanged);
        DanmakuWidgetChanged += WidgetChanged;
        receivers.Widgets.OnClose("widgets.danmaku", () => DanmakuWidgetChanged -= WidgetChanged);
    }
}
