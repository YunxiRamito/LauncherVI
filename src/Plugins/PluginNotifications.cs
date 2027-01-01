using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed class PluginNotificationCatalog(Action<string, string, string>? enqueue = null)
{
    internal sealed record Entry(string Group, string Id, string Name, string Description, bool Enabled,
        IReadOnlyDictionary<string, string>? Names, IReadOnlyDictionary<string, string>? Descriptions);
    private readonly Dictionary<string, (PluginNotifications Owner, Entry Item)> _entries = new();
    internal event Action? Changed;
    private void Notify() => PluginCallbacks.Publish(Changed, handler => handler(),
        error => Engine.LauncherLog.Write("plugins", $"通知处理失败：{error.Message}"));

    internal KeyValuePair<string, Entry>[] Snapshot()
    {
        lock (_entries) return _entries.Select(p => KeyValuePair.Create(p.Key, p.Value.Item)).ToArray();
    }

    internal bool DefaultFor(string key)
    {
        lock (_entries) return _entries.TryGetValue(key, out var entry) && entry.Item.Enabled;
    }

    internal void Register(PluginNotifications owner, string key, Entry item)
    {
        lock (_entries)
        {
            if (owner.Closed) return;
            _entries[key] = (owner, item);
        }
        Notify();
    }

    internal bool Owns(PluginNotifications owner, string key)
    {
        lock (_entries) return _entries.TryGetValue(key, out var entry) && entry.Owner == owner;
    }

    internal void Show(PluginNotifications owner, string key, string title, string detail)
    {
        if (Owns(owner, key)) enqueue?.Invoke(key, title, detail);
    }

    internal void Remove(PluginNotifications owner)
    {
        bool changed = false;
        lock (_entries)
            foreach (var pair in _entries)
                if (pair.Value.Owner == owner) changed |= _entries.Remove(pair.Key);
        if (changed) Notify();
    }
}

internal sealed class PluginNotifications(PluginManifest manifest, PluginNotificationCatalog catalog)
    : IPluginNotifications, IDisposable
{
    private int _closed;
    internal bool Closed => Volatile.Read(ref _closed) != 0;

    private string Key(string id) => $"plugin:{manifest.Id}.{id}";

    public void Register(string id, string name, string description = "", bool defaultEnabled = true,
        IReadOnlyDictionary<string, string>? names = null, IReadOnlyDictionary<string, string>? descriptions = null)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 72 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Invalid plugin notification ID", nameof(id));
        var item = new PluginNotificationCatalog.Entry(manifest.Name, id, name, description, defaultEnabled,
            names?.ToDictionary(x => x.Key, x => x.Value), descriptions?.ToDictionary(x => x.Key, x => x.Value));
        catalog.Register(this, Key(id), item);
    }

    public void Show(string id, string title, string detail)
    {
        if (Closed) return;
        if (id == "general" && !catalog.Owns(this, Key(id))) Register("general", "");
        catalog.Show(this, Key(id), title, detail);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) catalog.Remove(this);
    }
}
