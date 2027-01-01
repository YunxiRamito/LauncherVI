using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum ModConfigStatus { Ready, Busy, Changed, Conflict, WriteFailed, DirectoryMissing, NoConfig }
internal enum ModConfigEntry { Management, Discovery }

// Current and GameRunning belong to the window thread. Only inventory and package reads run on a worker.
internal sealed record ModConfigOwner(LauncherPortOperation Operations, Func<bool> Current, Func<bool> GameRunning);

internal sealed class ModConfigSession : IDisposable
{
    private readonly ModConfigOwner _owner;
    private sealed record Installation(LauncherWorkshopRegistry Registry, WorkshopInstalledRecord Selected, string Snapshot);
    private readonly Installation? _installation;
    private bool _closed;

    internal ModMenu? Menu { get; }
    internal string? ConfigDirectory { get; private set; }

    private ModConfigSession(ModConfigOwner owner, ModMenu? menu, Installation? installation)
    {
        _owner = owner;
        Menu = menu;
        _installation = installation;
    }

    // A legacy extra has its own verified build manifest. It must never act as a fallback
    // for a missing workshop record or an unrelated local import.
    internal static ModConfigSession OpenExtra(ModConfigOwner owner, ModMenu menu) =>
        menu.ExtraSnapshot is not null ? new(owner, menu, null) : throw new ArgumentException(nameof(menu));

    private static bool IsWorkshopMod(WorkshopInstalledRecord record) =>
        record is { Kind: "mod", SourceType: "workshop" } &&
        LauncherWorkshopStore.IsCurrentCustomRecord(record) &&
        (record is { PackComponents: null, PackLayout: null } || LauncherWorkshopStore.ValidPackInventory(record));

    // The inventory only needs to know which rows get a button. Each dialog resolves a
    // fresh menu so its writable file snapshots are never shared with another form.
    internal static HashSet<WorkshopInstalledRecord> ConfigurableRows(IEnumerable<WorkshopInstalledRecord> records) =>
        ModMenu.ResolveRows(records.Where(IsWorkshopMod)).Keys.ToHashSet();

    // The row can be re-enabled without rebuilding its flyout. A disabled pack must
    // never become a write target through another installation with the same ID.
    private static WorkshopInstalledRecord[] Records(LauncherWorkshopRegistry registry, string id) =>
        registry.ReadInventory().Where(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) &&
            IsWorkshopMod(r) && (r.PackComponents is null || r.Enabled)).ToArray();

    internal static async Task<(ModConfigStatus Status, ModConfigSession? Session)> OpenInstalledAsync(
        ModConfigOwner owner, LauncherWorkshopRegistry registry, WorkshopInstalledRecord requested, ModConfigEntry entry)
    {
        if (!owner.Current()) return (ModConfigStatus.Changed, null);
        string id = requested.Id, path = requested.InstalledPath, expected = JsonSerializer.Serialize(requested);
        (ModConfigStatus, ModConfigSession?) Resolve()
        {
            WorkshopInstalledRecord[] records;
            using (var operation = owner.Operations.TryEnter())
            {
                var gate = LauncherWorkshopRegistry.MutationGate;
                if (operation is null || !Monitor.TryEnter(gate)) return (ModConfigStatus.Busy, null);
                try { records = Records(registry, id); }
                finally { Monitor.Exit(gate); }
            }
            var matches = records.Where(r => LauncherWorkshopRegistry.SameNormalizedPath(r.InstalledPath, path)).ToArray();
            if (matches is not [var installed] || JsonSerializer.Serialize(installed) != expected ||
                !LauncherWorkshopStore.IsRecordPresentOnDisk(installed)) return (ModConfigStatus.Changed, null);
            var menu = ModMenu.ResolveRows(records).GetValueOrDefault(installed);
            // Packs may only use their own verified menu, never a fallback directory.
            if (menu is null && (entry != ModConfigEntry.Discovery || installed.PackComponents is not null))
                return (ModConfigStatus.Changed, null);
            if (menu is not null && LauncherWorkshopStore.GetModHealth(installed) != ModHealth.Ready)
                return (ModConfigStatus.Conflict, null);
            return (ModConfigStatus.Ready, new(owner, menu, new(registry, installed, JsonSerializer.Serialize(records))));
        }

        try
        {
            var result = await Task.Run(Resolve);
            return owner.Current() ? result : (ModConfigStatus.Changed, null);
        }
        catch (Exception error) when (ConfigFailure(error)) { return (ModConfigStatus.Conflict, null); }
    }

    internal ModConfigStatus Check() => Use(null);
    internal ModConfigStatus Save(Dictionary<string, JsonElement> values) => Use(values);
    public void Dispose() => _closed = true;

    private static bool ConfigFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        JsonException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException or AggregateException;

    // No lease spans a dialog, user callback or await. Always acquire deployment before the
    // registry, and keep both through the original menu's digest checks and atomic writes.
    private ModConfigStatus Use(Dictionary<string, JsonElement>? values)
    {
        ConfigDirectory = null;
        if (_closed || !_owner.Current())
        {
            _closed = true;
            return ModConfigStatus.Changed;
        }
        if (values is not null && _owner.GameRunning()) return ModConfigStatus.Conflict;
        using var operation = _owner.Operations.TryEnter();
        if (operation is null) return ModConfigStatus.Busy;
        var gate = LauncherWorkshopRegistry.MutationGate;
        if (!Monitor.TryEnter(gate)) return ModConfigStatus.Busy;
        bool writing = false;
        try
        {
            if (!StillInstalled(forWrite: values is not null))
            {
                _closed = true;
                return ModConfigStatus.Changed;
            }
            if (Menu is null) return values is null ? ResolveDirectory(_installation!.Selected) : ModConfigStatus.Conflict;
            if (values is null) return ModConfigStatus.Ready;
            writing = true;
            Menu.Save(values);
            _closed = true;
            return ModConfigStatus.Ready;
        }
        catch (Exception error) when (ConfigFailure(error))
        {
            return writing && Menu is { HasBindings: false } ? ModConfigStatus.WriteFailed : ModConfigStatus.Conflict;
        }
        finally { Monitor.Exit(gate); }
    }

    private bool StillInstalled(bool forWrite)
    {
        if (_installation is not { } source)
            return Menu is not null && ModMenu.ExtraMenus(LauncherInstalledBuilds.Load()).Any(extra => Menu.HasSameTargets(extra.Menu));
        var records = Records(source.Registry, source.Selected.Id);
        if (JsonSerializer.Serialize(records) != source.Snapshot ||
            !LauncherWorkshopStore.IsRecordPresentOnDisk(source.Selected)) return false;
        // Opening already inspected the files on a worker. Avoid repeating the entire health
        // scan when a queued dialog is shown. A write must reverify the resolved targets.
        if (Menu is null || !forWrite) return true;
        var selected = records.Single(r => LauncherWorkshopRegistry.SameNormalizedPath(r.InstalledPath, source.Selected.InstalledPath));
        return LauncherWorkshopStore.GetModHealth(selected) == ModHealth.Ready &&
            Menu.HasSameTargets(ModMenu.ResolveRows(records).GetValueOrDefault(selected));
    }

    private ModConfigStatus ResolveDirectory(WorkshopInstalledRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.ConfigPath)) return ModConfigStatus.NoConfig;
        if (!LauncherWorkshopCatalogParser.TryResolveSafeConfigPath(record.ConfigPath, record.InstalledPath, out var path))
            return ModConfigStatus.Conflict;
        if (!Directory.Exists(path)) return ModConfigStatus.DirectoryMissing;
        ConfigDirectory = path;
        return ModConfigStatus.Ready;
    }
}
