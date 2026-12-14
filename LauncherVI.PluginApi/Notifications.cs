namespace LauncherVI.Plugins;

/// <summary>Resolve through host.Services.Get&lt;IPluginNotifications&gt;(). IDs are scoped to the plugin.</summary>
public interface IPluginNotifications
{
    void Register(string id, string name, string description = "", bool defaultEnabled = true,
        IReadOnlyDictionary<string, string>? names = null, IReadOnlyDictionary<string, string>? descriptions = null);
    void Show(string id, string title, string detail);
}

/// <summary>Available only to the bundled danmaku provider. No access to account credentials.</summary>
public interface IDanmakuNotifications
{
    long CurrentUid { get; }
    bool IsDeferred(bool everyone);
    void Mention(string messageId, string sender, string original, bool everyone, Action<bool>? delivery);
}
