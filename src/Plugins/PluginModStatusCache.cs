using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>Bounded per-window cache shared by companion widgets. Never used for write decisions.</summary>
internal sealed class PluginModStatusCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Stamp, ModBridgeSnapshot Value)> _values =
        new(StringComparer.OrdinalIgnoreCase);
    private int _generation;

    internal ModBridgeSnapshot Read(string modId, Func<string, ModBridgeSnapshot> load, long now)
    {
        int generation;
        lock (_gate)
        {
            if (_values.TryGetValue(modId, out var item) && now - item.Stamp is >= 0 and < 1500)
                return item.Value;
            generation = _generation;
        }

        // Do not hold the lock over filesystem I/O. A concurrent invalidation wins.
        var value = load(modId);
        lock (_gate)
        {
            if (generation == _generation)
            {
                if (_values.Count >= 128)
                    _values.Clear();
                _values[modId] = (now, value);
            }
        }
        return value;
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _values.Clear();
        }
    }
}
