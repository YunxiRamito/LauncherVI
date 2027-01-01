using System.Globalization;
using System.IO;
using Windows.UI;
using System.Threading.Channels;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record Call(string Op, string A = "", string? B = null, string? C = null,
        string? D = null, bool Flag = false, string[]? Rows = null, byte[]? Image = null,
        IReadOnlyDictionary<string, string>? Names = null, IReadOnlyDictionary<string, string>? Descriptions = null, AccountRequest? HttpRequest = null);
    private sealed record Result(bool Ok, JsonElement Value);
    private readonly WorkerNetworkSession _networkSession = new();
    private readonly PluginHostFacade _facade;
    private IPluginQrDialog? _qr;
    private TaskCompletionSource<bool>? _picker;

    private void Subscribe()
    {
        _facade.Window.ActiveChanged += Active;
        _facade.Window.MinimizedChanged += Minimized;
        _facade.Events.LanguageChanged += Language;
        _facade.Events.RepositoryChanged += Repository;
        _facade.ModBridge.Changed += Mods;
        _facade.Theme.Changed += ThemeChanged;
        _facade.Account.Changed += AccountChanged;
    }

    private void Unsubscribe()
    {
        Cleanup(() => _facade.Account.Changed -= AccountChanged);
        Cleanup(CloseAccount);
        IDisposable[] subscriptions;
        lock (_subscriptions)
        {
            subscriptions = _subscriptions.Values.ToArray();
            _subscriptions.Clear();
        }
        foreach (var subscription in subscriptions) Cleanup(subscription.Dispose);
        Cleanup(() => _facade.Window.ActiveChanged -= Active);
        Cleanup(() => _facade.Window.MinimizedChanged -= Minimized);
        Cleanup(() => _facade.Events.LanguageChanged -= Language);
        Cleanup(() => _facade.Events.RepositoryChanged -= Repository);
        Cleanup(() => _facade.ModBridge.Changed -= Mods);
        Cleanup(() => _facade.Theme.Changed -= ThemeChanged);
        Cleanup(() => Interlocked.Exchange(ref _qr, null)?.Close());
    }

    private void Active(object? sender, bool value) => _queue.Writer.TryWrite(new("active", value.ToString()));
    private void Minimized(object? sender, bool value) => _queue.Writer.TryWrite(new("minimized", value.ToString()));
    private void Language(object? sender, LanguageChangedEventArgs args) => _queue.Writer.TryWrite(new("language", args.Language));
    private void Repository(object? sender, RepositoryChangedEventArgs args) =>
        _queue.Writer.TryWrite(new("repository", args.RepositoryId, args.RepositoryName));
    private void ThemeChanged(object? sender, ThemeChangedEventArgs args) => _queue.Writer.TryWrite(new("theme"));
    private void Mods(object? sender, EventArgs args) => _queue.Writer.TryWrite(new("mods"));

    private Action<bool> ForwardReceipt(int id)
    {
        var owner = new WeakReference<PluginWorker>(this);
        return held =>
        {
            if (owner.TryGetTarget(out var worker) && !worker._token.IsCancellationRequested)
                worker.Notify(new("mention.receipt", Subscription: id, Active: held));
        };
    }

    // Requests use the original session facade. No reflection or plugin-selected host methods.
    private async Task<object?> HandleAsync(Call call, CallbackBudget? budget)
    {
        _token.ThrowIfCancellationRequested();
        Task<T> Dialog<T>(Func<Task<T>> show) =>
            budget != null && budget == _budget ? budget.HostWaitAsync(show) : show();
        switch (call.Op)
        {
            case "danmaku.frame":
                if (!_plugin.NativeWidget || _overlay == null) return false;
                return await _overlay.PresentAsync(call);
            case "danmaku.network":
                if (!_plugin.NativeWidget || _plugin.DanmakuHttp is not { } http)
                    throw new UnauthorizedAccessException();
                var token = LauncherOnlineStatus.NetworkToken;
                if (Guid.TryParseExact(call.A, "N", out var session) && _networkSession.Matches(session, token))
                    http.Report((token, call.Flag));
                break;
            case "mention.uid":
            case "mention.deferred":
            case "mention.send":
                var notices = _facade.DanmakuNotifications ?? throw new UnauthorizedAccessException();
                if (call.Op == "mention.uid") return notices.CurrentUid;
                if (call.Op == "mention.deferred") return notices.IsDeferred(call.Flag);
                int receipt = int.Parse(call.D!, CultureInfo.InvariantCulture);
                notices.Mention(call.A, call.B!, call.C!, call.Flag, receipt == 0 ? null : ForwardReceipt(receipt));
                break;
            case "picker.begin":
                var picker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (Interlocked.CompareExchange(ref _picker, picker, null) != null) return false;
                _ = WatchPickerAsync(picker, budget);
                return true;
            case "picker.end": Interlocked.Exchange(ref _picker, null)?.TrySetResult(true); break;
            case "publish": _facade.Bus.Publish(call.A, call.B!); break;
            case "topics": return _facade.Bus.KnownTopics;
            case "subscribe":
            case "unsubscribe":
                int id = int.Parse(call.A, CultureInfo.InvariantCulture);
                lock (_subscriptions)
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    if (call.Op == "unsubscribe")
                    {
                        if (_subscriptions.Remove(id, out var old)) old.Dispose();
                        break;
                    }
                    if (_subscriptions.Count >= 128 || _subscriptions.ContainsKey(id)) throw new InvalidDataException();
                    _subscriptions.Add(id, _facade.Bus.Subscribe(call.B!, (sender, body) =>
                        _queue.Writer.TryWrite(new("message.bus", sender, body, Subscription: id))));
                }
                break;
            case "command": _facade.ExecuteCommand(call.A); break;
            case "copy": _facade.CopyToClipboard(call.A); break;
            case "refresh": _queue.Writer.TryWrite(new("render")); break;
            case "widget.font":
                return long.TryParse(call.A, out var viewId) && _slots.TryGetValue(viewId, out var slot)
                    ? await slot.Font(call.B ?? "", call.C ?? "") : null;
            case "theme": return _facade.Theme.Current;
            case "packs": return _facade.Theme.Packs;
            case "activate": return _facade.Theme.ActivateThemePack(call.A);
            case "install": return await _facade.ThemeService.InstallThemePackAsync(call.A, _token);
            case "uninstall": return await _facade.ThemeService.UninstallThemePackAsync(call.A, _token);
            case "keys": return _facade.Theme.OverridableBrushKeys;
            case "brushes": return _facade.Theme.BrushOverrides;
            case "override": return call.B != null && LauncherPluginHost.TryParseColor(call.B, out var color)
                && await _facade.ThemeService.EditBrushAsync(call.A, color, _token);
            case "clearBrush": return await _facade.ThemeService.EditBrushAsync(call.A, null, _token);
            case "clearBrushes": await _facade.ThemeService.EditBrushAsync(null, null, _token); break;
            case "account": return AccountInfo();
            case "account.send": return await SendAccountAsync(call.HttpRequest!);
            case "account.close": CloseRequest(call.A); break;
            case "account.read": return await ReadAccountAsync(call.A);
            case "route": return PluginHttpAccess.CurrentRoute();
            case "load": return _facade.System.ReadLoad();
            case "definitions": return _facade.Mods;
            case "status": return await _facade.ModBridge.GetModStatusAsync(call.A, _token);
            case "workshop": _facade.ModBridge.OpenWorkshopMod(call.A); break;
            case "installed": _facade.ModBridge.OpenInstalledMods(call.A); break;
            case "repair": return await _facade.ModBridge.RequestRepairModAsync(call.A, _token);
            case "channel":
                _facade.Notifications.Register(call.A, call.B!, call.C!, call.Flag, call.Names, call.Descriptions);
                break;
            case "notify": _facade.Notifications.Show(call.A, call.B!, call.C!); break;
            case "notice": _facade.ShowNotice(call.A, call.B ?? ""); break;
            case "confirm": return await Dialog(() => _facade.Dialogs.ConfirmAsync(call.A, call.B!, call.C!, call.D!, call.Flag));
            case "key": return await Dialog(() => _facade.Dialogs.PickHotkeyAsync(call.A, call.B!, call.C, call.D));
            case "qr":
                _qr?.Close();
                var qr = await _facade.Dialogs.ShowQrDialogAsync(call.A, call.B!, call.C, _token);
                if (_token.IsCancellationRequested) { qr?.Close(); return false; }
                _qr = qr;
                return qr != null;
            case "rows": return _qr?.SetQrRows(call.Rows!) == true;
            case "image": _qr?.SetQrImage(call.Image!); break;
            case "payload": _qr?.SetQrText(call.A); break;
            case "message": _qr?.SetStatus(call.A, call.Flag); break;
            case "closed": return _qr?.Cancelled.IsCancellationRequested != false;
            case "close": _qr?.Close(); _qr = null; break;
            case "capability": return _facade.HasCapability(call.A);
            case "info": return _facade.Launcher;
            case "setting":
            case "set":
                var values = _facade.SettingsFor();
                if (values is PluginSettingsStore source && !await source.LoadAsync(_token))
                {
                    if (call.Op == "setting") return call.B ?? "";
                    throw new IOException("Plugin settings unavailable");
                }
                _token.ThrowIfCancellationRequested();
                if (call.Op == "setting") return values.Get(call.A, call.B ?? "");
                values.Set(call.A, call.B!);
                break;
            case "save":
                var settings = _facade.SettingsFor();
                if (settings is PluginSettingsStore store) await store.SaveAsync(_token);
                else await Task.Run(settings.Save, _token);
                break;
            default: throw new InvalidDataException();
        }
        return null;
    }

    private sealed record Message(int Id = 0, Request? Request = null, Reply? Reply = null, Call? Call = null, Result? Result = null, bool? Offline = null, Guid Network = default);
    private sealed class Sender(Stream stream, WorkerNetworkSession? network = null)
    {
        private readonly SemaphoreSlim _lock = new(1);
        private CancellationToken? _network;
        internal async Task Send(Message? message)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (network != null && LauncherOnlineStatus.NetworkToken is var current && current != _network)
                {
                    // A brief offline interval may have ended before this write. Retire the old session first.
                    if (_network.HasValue || current.IsCancellationRequested)
                        await Write(stream, new Message(Offline: true)).ConfigureAwait(false);
                    Guid id = current.IsCancellationRequested ? Guid.Empty : Guid.NewGuid();
                    network.Bind(id, current);
                    if (id != Guid.Empty)
                        await Write(stream, new Message(Offline: false, Network: id)).ConfigureAwait(false);
                    _network = current;
                }
                if (message != null) await Write(stream, message).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }
    }

    private async Task WatchPickerAsync(TaskCompletionSource<bool> picker, CallbackBudget? budget)
    {
        Task<bool> Wait() => picker.Task.WaitAsync(TimeSpan.FromSeconds(170), _token);
        try
        {
            if (budget != null && budget == _budget) await budget.HostWaitAsync(Wait);
            else await Wait();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            if (Interlocked.CompareExchange(ref _picker, null, picker) == picker)
                _queue.Writer.TryComplete(new TimeoutException("Plugin file dialog timed out"));
        }
    }

    private void Receive(Stream input, Sender writer, ChannelWriter<Reply> replies)
    {
        try
        {
            while (!_token.IsCancellationRequested)
            {
                var message = Read<Message>(input, _token);
                if (message.Reply is { } reply)
                {
                    if (!replies.TryWrite(reply)) throw new InvalidDataException();
                    continue;
                }
                var call = message.Call ?? throw new InvalidDataException();
                if (message.Id <= 0 || Interlocked.Increment(ref _inFlight) > 16)
                    throw new InvalidDataException();
                var budget = _budget;
                async void Dispatch(object? state)
                {
                    try
                    {
                        Result result;
                        try { result = new(true, JsonSerializer.SerializeToElement(await HandleAsync(call, budget), ServiceJson)); }
                        catch (Exception) { result = new(false, JsonSerializer.SerializeToElement<object?>(null)); }
                        if (!_token.IsCancellationRequested)
                            await Task.Run(() => writer.Send(new(message.Id, Result: result))).WaitAsync(_token);
                    }
                    catch (Exception) { replies.TryComplete(); }
                    finally { Interlocked.Decrement(ref _inFlight); }
                }
                // Account I/O stays on the pipe reader's background context. Register the request
                // before the next frame can cancel it, even when the UI dispatcher is busy.
                if (_ui == null || call.Op is "account" or "account.send" or "account.read" or "account.close")
                    Dispatch(null);
                else CallbackBudget.Post(_ui, Dispatch, budget);
            }
        }
        catch (Exception e) { replies.TryComplete(e); }
        finally { replies.TryComplete(); }
    }
    private readonly Dictionary<int, IDisposable> _subscriptions = [];
    private int _inFlight;
    // Windows.UI.Color stores its channels in fields. Skip computed properties such as Accent.
    private static readonly JsonSerializerOptions ServiceJson = new() { IncludeFields = true, IgnoreReadOnlyProperties = true };

    private sealed partial class WorkerHost : IPluginServices, IPluginNotifications, IModBridgeService, IPluginDialogService,
        IHostWindowState, ILauncherEvents, IPluginSettings, IThemeService, IPluginBus
    {
        private int _next;
        private bool Stopping => stopping.IsCancellationRequested;
        private async Task<T> Send<T>(Call call)
        {
            stopping.ThrowIfCancellationRequested();
            int id = Interlocked.Increment(ref _next);
            var pending = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!results.TryAdd(id, pending)) throw new InvalidDataException();
            try
            {
                await writer.Send(new(id, Call: call)).WaitAsync(stopping).ConfigureAwait(false);
                var response = await pending.Task.WaitAsync(TimeSpan.FromMinutes(3), stopping).ConfigureAwait(false);
                if (!response.Ok) throw new IOException(call.Op);
                return response.Value.Deserialize<T>(ServiceJson)!;
            }
            finally { results.TryRemove(id, out _); }
        }
        internal Task<byte[]?> ReadFont(long session, string pack, string file, CancellationToken ct) =>
            Send<byte[]?>(new("widget.font", session.ToString(CultureInfo.InvariantCulture), pack, file)).WaitAsync(ct);
        private T Sync<T>(Call call) => Send<T>(call).GetAwaiter().GetResult();
        public string Get(string key, string defaultValue = "") => Sync<string>(new("setting", key, defaultValue));
        public double GetNumber(string key, double defaultValue = 0) =>
            double.TryParse(Get(key), CultureInfo.InvariantCulture, out var value) ? value : defaultValue;
        public bool GetFlag(string key, bool defaultValue = false) =>
            bool.TryParse(Get(key), out var value) ? value : defaultValue;
        public void Set(string key, string value) => Sync<object?>(new("set", key, value));
        public void SetNumber(string key, double value) => Set(key, value.ToString(CultureInfo.InvariantCulture));
        public void SetFlag(string key, bool value) => Set(key, value.ToString());
        public void Save() => Sync<object?>(new("save"));
        private NotificationProxy? _mentions;
        private NotificationProxy Mentions => LazyInitializer.EnsureInitialized(ref _mentions, () => new NotificationProxy(this));

        private sealed class NotificationProxy(WorkerHost host) : IDanmakuNotifications
        {
            internal readonly DanmakuReceipts Receipts = new();
            public long CurrentUid => host.Sync<long>(new("mention.uid"));
            public bool IsDeferred(bool everyone) => host.Sync<bool>(new("mention.deferred", Flag: everyone));
            public void Mention(string messageId, string sender, string original, bool everyone, Action<bool>? delivery)
            {
                int key = Receipts.Register(delivery);
                try
                {
                    host.Sync<object?>(new("mention.send", messageId, sender, original,
                        key.ToString(CultureInfo.InvariantCulture), everyone));
                }
                catch
                {
                    Receipts.Remove(key);
                    throw;
                }
            }
        }

        public T? TryGet<T>() where T : class =>
            typeof(T) == typeof(IDanmakuNotifications) && first.Mentions ? Mentions as T :
            typeof(T) == typeof(IRankBadgeService) ? Badges as T :
            typeof(T) == typeof(IPluginAccount) ? Account as T :
            typeof(T) == typeof(IHttpAccess) ? Http as T :
            typeof(T) == typeof(IFilePickerService) ? Files as T :
            typeof(T) == typeof(IThemeService) ? (HasCapability(PluginCapabilities.ThemeRead) ? this as T : null) :
            typeof(T) == typeof(IStorageService) ? (HasCapability(PluginCapabilities.StorageWrite) ? Storage as T : null) :
            typeof(T) == typeof(ISystemService) ? System as T :
            typeof(T) == typeof(IPluginBus) || typeof(T) == typeof(IPluginHostV8) || typeof(T) == typeof(IModBridgeService) ||
            typeof(T) == typeof(IPluginDialogService) || typeof(T) == typeof(IHostWindowState) ||
            typeof(T) == typeof(IPluginNotifications) || typeof(T) == typeof(ILauncherEvents) ? this as T : null;
        void IPluginNotifications.Register(string id, string name, string description, bool defaultEnabled,
            IReadOnlyDictionary<string, string>? names, IReadOnlyDictionary<string, string>? descriptions) =>
            Sync<object?>(new("channel", id, name, description, Flag: defaultEnabled, Names: names, Descriptions: descriptions));
        void IPluginNotifications.Show(string id, string title, string detail) =>
            Sync<object?>(new("notify", id, title, detail));
        public T Get<T>() where T : class => TryGet<T>() ?? throw new NotSupportedException();
        public bool Has<T>() where T : class => TryGet<T>() != null;
        public ModBridgeSnapshot GetModStatus(string modId) => Sync<ModBridgeSnapshot>(new("status", modId));
        public void OpenWorkshopMod(string modId) => Sync<object?>(new("workshop", modId));
        public void OpenInstalledMods(string? modId = null) => Sync<object?>(new("installed", modId ?? ""));
        public Task<ModBridgeActionResult> RequestRepairModAsync(string modId, CancellationToken cancellation = default) =>
            Send<ModBridgeActionResult>(new("repair", modId)).WaitAsync(cancellation);
        public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive = false) =>
            Send<bool>(new("confirm", title, message, confirmText, cancelText, destructive));
        public Task<string?> PickHotkeyAsync(string title, string currentKey, string? defaultKey = "F3", string? hint = null) =>
            Send<string?>(new("key", title, currentKey, defaultKey, hint));
        public async Task<IPluginQrDialog?> ShowQrDialogAsync(string title, string subtitle, string? initialStatus = null,
            CancellationToken cancellation = default) =>
            await Send<bool>(new("qr", title, subtitle, initialStatus)) ? new Qr(this, cancellation) : null;

        public bool IsActive { get; private set; } = first.Active;
        public bool IsMinimized { get; private set; } = first.Minimized;
        public event EventHandler<bool>? ActiveChanged;
        public event EventHandler<bool>? MinimizedChanged;
        public event EventHandler<LanguageChangedEventArgs>? LanguageChanged;
        public event EventHandler<RepositoryChangedEventArgs>? RepositoryChanged;
        private async Task<string?> PickAsync(PluginPathRequest request)
        {
            if (!await Send<bool>(new("picker.begin"))) return null;
            try
            {
                var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    try
                    {
                        result.TrySetResult(LauncherPluginFileDialog.Show(0, request.Kind, request.Title,
                            request.SuggestedFileName, request.Patterns));
                    }
                    catch (Exception error) { result.TrySetException(error); }
                }) { IsBackground = true };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                return await result.Task;
            }
            finally { await Send<object?>(new("picker.end")); }
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Action<string, string>> _handlers = new();
        private int _subscriptionId;
        public IReadOnlyList<string> KnownTopics => Sync<string[]>(new("topics"));
        public void Publish(string topic, string payload) => Sync<object?>(new("publish", topic, payload));
        public IDisposable Subscribe(string topic, Action<string, string> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            int id = Interlocked.Increment(ref _subscriptionId);
            _handlers[id] = handler;
            try
            {
                Sync<object?>(new("subscribe", id.ToString(CultureInfo.InvariantCulture), topic));
                return new BusSubscription(this, id);
            }
            catch
            {
                _handlers.TryRemove(id, out _);
                throw;
            }
        }
        private sealed class BusSubscription(WorkerHost host, int id) : IDisposable
        {
            public void Dispose()
            {
                // Host revocation already releases every subscription before Shutdown.
                if (!host._handlers.TryRemove(id, out _) || host.Stopping) return;
                try { host.Sync<object?>(new("unsubscribe", id.ToString(CultureInfo.InvariantCulture))); }
                catch (OperationCanceledException) when (host.Stopping) { }
            }
        }
        public ThemeSnapshot Current => Sync<ThemeSnapshot>(new("theme"));
        public IReadOnlyList<ThemePackInfo> Packs => Sync<ThemePackInfo[]>(new("packs"));
        public bool ActivateThemePack(string id) => Sync<bool>(new("activate", id));
        public Task<ThemePackInfo?> InstallThemePackAsync(string path) => Send<ThemePackInfo?>(new("install", path));
        public bool UninstallThemePack(string id) => Sync<bool>(new("uninstall", id));
        public IReadOnlyList<string> OverridableBrushKeys => Sync<string[]>(new("keys"));
        public IReadOnlyDictionary<string, Color> BrushOverrides => Sync<Dictionary<string, Color>>(new("brushes"));
        public bool OverrideBrush(string key, Color color) => Sync<bool>(new("override", key, LauncherPluginHost.FormatColor(color)));
        public bool ClearBrushOverride(string key) => Sync<bool>(new("clearBrush", key));
        public void ClearBrushOverrides() => Sync<object?>(new("clearBrushes"));
        private event EventHandler<ThemeChangedEventArgs>? ThemeUpdated;
        event EventHandler<ThemeChangedEventArgs>? IThemeService.Changed
        {
            add => ThemeUpdated += value;
            remove => ThemeUpdated -= value;
        }
        public event EventHandler? Changed;
        internal void Notify(Request request)
        {
            switch (request.Op)
            {
                case "mention.receipt":
                    _mentions?.Receipts.Deliver(request.Subscription, request.Active);
                    break;
                case "account": AccountUpdated?.Invoke(this, EventArgs.Empty); break;
                case "active":
                    IsActive = bool.Parse(request.Id);
                    ActiveChanged?.Invoke(this, IsActive);
                    break;
                case "minimized":
                    IsMinimized = bool.Parse(request.Id);
                    MinimizedChanged?.Invoke(this, IsMinimized);
                    break;
                case "language":
                    Language = request.Id;
                    LanguageChanged?.Invoke(this, new(Language));
                    break;
                case "repository": RepositoryChanged?.Invoke(this, new(request.Id, request.Argument!)); break;
                case "message.bus":
                    if (_handlers.TryGetValue(request.Subscription, out var handler)) handler(request.Id, request.Argument!);
                    break;
                case "theme": ThemeUpdated?.Invoke(this, new(Current)); break;
                case "mods": Changed?.Invoke(this, EventArgs.Empty); break;
            }
        }

        private sealed class Qr : IPluginQrDialog
        {
            private readonly WorkerHost _host;
            private readonly CancellationTokenSource _stop;
            public Qr(WorkerHost host, CancellationToken token)
            {
                _host = host;
                _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                _ = ObserveAsync();
            }
            public CancellationToken Cancelled => _stop.Token;
            private async Task ObserveAsync()
            {
                try
                {
                    while (!Cancelled.IsCancellationRequested)
                    {
                        await Task.Delay(400, Cancelled);
                        if (await _host.Send<bool>(new("closed"))) break;
                    }
                }
                catch (Exception) { }
                finally { _stop.Cancel(); }
            }
            public void SetQrImage(byte[] pngBytes) => _host.Sync<object?>(new("image", Image: pngBytes));
            public void SetQrText(string payload) => _host.Sync<object?>(new("payload", payload));
            public bool SetQrRows(IReadOnlyList<string> rows) => _host.Sync<bool>(new("rows", Rows: rows.ToArray()));
            public void SetStatus(string status, bool isError = false) => _host.Sync<object?>(new("message", status, Flag: isError));
            public void Close() { _stop.Cancel(); _host.Sync<object?>(new("close")); }
            public ValueTask DisposeAsync() { Close(); return ValueTask.CompletedTask; }
        }
    }
}
