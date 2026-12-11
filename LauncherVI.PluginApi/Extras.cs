namespace LauncherVI.Plugins;

/// <summary>
/// Letting the player pick a file or a folder, through the launcher's own native dialogs.
///
/// A plugin that loads mods, imports a theme pack or points at a save directory needs a path,
/// and typing one by hand is not a real option. The host owns the dialogs so they look like the
/// rest of the launcher, remember the last folder, and never need a package identity.
///
/// Everything here returns <c>null</c> when the player cancels — that is not an error and the
/// plugin should treat it as "nothing happened". Calls are marshalled to the UI thread by the
/// host, so a plugin may call these from its own worker thread.
/// </summary>
public interface IFilePickerService
{
    /// <summary>Asks for one existing file. <paramref name="filters"/> may be empty for "any file".</summary>
    Task<string?> PickFileAsync(string title, IReadOnlyList<FilePickerFilter>? filters = null);

    /// <summary>Asks for one existing folder.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Suggests a path for a new file. The file is not created; the plugin writes it.</summary>
    Task<string?> SaveFileAsync(string title, string suggestedFileName,
        IReadOnlyList<FilePickerFilter>? filters = null);
}

/// <summary>One entry of the file-type drop-down, e.g. <c>Name = "主题包"</c>, <c>Extensions = ["*.vitheme"]</c>.</summary>
public sealed class FilePickerFilter
{
    public FilePickerFilter()
    {
    }

    public FilePickerFilter(string name, params string[] extensions)
    {
        Name = name;
        Extensions = [.. extensions];
    }

    /// <summary>Label shown in the dialog, for example <c>主题包</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Patterns such as <c>*.json</c> or <c>*.dll</c>. A leading <c>*.</c> is added when missing.</summary>
    public List<string> Extensions { get; set; } = [];
}

/// <summary>
/// A small in-process message bus so two plugins can cooperate without knowing each other.
///
/// Topics are plain strings; a theme plugin can announce <c>"theme.accent"</c> and a HUD can
/// follow without either plugin referencing the other's assembly.
///
/// <para><b>Threading:</b> delivery is synchronous and happens <em>on the thread that calls
/// <see cref="Publish"/></em>, in publish order. A handler that touches UI must marshal itself
/// (a publish from a worker thread would otherwise reach a handler on that worker thread). A
/// handler that throws is logged and skipped — one bad subscriber never stops the others.</para>
///
/// <para>This is not a security boundary: the payload is a string the host copies for every
/// subscriber. Keep it small — the host truncates anything over 64 000 characters and logs it —
/// and put paths or ids in it, not megabytes of data.</para>
/// </summary>
public interface IPluginBus
{
    /// <summary>Publishes <paramref name="payload"/> on <paramref name="topic"/>. Delivery is synchronous.</summary>
    void Publish(string topic, string payload);

    /// <summary>
    /// Subscribes to <paramref name="topic"/>; <paramref name="handler"/> receives the publisher's
    /// plugin id and the payload. Dispose the result to unsubscribe. Wildcard <c>*</c> listens to
    /// everything (useful for a debug overlay).
    /// </summary>
    IDisposable Subscribe(string topic, Action<string, string> handler);

    /// <summary>Topics published at least once since the launcher started, for diagnostics.</summary>
    IReadOnlyList<string> KnownTopics { get; }
}
