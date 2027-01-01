namespace LauncherVI;

internal sealed class WallpaperAccentSession
{
    private string _key = "";
    private int _version;
    internal string? Color { get; private set; }

    internal void Invalidate() => ++_version;

    internal bool Set(string hex)
    {
        if (string.Equals(Color, hex, StringComparison.OrdinalIgnoreCase)) return false;
        Color = hex;
        return true;
    }

    internal async Task SyncAsync(ActiveWallpaper? wallpaper,
        Func<ActiveWallpaper, CancellationToken, Task<string?>> extract, Action<string> apply, CancellationToken token)
    {
        string key = wallpaper == null ? "" :
            $"{wallpaper.Mode}|{wallpaper.ProjectDir}|{wallpaper.MainPath}|{wallpaper.PreviewPath}|{wallpaper.CustomWriteTimeUtc.Ticks}";
        if (token.IsCancellationRequested || string.Equals(_key, key, StringComparison.OrdinalIgnoreCase)) return;
        _key = key;
        Color = null;
        int version = ++_version;
        if (wallpaper == null) return;
        try
        {
            var hex = await Task.Run(() => extract(wallpaper, token), token);
            if (!token.IsCancellationRequested && version == _version && hex != null) apply(hex);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
