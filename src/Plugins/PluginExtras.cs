using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Native dialogs for plugins. The owning process displays them. This service turns the
/// contract's filter list into the pattern list the dialog wants.
/// </summary>
internal sealed class PluginFilePickerService : IFilePickerService
{
    private const int MaxPatterns = 12;

    private readonly Func<PluginPathRequest, Task<string?>> _pick;

    internal PluginFilePickerService(IPluginHostBridge bridge) : this(bridge.PickPathAsync) { }
    internal PluginFilePickerService(Func<PluginPathRequest, Task<string?>> pick) => _pick = pick;

    public Task<string?> PickFileAsync(string title, IReadOnlyList<FilePickerFilter>? filters = null) =>
        _pick(new PluginPathRequest
        {
            Kind = PluginPathKind.File,
            Title = title ?? string.Empty,
            Patterns = Patterns(filters),
        });

    public Task<string?> PickFolderAsync(string title) =>
        _pick(new PluginPathRequest
        {
            Kind = PluginPathKind.Folder,
            Title = title ?? string.Empty,
        });

    public Task<string?> SaveFileAsync(string title, string suggestedFileName,
        IReadOnlyList<FilePickerFilter>? filters = null) =>
        _pick(new PluginPathRequest
        {
            Kind = PluginPathKind.Save,
            Title = title ?? string.Empty,
            SuggestedFileName = suggestedFileName ?? string.Empty,
            Patterns = Patterns(filters),
        });

    /// <summary>Turns <c>["*.json", "dll"]</c> into <c>["*.json", "*.dll"]</c>, capped and de-duplicated.</summary>
    private static List<string> Patterns(IReadOnlyList<FilePickerFilter>? filters)
    {
        var result = new List<string>();
        if (filters is null)
            return result;

        foreach (FilePickerFilter filter in filters)
        {
            foreach (string extension in filter.Extensions ?? [])
            {
                string pattern = Normalize(extension);
                if (pattern.Length == 0 || result.Contains(pattern, StringComparer.OrdinalIgnoreCase))
                    continue;
                result.Add(pattern);
                if (result.Count >= MaxPatterns)
                    return result;
            }
        }
        return result;
    }

    private static string Normalize(string extension)
    {
        string value = (extension ?? string.Empty).Trim();
        if (value.Length == 0)
            return string.Empty;
        if (value.StartsWith("*.", StringComparison.Ordinal))
            return value;
        if (value.StartsWith(".", StringComparison.Ordinal))
            return "*" + value;
        return "*." + value;
    }
}

/// <summary>
/// The shared bus. Subscribers live in one table keyed by topic; publishing walks a copy so a
/// handler that subscribes or unsubscribes during delivery cannot break the iteration.
/// </summary>
internal sealed class PluginBus
{
    private const int MaxTopicLength = 128;
    private const int MaxPayloadLength = 64 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Subscription>> _subscriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _topics = new(StringComparer.Ordinal);

    internal void PublishFrom(string publisherId, string topic, string payload)
    {
        if (!TryNormalizeTopic(topic, out string key, out string reason))
        {
            LauncherLog.Write("plugins", $"{publisherId}：总线发布被拒 —— {reason}");
            return;
        }

        string body = payload ?? string.Empty;
        if (body.Length > MaxPayloadLength)
        {
            LauncherLog.Write("plugins",
                $"{publisherId}：总线消息 {key} 过长（{body.Length} 字符），已截断到 {MaxPayloadLength}");
            body = body[..MaxPayloadLength];
        }

        Subscription[] targets;
        lock (_gate)
        {
            _topics.Add(key);
            var list = new List<Subscription>();
            if (_subscriptions.TryGetValue(key, out var exact))
                list.AddRange(exact);
            if (_subscriptions.TryGetValue("*", out var wildcard))
                list.AddRange(wildcard);
            targets = list.ToArray();
        }

        foreach (Subscription subscription in targets)
        {
            try
            {
                subscription.Handler(publisherId, body);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins",
                    $"{subscription.OwnerId}：总线订阅 {key} 处理失败 —— {error.Message}");
            }
        }
    }

    internal IDisposable Subscribe(string topic, string ownerId, Action<string, string> handler)
    {
        if (!TryNormalizeTopic(topic, out string key, out string reason))
            throw new ArgumentException(reason, nameof(topic));
        if (handler is null)
            throw new ArgumentNullException(nameof(handler));

        var subscription = new Subscription(key, ownerId ?? string.Empty, handler);
        subscription.Attach(this);
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(key, out var list))
            {
                list = [];
                _subscriptions[key] = list;
            }
            list.Add(subscription);
            _topics.Add(key);
        }
        return subscription;
    }

    internal IReadOnlyList<string> KnownTopics()
    {
        lock (_gate)
            return _topics.ToArray();
    }

    private static bool TryNormalizeTopic(string? topic, out string key, out string reason)
    {
        key = (topic ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            reason = "topic 为空";
            return false;
        }
        if (key.Length > MaxTopicLength)
        {
            reason = $"topic 超过 {MaxTopicLength} 字符";
            return false;
        }
        foreach (char c in key)
        {
            if (char.IsControl(c))
            {
                reason = "topic 含控制字符";
                return false;
            }
        }
        reason = string.Empty;
        return true;
    }

    private sealed class Subscription : IDisposable
    {
        private PluginBus? _bus;

        internal Subscription(string topic, string ownerId, Action<string, string> handler)
        {
            Topic = topic;
            OwnerId = ownerId;
            Handler = handler;
            _bus = null;
        }

        internal string Topic { get; }
        internal string OwnerId { get; }
        internal Action<string, string> Handler { get; }

        internal void Attach(PluginBus bus) => _bus = bus;

        public void Dispose()
        {
            PluginBus? bus = _bus;
            if (bus is null)
                return;
            _bus = null;
            lock (bus._gate)
            {
                if (bus._subscriptions.TryGetValue(Topic, out var list))
                {
                    list.Remove(this);
                    if (list.Count == 0)
                        bus._subscriptions.Remove(Topic);
                }
            }
        }
    }
}

/// <summary>One plugin's view of the bus: publishing always carries its own id.</summary>
internal sealed class PluginBusHandle : IPluginBus
{
    private readonly PluginBus _bus;
    private readonly string _pluginId;

    internal PluginBusHandle(PluginBus bus, string pluginId)
    {
        _bus = bus;
        _pluginId = pluginId;
    }

    public void Publish(string topic, string payload) => _bus.PublishFrom(_pluginId, topic, payload);

    public IDisposable Subscribe(string topic, Action<string, string> handler) =>
        _bus.Subscribe(topic, _pluginId, handler);

    public IReadOnlyList<string> KnownTopics => _bus.KnownTopics();
}
