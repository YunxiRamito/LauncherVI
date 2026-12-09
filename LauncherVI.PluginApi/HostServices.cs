namespace LauncherVI.Plugins;

/// <summary>
/// Window-level facts and one safe action: a notice the player will actually see.
///
/// Plugins used to be able to tell the window nothing at all, so a plugin that noticed a
/// problem had only the log file. The notice window is the launcher's own, so its look and
/// lifetime stay consistent with everything else.
/// </summary>
public interface IWindowService
{
    /// <summary>True when the launcher window is the foreground window.</summary>
    bool IsActive { get; }

    /// <summary>True while the launcher is minimised.</summary>
    bool IsMinimized { get; }

    /// <summary>Raised on the UI thread when either flag above changes.</summary>
    event EventHandler? StateChanged;

    /// <summary>Shows the launcher's notice window. Title and detail are plain text.</summary>
    void ShowNotice(string title, string detail);
}

/// <summary>
/// A private folder for a plugin's own files, with path containment enforced by the host.
///
/// Paths are always relative; <c>..</c>, rooted paths and drive letters are rejected. The
/// folder lives inside the plugin's own directory, so uninstalling the plugin takes its
/// data with it.
/// </summary>
public interface IStorageService
{
    /// <summary>Absolute path of the plugin's data folder. Created on first use.</summary>
    string Directory { get; }

    /// <summary>Resolves a relative path inside <see cref="Directory"/>; empty when it escapes it.</summary>
    string Resolve(string relativePath);

    bool TryReadText(string relativePath, out string text);

    bool TryWriteText(string relativePath, string text);

    bool TryDelete(string relativePath);

    /// <summary>True when the file (or folder) exists inside the plugin's data folder.</summary>
    bool Exists(string relativePath);
}

/// <summary>Machine facts a widget may need without opening its own performance counters.</summary>
public interface ISystemService
{
    int ProcessorCount { get; }

    /// <summary>Windows version string, e.g. <c>10.0.22621</c>.</summary>
    string OsVersion { get; }

    /// <summary>Shares the launcher's own sampler, so ten widgets cost one measurement.</summary>
    MachineLoad ReadLoad();
}

/// <summary>Launcher-level changes a plugin may want to follow.</summary>
public interface ILauncherEvents
{
    /// <summary>Raised after the UI language changed. Handlers run on the UI thread.</summary>
    event EventHandler<LanguageChangedEventArgs>? LanguageChanged;

    /// <summary>Raised after the player picked a different repository.</summary>
    event EventHandler<RepositoryChangedEventArgs>? RepositoryChanged;
}

public sealed class LanguageChangedEventArgs : EventArgs
{
    public LanguageChangedEventArgs(string language) => Language = language;

    public string Language { get; }
}

public sealed class RepositoryChangedEventArgs : EventArgs
{
    public RepositoryChangedEventArgs(string repositoryId, string repositoryName)
    {
        RepositoryId = repositoryId;
        RepositoryName = repositoryName;
    }

    public string RepositoryId { get; }

    public string RepositoryName { get; }
}
