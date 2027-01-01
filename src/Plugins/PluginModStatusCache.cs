using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>Bounded per-window cache shared by companion widgets. Never used for write decisions.</summary>
internal sealed class PluginModStatusCache
{
    private readonly object _gate = new();
    private long _generation;
    private sealed class Entry(long stamp, long generation)
    {
        internal readonly long Stamp = stamp;
        internal readonly long Generation = generation;
        internal ModBridgeSnapshot? Value;
    }

    private readonly Dictionary<string, Entry> _values = new(StringComparer.OrdinalIgnoreCase);

    private Entry Begin(string modId, long now, out ModBridgeSnapshot? hit)
    {
        hit = null;
        lock (_gate)
        {
            if (_values.TryGetValue(modId, out var item) && item.Value is { } cached &&
                now - item.Stamp is >= 0 and < 1500)
            {
                hit = cached;
                return item;
            }
            if (_values.Count >= 128 && item is null) _values.Clear();
            return _values[modId] = new Entry(now, _generation);
        }
    }

    internal async Task<ModBridgeSnapshot> ReadAsync(string modId, Func<string, CancellationToken, Task<ModBridgeSnapshot>> load,
        long now, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var pending = Begin(modId, now, out var hit);
        if (hit != null) return hit;
        var value = await load(modId, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_generation != pending.Generation)
                return new ModBridgeSnapshot { ModId = modId, Busy = true, HealthStatus = "conflict" };
            return pending.Value = value;
        }
    }

    internal ModBridgeSnapshot Read(string modId, Func<string, ModBridgeSnapshot> load, long now)
    {
        var pending = Begin(modId, now, out var hit);
        if (hit != null) return hit;

        // A newer read or Clear detaches this entry, so a late result cannot replace it.
        var value = load(modId);
        lock (_gate) pending.Value = value;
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
