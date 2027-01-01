namespace LauncherVI;

// Link the desktop binding method itself. Only the WinUI controls are replaced.
public sealed partial class SettingsPane
{
    private sealed class WorkshopView
    {
        internal UrsaLicenseSession PackLicenses { get; set; } = new();
        internal readonly WorkshopInstallNotifications Installs = new();
        internal readonly WorkshopUpdateNotifications Updates = new();
        internal readonly ModuleEvent<object?> TransferChanged = new();
        internal readonly ModuleEvent<string> TransferResult = new();
        internal IModuleNotifications<WorkshopUpdateSnapshot> UpdatesChecked => Updates.Checked;
        internal IModuleNotifications<string> WorkshopCheckFailed => Updates.Failed;
        internal IModuleNotifications<WorkshopModProgress> ModUpdateProgressChanged => Updates.Progress;
        internal IModuleNotifications<EventArgs> PluginsChanged => Installs.Plugins;
        internal IModuleNotifications<EventArgs> ModsChanged => Installs.Mods;
        internal int Refreshes;
        internal void RefreshLocalStateIfLoaded() { Refreshes++; throw new IOException(); }
    }

    private sealed class LocalView
    {
        internal Func<WorkshopInstalledRecord, string, string>? ReadPackLicense { get; set; }
        internal event EventHandler? PluginsChanged;
        internal event EventHandler? ModsChanged;
        internal int Subscribers => (PluginsChanged?.GetInvocationList().Length ?? 0) + (ModsChanged?.GetInvocationList().Length ?? 0);
        internal int Refreshes, Companions, Catalogs, UpdateLists, Transfers, Results;
        internal EventHandler? PluginCallback => PluginsChanged;
        internal void ChangeMods() => ModsChanged?.Invoke(this, EventArgs.Empty);
        internal void Refresh() { Refreshes++; throw new InvalidOperationException(); }
        internal void RefreshCompanions() => Companions++;
        internal void SetCatalog(IReadOnlyList<WorkshopItem> catalog, IReadOnlyList<WorkshopModUpdate> updates) => Catalogs++;
        internal void SetUpdates(IReadOnlyList<WorkshopPluginUpdate> updates) => UpdateLists++;
        internal void ShowUpdateProgress(WorkshopModUpdate update, ModUpdatePhase phase, double ratio, string message) { }
        internal void ShowTransfer(object? transfer) => Transfers++;
        internal void ShowTransferResult(string result) => Results++;
    }

    private readonly WorkshopView WorkshopControl = new();
    private readonly LocalView PluginsControl = new(), ModsControl = new();
    private event EventHandler? DanmakuWidgetChanged;
    private int _widgetRefreshes, _checks, _errors;
    private void RebuildPluginWidgetsList() { _widgetRefreshes++; throw new InvalidDataException(); }
    private void ShowWorkshopUpdates(WorkshopUpdateSnapshot snapshot) { _checks++; throw new InvalidOperationException(); }
    private void ShowWorkshopCheckFailure(string message) => _errors++;

    internal static void CheckWorkshopInstallNotifications()
    {
        static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException(detail);
        }

        var view = new SettingsPane();
        var changes = view.WorkshopControl.Installs;
        var faults = new List<ModuleFault>();
        using var first = new ModuleManager(faults.Add);
        WorkshopReceivers Receivers(ModuleManager owner) => new(owner.Mod, owner.Plugin, owner.Update, owner.Workshop, owner.Widgets);
        view.BindWorkshopNotifications(Receivers(first));
        var firstLicenses = view.WorkshopControl.PackLicenses;
        view.BindWorkshopNotifications(Receivers(first));
        Require(ReferenceEquals(view.ModsControl.ReadPackLicense?.Target, firstLicenses) &&
            firstLicenses.Lifetime == first.Workshop.Token, "license reader must use the original workshop scope");
        int subscribers = 0, home = 0, completed = 0;
        changes.Plugins.Subscribe(first.Plugin, "second-plugin", _ => subscribers++);
        changes.Mods.Subscribe(first.Mod, "second-mod", _ => subscribers++);
        changes.Themes.Subscribe(first.Theme, "broken-theme", _ => throw new IOException());
        changes.Themes.Subscribe(first.Theme, "second-theme", _ => subscribers++);
        view.PluginsChanged.Subscribe(first.Plugin, "broken-home", _ => throw new InvalidOperationException());
        view.PluginsChanged.Subscribe(first.Mod, "mod-bridge", _ => home++);
        foreach (Action publish in new Action[] { changes.PluginsChanged, changes.ModsChanged, changes.ThemesChanged })
        {
            publish();
            completed++;
        }
        Require(completed == 3 && subscribers == 3 && home == 1 && view.PluginsControl.Refreshes == 1 &&
            view.ModsControl.Refreshes == 1 && view.ModsControl.Companions == 1 && view._widgetRefreshes == 1 &&
            view.WorkshopControl.Refreshes == 0, "a faulty refresh blocked completion or caused feedback");
        Require(faults.Select(f => f.Module).SequenceEqual(
            [ModuleId.Plugin, ModuleId.Widgets, ModuleId.Plugin, ModuleId.Mod, ModuleId.Theme]),
            "installation failures went to the wrong receiver");

        view.WorkshopControl.Updates.CheckAsync(() => Task.FromResult<WorkshopUpdateSnapshot?>(new([], [], [])),
            () => true, interactive: true, () => "unexpected failure").GetAwaiter().GetResult();
        view.WorkshopControl.TransferChanged.Publish(null);
        view.WorkshopControl.TransferResult.Publish("done");
        Require(view._checks == 1 && view._errors == 0 && view.ModsControl.Catalogs == 1 &&
            view.PluginsControl.UpdateLists == 1 && view.ModsControl.Transfers == 1 && view.ModsControl.Results == 1,
            "a failed update view or duplicate binding affected other receivers");

        Require(view.PluginsControl.Subscribers == 1 && view.ModsControl.Subscribers == 1 &&
            view.DanmakuWidgetChanged?.GetInvocationList().Length == 1, "duplicate legacy event subscriptions");
        var oldPlugin = view.PluginsControl.PluginCallback!;
        var oldWidget = view.DanmakuWidgetChanged!;
        oldPlugin(view, EventArgs.Empty);
        oldWidget(view, EventArgs.Empty);
        view.ModsControl.ChangeMods();
        Require(home == 3 && view._widgetRefreshes == 2 && view.ModsControl.Companions == 2 &&
            view.WorkshopControl.Refreshes == 2 && view.PluginsControl.Refreshes == 1 && view.ModsControl.Refreshes == 1,
            "plugin, Mod or widget settings refreshed the wrong panes");

        first.Dispose();
        Require(firstLicenses.Lifetime.IsCancellationRequested && view.ModsControl.ReadPackLicense is null,
            "closed workshop retained the license reader");
        Require(view.PluginsControl.Subscribers == 0 && view.ModsControl.Subscribers == 0 &&
            view.DanmakuWidgetChanged is null, "native event bridge retained a closed window");
        using var next = new ModuleManager(faults.Add);
        view.BindWorkshopNotifications(Receivers(next));
        Require(!ReferenceEquals(view.WorkshopControl.PackLicenses, firstLicenses) &&
            ReferenceEquals(view.ModsControl.ReadPackLicense?.Target, view.WorkshopControl.PackLicenses),
            "rebound window must receive its own license reader");
        int nextHome = 0;
        view.PluginsChanged.Subscribe(next.Plugin, "home", _ => nextHome++);
        oldPlugin(view, EventArgs.Empty);
        oldWidget(view, EventArgs.Empty);
        Require(nextHome == 0, "a queued event reached a replacement window");
        changes.PluginsChanged();
        changes.ModsChanged();
        changes.ThemesChanged();
        Require(home == 3 && nextHome == 1 && subscribers == 3 && view.PluginsControl.Refreshes == 2 &&
            view.ModsControl.Refreshes == 2, "rebound inventory was duplicated or retired");
    }
}
