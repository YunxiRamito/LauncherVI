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
    private CancellationTokenSource? _page;
    private Task<bool> _released = Task.FromResult(true);
    private bool _launching;
    private int _repairing;

    // The 0.2 draft has no authenticated helper build yet. Only tests supply a connection.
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
        host.Window.ActiveChanged += VisibilityChanged;
        host.Window.MinimizedChanged += VisibilityChanged;
        Reset();
    }

    public void Shutdown()
    {
        if (_host is not { } host) return;
        if (_mods != null) _mods.Changed -= Changed;
        host.Events.RepositoryChanged -= Changed;
        host.Events.LanguageChanged -= LanguageChanged;
        host.Window.ActiveChanged -= VisibilityChanged;
        host.Window.MinimizedChanged -= VisibilityChanged;
        _host = null;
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
    public void OnGameStarted(LaunchSessionInfo session) { _launching = false; Reset(); }
    public void OnGameExited(GameExitInfo session) { _launching = false; Reset(); }

    private void Reset()
    {
        lock (_gate)
        {
            var old = _page;
            _page = null;
            _card = new();
            old?.Cancel();
            if (old != null) _released = ReleaseAsync(_released, old);
            if (!_launching && _connect != null && _host?.Window is { IsActive: true, IsMinimized: false })
            {
                _page = new();
                _ = MonitorAsync(_released, _page.Token);
            }
        }
        _host?.RequestRefresh();
    }

    private async Task<bool> ReleaseAsync(Task<bool> previous, CancellationTokenSource old)
    {
        bool ok = await previous.ConfigureAwait(false);
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            _session?.Client.Dispose();
            return ok;
        }
        catch (IOException) { return false; }
        finally { _session = null; old.Dispose(); _operation.Release(); }
    }

    private async Task MonitorAsync(Task<bool> released, CancellationToken ct)
    {
        try
        {
            if (!await released.ConfigureAwait(false)) return;
            int backoff = 5;
            while (!ct.IsCancellationRequested)
            {
                int delay = 5;
                if (await _operation.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        ModBridgeSnapshot? local = Local;
                        string mode = local is { IsGameRunning: true, GamePid: > 0 } ? "attached" : "observe";
                        if (_session == null && _connect!(mode) is { } client)
                            _session = new(client, mode);
                        if (_session is { } radio)
                        {
                            Card next = await radio.TickAsync(_card, Target.From(local), ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (radio.Client.Session == null)
                            {
                                radio.Client.Dispose();
                                _session = null;
                                next = new() { Notice = next.Notice };
                            }
                            if (next.Session == null || radio.RetryAfterMs > 0)
                            {
                                delay = Math.Max(backoff, (int)Math.Ceiling(radio.RetryAfterMs / 1000d));
                                backoff = Math.Min(30, backoff * 2);
                            }
                            else backoff = 5;
                            Publish(next, ct);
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
        lock (_gate)
        {
            if (ct.IsCancellationRequested || _page?.Token != ct) return;
            _card = card;
        }
        _host?.RequestRefresh();
    }

    public IEnumerable<WidgetDescriptor> GetWidgets()
    {
        yield return new()
        {
            Id = "radio", Title = "Better Radio", Glyph = "\uE8D6", PreferredWidth = 360, PreferredHeight = 224,
            HideHeader = true, BuiltInSurfaceOnly = true,
            Render = context => WidgetViewBuilder.Build(_card, Local, context.Language, DateTimeOffset.UtcNow, _repairing != 0)
        };
    }

    public bool TryExecuteCommand(string commandId, string? argument)
    {
        if (_host == null) return false;
        switch (commandId)
        {
            case "install": _mods?.OpenWorkshopMod(ModId); return true;
            case "manage": _mods?.OpenInstalledMods(ModId); return true;
            case "refresh": Reset(); return true;
            case "repair":
                if (Local is not { CanRepair: true, Busy: false, EnabledInSelectedRepo: true, HealthStatus: "missing" } mod
                    || string.IsNullOrEmpty(argument) || mod.InstallId != argument) return false;
                _ = RepairAsync();
                return true;
        }
        var card = _card;
        if (argument?.StartsWith(card.Key + "/", StringComparison.Ordinal) != true || _page == null ||
            _session == null || card.Session == null || _dialogs == null || !_operation.Wait(0)) return false;
        _ = ActAsync(card, _session, _dialogs, commandId, argument[(card.Key.Length + 1)..], _page.Token);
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
                case "key" when page.Hotkey is { } key && page.Has("set_hotkey"):
                    var picked = await dialogs.PickHotkeyAsync(T("key"), key.Label, "F3", T("keyHint")).WaitAsync(ct);
                    if (picked == null) return;
                    label = await radio.SetKeyAsync(key, Hotkeys.Parse(picked), ct);
                    break;
                case "login" when page.CanLogin:
                    label = await LoginAsync(page, radio, dialogs, ct);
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
                    if (command != "default" && Target.From(Local) != page.Status?.Target) return;
                    label = await radio.SelectAsync(page, command, id, DateTimeOffset.UtcNow, ct);
                    break;
                default: return;
            }
            ct.ThrowIfCancellationRequested();
            Publish(new() { Notice = label }, ct);
            if (radio.Client.Session != null)
            {
                var refreshed = await radio.ReadAsync(Target.From(Local), ct);
                Publish(refreshed with { Notice = label.Length > 0 ? label : refreshed.Notice }, ct);
            }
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
        bool terminal = false;
        try
        {
            var start = await client.SendAsync("login_qr",
                new { intent = page.Current == null ? "login" : "add", accountRevision = page.Revision }, ct);
            if (!start.Ok) return radio.ErrorLabel(start);
            loginId = start.Result.Text("loginId");
            if (!Radio.ValidId(loginId) || !qr.SetQrRows(start.Result.GetProperty("qrRows").Deserialize<string[]>()!)) return "failed";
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
            if (!terminal && Radio.ValidId(loginId) && client.Session != null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await client.SendAsync("cancel_login", new { loginId }, deadline.Token); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
