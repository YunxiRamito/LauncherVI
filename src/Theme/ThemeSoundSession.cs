namespace LauncherVI;

internal sealed class ThemeSoundSession
{
    private LauncherThemeSoundPlayer _player = new();
    private LauncherThemePack? _pack;
    private string? _profile;
    private bool _closed;

    internal bool Play(LauncherThemePack pack, string profile, string action) =>
        !_closed && _player.Play(pack, profile, action);

    internal void Select(ModuleLifetime owner, LauncherThemePack? pack, string? profile)
    {
        if (_closed || owner.Token.IsCancellationRequested || (ReferenceEquals(_pack, pack) && _profile == profile)) return;
        var previous = _player;
        var next = _player = new LauncherThemeSoundPlayer();
        _pack = pack;
        _profile = profile;
        _ = owner.CompleteAsync("theme.sound.retire", previous.RetireAsync);
        if (pack != null && profile != null)
            _ = owner.RunAsync("theme.sound.preload", () => Task.Run(() => next.Preload(pack, profile), owner.Token));
    }

    internal void Close(ModuleLifetime owner)
    {
        if (_closed) return;
        _closed = true;
        _pack = null;
        _ = owner.CompleteAsync("theme.sound.close", _player.RetireAsync);
    }
}
