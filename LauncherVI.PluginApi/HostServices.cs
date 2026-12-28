using Microsoft.UI.Xaml;

namespace LauncherVI.Plugins;

/// <summary>
/// 昵称旁的身份标签由宿主统一绘制，使用固定小圆角，支持金属薄膜动效和高对比度。
/// </summary>
public interface IRankBadgeService
{
    /// <summary>
    /// 创建一枚和主界面相同的身份标签。
    /// </summary>
    /// <param name="rankId">
    /// 站点 <c>rankTags</c> 的键：<c>owner</c> / <c>admin</c> / <c>moderator</c> / <c>sponsor</c> /
    /// <c>star-scout</c> / <c>vice-city</c>。
    /// </param>
    /// <param name="colorId">只有 <c>sponsor</c> 用得上：账号自定义色（<c>mint</c> / <c>sky</c> / …），其余传 null。</param>
    /// <returns>能直接放进视觉树的元素；认不出的键返回 null，调用方自己决定退回什么。</returns>
    FrameworkElement? Create(string rankId, string? colorId = null);

    /// <summary>
    /// 按指定字号调整内边距和行高，圆角保持不变。
    /// </summary>
    /// <param name="rankId">同 <see cref="Create(string, string?)"/>。</param>
    /// <param name="colorId">同 <see cref="Create(string, string?)"/>。</param>
    /// <param name="fontSize">
    /// 期望字号（DIP）。&lt;= 0 时沿用主界面默认的 12 DIP；实现方按 8–16 收敛。
    /// </param>
    /// <returns>同 <see cref="Create(string, string?)"/>。</returns>
    FrameworkElement? Create(string rankId, string? colorId, double fontSize) => Create(rankId, colorId);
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
