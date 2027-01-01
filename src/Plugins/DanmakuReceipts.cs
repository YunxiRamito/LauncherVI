namespace LauncherVI;

internal sealed class DanmakuReceipts
{
    private readonly Dictionary<int, Action<bool>> _callbacks = [];
    private int _next;

    internal int Register(Action<bool>? delivery)
    {
        if (delivery == null) return 0;
        lock (_callbacks)
        {
            if (_callbacks.Count >= 2048) _callbacks.Remove(_callbacks.Keys.Min());
            int id = checked(++_next);
            _callbacks.Add(id, delivery);
            return id;
        }
    }

    internal void Remove(int id)
    {
        lock (_callbacks) _callbacks.Remove(id);
    }

    internal void Deliver(int id, bool deferred)
    {
        Action<bool>? callback;
        lock (_callbacks)
        {
            if (!_callbacks.TryGetValue(id, out callback)) return;
            if (!deferred) _callbacks.Remove(id);
        }
        callback(deferred);
    }
}
