using Microsoft.UI.Xaml;

namespace LauncherVI.Plugins;

/// <summary>
/// Optional, per-placement body for a headerless widget on the built-in surface only.
/// All callbacks are on the UI thread. Keep Root stable. Release resources on Dispose.
/// Returning false restores the ordinary UiNode for the current refresh.
/// </summary>
public interface IWidgetView : IDisposable
{
    FrameworkElement Root { get; }
    bool Update(UiNode body, WidgetViewContext context);
}

/// <summary>Snapshot for one render. Does not grant a shell root or raw theme directory.</summary>
public sealed class WidgetViewContext
{
    private readonly Func<System.Net.Http.HttpClient>? _imageClient;

    public WidgetViewContext(Func<System.Net.Http.HttpClient>? imageClient = null) => _imageClient = imageClient;

    /// <summary>Same remote-only image policy and cache as UiNode. Returned bytes belong to the caller.</summary>
    public async Task<byte[]?> FetchImageAsync(string source, CancellationToken ct)
    {
        if (!UiAvatarSource.IsAllowedAvatarUrl(source, out _)) return null;
        var data = await UiAvatarSource.FetchAsync(source, "", _imageClient).WaitAsync(ct).ConfigureAwait(false);
        return data?.ToArray();
    }

    public required IWidgetContext Widget { get; init; }
    public required Action<string, string?> Command { get; init; }
    public required Action ShowFallback { get; init; }
    public required Action BringToFront { get; init; }
    public bool MotionEnabled { get; init; }
    public string ThemePackId { get; init; } = "";
    /// <summary>Installed pack id and a bare, declared WOFF2 file name. Missing assets return null.</summary>
    public Func<string, string, CancellationToken, Task<byte[]?>>? ReadThemeFontAsync { get; init; }
}
