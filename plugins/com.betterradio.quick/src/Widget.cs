using System.Text.Json;
using LauncherVI.Plugins;

namespace BetterRadio.Quick;

public sealed class Widget : ILauncherPlugin, IWidgetProvider, ICommandProviderV10, ILaunchHandoffObserver
{
    public const string ModId = "better-radio";
    private readonly Func<string, IBetterRadioClient?>? _connect;
    private readonly SemaphoreSlim _operation = new(1);
    private readonly object _gate = new();
    private IPluginHost? _host;
    private IModBridgeService? _mods;
    private IPluginDialogService? _dialogs;
    private RadioSession? _session;
    private volatile Card _card = new();
    private int _playlistPage;
    private CancellationTokenSource? _page;
    private Task<bool> _released = Task.FromResult(true);
    private bool _launching;
    private volatile bool _gameStarted;
    private string? _root;
    private string? _mode;
    private int _repairing;

    public Widget() { }
    internal Widget(Func<string, IBetterRadioClient?> connect) => _connect = connect;

    public void Initialize(IPluginHost host)
    {
        _host = host;
        _mods = host.Services.TryGet<IModBridgeService>();
        _dialogs = host.Services.TryGet<IPluginDialogService>();
        if (_mods != null) _mods.Changed += Changed;
        host.Events.RepositoryChanged += Changed;
        host.Events.LanguageChanged += LanguageChanged;
        host.Window.MinimizedChanged += VisibilityChanged;
        Reset();
    }

    public void Shutdown()
    {
        if (_host is not { } host) return;
        if (_mods != null) _mods.Changed -= Changed;
        host.Events.RepositoryChanged -= Changed;
        host.Events.LanguageChanged -= LanguageChanged;
        host.Window.MinimizedChanged -= VisibilityChanged;
        _host = null;
        _root = null;
        Reset();
        _mods = null;
        _dialogs = null;
    }

    private void Changed(object? sender, EventArgs args) => Reset();
    private void LanguageChanged(object? sender, LanguageChangedEventArgs args) => _host?.RequestRefresh();
    private void VisibilityChanged(object? sender, bool value) => Reset();
    private ModBridgeSnapshot? Local => _mods?.GetModStatus(ModId);
    private string T(string key) => Localizer.Text(_host?.Launcher.Language, key);

    public void OnGameLaunching(LaunchSessionInfo session) { _launching = true; Reset(); }
    public Task<bool> PrepareForGameLaunchAsync(CancellationToken cancellation)
    {
        lock (_gate) return _released.WaitAsync(cancellation);
    }
    public void OnGameStarted(LaunchSessionInfo session) { _gameStarted = true; _launching = false; Reset(); }
    public void OnGameExited(GameExitInfo session) { _gameStarted = false; _launching = false; Reset(); }

    // The host loads the DLL from a stream and registers its folder after Initialize.
    // Only start the helper once the native card is actually rendered.
    private UiNode Render(string language)
    {
        if (_root == null && _host is { } host)
        {
            string data = host.Storage.Directory;
            if (Path.IsPathFullyQualified(data) && Path.GetFileName(data) == "data" &&
                Path.GetDirectoryName(data) is { } root)
            {
                _root = root;
                Reset(refresh: false);
            }
        }
        Card card;
        int playlistPage;
        lock (_gate) { card = _card; playlistPage = _playlistPage; }
        return WidgetViewBuilder.Build(card, Local, language, DateTimeOffset.UtcNow, _repairing != 0, playlistPage);
    }

    private void Reset(bool refresh = true)
    {
        lock (_gate)
        {
            var old = _page;
            _page = null;
            _card = new();
            _playlistPage = 0;
            old?.Cancel();
            Task<bool> previous = _released;
            if (old != null) _released = Task.Run(() => ReleaseAsync(previous, old));
            if (!_launching && (_root != null || _connect != null) && _host?.Window.IsMinimized == false)
            {
                var page = _page = new();
                var ct = page.Token;
                var released = _released;
                _ = Task.Run(() => MonitorAsync(released, ct));
            }
        }
        if (refresh) _host?.RequestRefresh();
    }

    private async Task<bool> ReleaseAsync(Task<bool> previous, CancellationTokenSource old)
    {
        bool ok = await previous.ConfigureAwait(false);
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            return _session == null ? ok : await DisconnectAsync().ConfigureAwait(false);
        }
        catch (IOException) { return false; }
        finally { _session = null; old.Dispose(); _operation.Release(); }
    }

    private async Task<bool> DisconnectAsync()
    {
        var client = _session?.Client;
        _session = null;
        _mode = null;
        if (client is IBridgeLifetime lifetime) return await lifetime.ReleaseAsync().ConfigureAwait(false);
        client?.Dispose();
        return true;
    }

    internal static string ModeFor(ModBridgeSnapshot local, bool started, bool otherGame)
    {
        if (local.IsGameRunning && local.GamePid is > 0) return "attached";
        if (started || local.IsGameRunning || local.Busy || otherGame || Target.From(local) == null)
            return "observe";
        return "offline";
    }

    private static bool MayHaveExternalGame()
    {
        try
        {
            foreach (var name in new[] { "vodka", "larp", "larpcity", "larp-more-better" })
            {
                var games = System.Diagnostics.Process.GetProcessesByName(name);
                foreach (var game in games) game.Dispose();
                if (games.Length > 0) return true;
            }
            return false;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return true;
        }
    }

    private async Task MonitorAsync(Task<bool> released, CancellationToken ct)
    {
        try
        {
            if (!await released.WaitAsync(ct).ConfigureAwait(false))
            {
                Publish(new() { Notice = "handoff" }, ct);
                if (_gameStarted) return;
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            bool observed = false;
            int backoff = 5;
            while (!ct.IsCancellationRequested)
            {
                int delay = 5;
                if ((_host?.Window.IsActive == true || _card.Session == null)
                    && await _operation.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        ModBridgeSnapshot? local = Local;
                        var target = Target.From(local);
                        string? mode = local == null || target == null ? null : !observed ? "observe" :
                            ModeFor(local, _gameStarted, MayHaveExternalGame());
                        if (_session != null && (_mode != mode || _session.Client.Session == null ||
                            _card.Status is { } current && current.Target != target))
                        {
                            if (!await DisconnectAsync().ConfigureAwait(false))
                            {
                                Publish(new() { Notice = "handoff" }, ct);
                                return;
                            }
                            ct.ThrowIfCancellationRequested();
                        }
                        if (mode == null)
                        {
                            observed = false;
                            if (_card.Session != null || _card.Notice.Length > 0) Publish(new(), ct);
                        }
                        else if (_session == null)
                        {
                            string failure = "helperUnavailable";
                            var client = _connect != null ? _connect(mode) :
                                BridgeProcess.Connect(_root ?? "", mode, out failure);
                            if (client == null)
                            {
                                Publish(new() { Notice = failure }, ct);
                                if (failure is "helperInvalid" or "helperMissing") return;
                                delay = backoff;
                                backoff = Math.Min(30, backoff * 2);
                            }
                            else
                            {
                                _session = new(client, mode);
                                _mode = mode;
                            }
                        }
                        if (_session is { } radio)
                        {
                            Card next = await radio.TickAsync(_card, target, ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (radio.Client.Session == null)
                            {
                                if (!await DisconnectAsync().ConfigureAwait(false))
                                {
                                    Publish(new() { Notice = "handoff" }, ct);
                                    return;
                                }
                                observed = false;
                                next = new() { Notice = next.Notice };
                            }
                            else if (!observed && next.Status?.Target == target)
                            {
                                observed = true;
                                delay = 0;
                            }
                            if (next.Session == null || radio.RetryAfterMs > 0)
                            {
                                delay = Math.Max(backoff, (int)Math.Ceiling(radio.RetryAfterMs / 1000d));
                                backoff = Math.Min(30, backoff * 2);
                            }
                            else backoff = 5;
                            if (delay != 0) Publish(next, ct);
                        }
                    }
                    finally { _operation.Release(); }
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Publish(new() { Notice = "unknown" }, ct); }
    }

    private void Publish(Card card, CancellationToken ct)
    {
        bool heartbeat;
        lock (_gate)
        {
            if (ct.IsCancellationRequested || _page?.Token != ct) return;
            heartbeat = card.IsHeartbeatOf(_card, DateTimeOffset.UtcNow);
            if (card.Key != _card.Key) _playlistPage = 0;
            _card = card;
        }
        if (!heartbeat) _host?.RequestRefresh();
    }

    public IEnumerable<WidgetDescriptor> GetWidgets()
    {
        yield return new()
        {
            Id = "radio", Title = "Better Radio", Glyph = "\uE8D6", PreferredWidth = 360, PreferredHeight = 224,
            HideHeader = true, BuiltInSurfaceOnly = true,
#if BETTER_RADIO_SKINS
            CreateView = static () => new RadioView(),
#endif
            Render = context => Render(context.Language)
        };
    }

    public bool TryExecuteCommand(string commandId, string? argument)
    {
        if (_host == null) return false;
        switch (commandId)
        {
            case "install": _mods?.OpenWorkshopMod(ModId); return true;
            case "manage": _mods?.OpenInstalledMods(ModId); return true;
            case "about":
                string version = Local?.InstalledVersion ?? "";
                _host.ShowNotice("Better Radio" + (version.Length == 0 ? "" : " v" + version.TrimStart('v', 'V')),
                    T("status") + " · " + T(WidgetViewBuilder.StatusKey(_card, Local, DateTimeOffset.UtcNow, _repairing != 0))
                    + "\nLauncher VI · Better Radio 2.1.1");
                return true;
            case "refresh": Reset(); return true;
            case "playlistPage":
                lock (_gate)
                {
                    if (!WidgetViewBuilder.TryMovePage(_card, argument, ref _playlistPage)) return false;
                }
                _host.RequestRefresh();
                return true;
            case "repair":
                if (Local is not { CanRepair: true, Busy: false, EnabledInSelectedRepo: true, HealthStatus: "missing" } mod
                    || string.IsNullOrEmpty(argument) || mod.InstallId != argument) return false;
                _ = RepairAsync();
                return true;
        }
        Card card;
        string prefix;
        lock (_gate)
        {
            card = _card;
            prefix = commandId is "default" or "play" or "shuffle"
                ? WidgetViewBuilder.PlaylistPrefix(card, _playlistPage) : card.Key + "/";
        }
        if (argument?.StartsWith(prefix, StringComparison.Ordinal) != true ||
            card.Session == null || _dialogs == null || !_operation.Wait(0)) return false;
        if (_page == null || _session == null) { _operation.Release(); return false; }
        _ = ActAsync(card, _session, _dialogs, commandId, argument[prefix.Length..], _page.Token);
        return true;
    }

    private async Task RepairAsync()
    {
        if (_mods == null || Interlocked.Exchange(ref _repairing, 1) != 0) return;
        try
        {
            _host?.RequestRefresh();
            var result = await _mods.RequestRepairModAsync(ModId);
            if (result.Ok || result.Message.Length > 0)
                _host?.ShowNotice("Better Radio", result.Ok ? T("restored") : result.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _host?.ShowNotice("Better Radio", T("failed")); }
        finally { Interlocked.Exchange(ref _repairing, 0); _host?.RequestRefresh(); }
    }

    private async Task ActAsync(Card page, RadioSession radio, IPluginDialogService dialogs, string command, string id,
        CancellationToken ct)
    {
        try
        {
            if (!ReferenceEquals(page, _card) || radio.Client.Session != page.Session || ct.IsCancellationRequested) return;
            string label;
            switch (command)
            {
                case "key" when page.Hotkey is { } key && page.Has("set_hotkey") && page.ShowsHotkey(Local):
                    var picked = await dialogs.PickHotkeyAsync(T("key"), key.Label, "F3", T("keyHint")).WaitAsync(ct);
                    if (picked == null) return;
                    int vk = Hotkeys.Parse(picked);
                    if (vk == key.Vk) return;
                    bool externalGame = await Task.Run(MayHaveExternalGame, ct);
                    ct.ThrowIfCancellationRequested();
                    if (_gameStarted || externalGame || !page.ShowsHotkey(Local))
                    {
                        Reset();
                        return;
                    }
                    label = await radio.SetKeyAsync(key, vk, ct);
                    Publish(radio.Client.Session == null ? new() { Notice = label } :
                        page with { Hotkey = radio.LastHotkey, Notice = label }, ct);
                    return;
                case "login" when page.CanLogin:
                    var local = Local;
                    if (local == null || Target.From(local) != page.Status?.Target ||
                        ModeFor(local, _gameStarted, await Task.Run(MayHaveExternalGame, ct)) != page.Mode)
                    {
                        Reset();
                        return;
                    }
                    var fresh = await radio.ReadAsync(Target.From(local), ct);
                    if (!fresh.CanLogin || fresh.Session != page.Session || fresh.Revision != page.Revision ||
                        fresh.Current?.AccountId != page.Current?.AccountId)
                    {
                        Publish(fresh, ct);
                        return;
                    }
                    label = await LoginAsync(fresh, radio, dialogs, ct);
                    break;
                case "switch" or "remove" or "logout":
                    if (command == "logout" ? page.Current?.AccountId != id :
                        page.Current?.AccountId == id || !page.Accounts.Any(a => a.AccountId == id && (command != "switch" || a.CanSwitch)))
                        return;
                    string method = command == "logout" ? "logout" : command + "_account";
                    if (!page.Has(method)) return;
                    if (!await dialogs.ConfirmAsync(T(command), T(command + "Hint"), T(command), T("cancel"), command != "switch").WaitAsync(ct)) return;
                    ct.ThrowIfCancellationRequested();
                    object parameters = command == "logout" ? new { accountId = id, accountRevision = page.Revision }
                        : new { targetAccountId = id, accountRevision = page.Revision };
                    var reply = await radio.Client.SendAsync(method, parameters, ct);
                    label = reply.Ok ? "" : radio.ErrorLabel(reply);
                    break;
                case "default" or "play" or "shuffle":
                    if (Target.From(Local) != page.Status?.Target) return;
                    if (command == "default")
                    {
                        bool external = await Task.Run(MayHaveExternalGame, ct);
                        if (Local is not { } current || ModeFor(current, _gameStarted, external) != "offline" ||
                            Target.From(current) != page.Status?.Target)
                        {
                            Reset();
                            return;
                        }
                        ct.ThrowIfCancellationRequested();
                    }
                    label = await radio.SelectAsync(page, command, id, DateTimeOffset.UtcNow, ct);
                    break;
                default: return;
            }
            ct.ThrowIfCancellationRequested();
            if (radio.Client.Session != null)
            {
                var refreshed = await radio.ReadAsync(Target.From(Local), ct);
                if (command == "login" && label == "" && refreshed.AccountState != "ready") label = "unconfirmed";
                Publish(refreshed with { Notice = label.Length > 0 ? label : refreshed.Notice }, ct);
            }
            else Reset();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Publish(new() { Notice = "unconfirmed" }, ct); }
        finally { _operation.Release(); }
    }

    internal async Task<string> LoginAsync(Card page, RadioSession radio, IPluginDialogService dialogs, CancellationToken ct,
        Func<int, CancellationToken, Task>? wait = null)
    {
        wait ??= Task.Delay;
        var client = radio.Client;
        var qr = await dialogs.ShowQrDialogAsync(T("login"), T("scan"), T("starting"), ct);
        if (qr == null) return "";
        string loginId = "";
        bool terminal = false, cancelSent = false;
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct, qr.Cancelled);
            if (opening.IsCancellationRequested) return "cancelled";
            Reply start;
            try
            {
                start = await client.SendAsync("login_qr",
                    new { intent = page.Current == null ? "login" : "add", accountRevision = page.Revision }, opening.Token);
            }
            catch (OperationCanceledException) when (qr.Cancelled.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return "cancelled";
            }
            if (!start.Ok) return radio.ErrorLabel(start);
            loginId = start.Result.Text("loginId");
            if (!Radio.ValidId(loginId)) return "failed";
            if (!qr.SetQrRows(start.Result.GetProperty("qrRows").Deserialize<string[]>()!) &&
                !qr.Cancelled.IsCancellationRequested) return "failed";
            int delay = start.Result.GetProperty("pollAfterMs").GetInt32();
            string action = "status";
            qr.SetStatus(T("scan"));
            while (delay is >= 1000 and <= 10000)
            {
                if (qr != null)
                {
                    using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct, qr.Cancelled);
                    try { await wait(delay, pause.Token); }
                    catch (OperationCanceledException) when (qr.Cancelled.IsCancellationRequested) { }
                }
                else if (action == "status") await wait(delay, ct);
                ct.ThrowIfCancellationRequested();
                bool cancelling = qr?.Cancelled.IsCancellationRequested == true;
                cancelSent = cancelling;
                var poll = cancelling ? await client.SendAsync("cancel_login", new { loginId }, ct)
                    : await client.SendAsync("poll_login", new { loginId, action }, ct);
                if (!poll.Ok) return radio.ErrorLabel(poll);
                if (poll.Result.Text("loginId") != loginId) return "unconfirmed";
                string state = poll.Result.Text("state");
                if (state is "confirmed" or "cancelled" or "expired" or "failed")
                {
                    terminal = true;
                    return state == "confirmed" ? "" : state == "expired" ? "qrExpired" : state;
                }
                if (cancelling || state is not ("waiting" or "scanned" or "verifying" or "retry_required")) return "unconfirmed";
                delay = poll.Result.GetProperty("pollAfterMs").GetInt32();
                action = "status";
                if (state == "retry_required")
                {
                    if (qr != null) await qr.DisposeAsync();
                    qr = null;
                    if (!await dialogs.ConfirmAsync(T("retry"), T("verification"), T("retry"), T("cancel")).WaitAsync(ct)) return "";
                    action = "retry_verification";
                }
                else qr?.SetStatus(T(state == "waiting" ? "scan" : state));
            }
            return "unconfirmed";
        }
        finally
        {
            if (qr != null) await qr.DisposeAsync();
            if (!terminal && !cancelSent && !ct.IsCancellationRequested && Radio.ValidId(loginId) && client.Session != null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await client.SendAsync("cancel_login", new { loginId }, deadline.Token); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
