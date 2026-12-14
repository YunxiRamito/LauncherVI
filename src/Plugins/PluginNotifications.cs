using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed class PluginNotifications(PluginManifest manifest) : IPluginNotifications
{
    internal sealed record Entry(string Group, string Id, string Name, string Description, bool Enabled,
        IReadOnlyDictionary<string, string>? Names, IReadOnlyDictionary<string, string>? Descriptions);
    private static readonly Dictionary<string, Entry> Entries = new();
    internal static event Action? Changed;
    internal static KeyValuePair<string, Entry>[] Snapshot()
    {
        lock (Entries) return Entries.ToArray();
    }

    private string Key(string id) => $"plugin:{manifest.Id}.{id}";

    public void Register(string id, string name, string description = "", bool defaultEnabled = true,
        IReadOnlyDictionary<string, string>? names = null, IReadOnlyDictionary<string, string>? descriptions = null)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 72 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Invalid plugin notification ID", nameof(id));
        var item = new Entry(manifest.Name, id, name, description, defaultEnabled,
            names?.ToDictionary(x => x.Key, x => x.Value), descriptions?.ToDictionary(x => x.Key, x => x.Value));
        lock (Entries) Entries[Key(id)] = item;
        Changed?.Invoke();
    }

    public void Show(string id, string title, string detail)
    {
        if (!Contains(Key(id)) && id == "general") Register("general", "");
        if (Contains(Key(id))) LauncherInfoWindowClient.Current?.Enqueue(Key(id), title, detail);
    }

    private static bool Contains(string key) { lock (Entries) return Entries.ContainsKey(key); }
    internal static bool DefaultFor(string key)
    {
        lock (Entries) return Entries.TryGetValue(key, out var entry) && entry.Enabled;
    }

    internal static void Unregister(string pluginId)
    {
        lock (Entries)
            foreach (string key in Entries.Keys.Where(k => k.StartsWith("plugin:" + pluginId + ".", StringComparison.Ordinal)
                && k.LastIndexOf('.') == pluginId.Length + 7).ToArray()) Entries.Remove(key);
        Changed?.Invoke();
    }
}
