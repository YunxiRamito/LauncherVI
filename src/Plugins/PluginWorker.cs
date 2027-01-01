using System.Diagnostics;
using System.IO;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

// A single reader owns the process and pipe. No plugin calls on the dispatcher.
internal sealed partial class PluginWorker : IDisposable, ICommandProviderV10, ILaunchHandoffObserver
{
    internal const string Switch = "--plugin-worker";
    private sealed record Request(string Op, string Id = "", string? Argument = null,
        PluginManifest? Manifest = null, string? Folder = null, bool Active = false, bool Minimized = false, bool Mentions = false, bool Danmaku = false, bool Compatibility = false,
        LaunchSessionInfo? Launch = null, GameExitInfo? Exit = null, GameProcessEvent? ProcessEvent = null,
        [property: System.Text.Json.Serialization.JsonIgnore] TaskCompletionSource<bool>? Ack = null,
        ModLaunchContext? Mod = null, int ModVersion = 0, int Subscription = 0, Area? Geometry = null, SurfaceInput? Surface = null, Submission? Submit = null, PanelAction? Panel = null, int Caret = -1, MentionPick? Pick = null,
        [property: System.Text.Json.Serialization.JsonIgnore] TaskCompletionSource<ModContribution?>? Contribution = null,
        ViewPlacement? Placement = null);
    private sealed record Card(string Id, string Title, string Glyph, double Width, double Height, bool Private, bool HideHeader, Dictionary<string, string> Titles, UiNode? Body, bool HasView = false);
    private sealed record Command(string Id, string Title, string Glyph, string Description);
    private enum BootPhase { None, RuntimeReady, DispatcherStarting, DispatcherReady }
    private sealed record Reply(Card[] Cards, Command[] Commands, bool Observer, bool Handoff, bool ProcessObserver, bool? Released,
        ModDefinition[]? Mods, ModContribution? Contribution, OverlayFrame? Overlay, bool Native, SurfaceFrame? Surface = null,
        ViewResult? View = null, BootPhase Boot = BootPhase.None);
    private readonly Channel<Request> _queue = Channel.CreateBounded<Request>(32);
    private readonly CancellationTokenSource _stop = new();
    private readonly LoadedPlugin _plugin;
    private readonly Action<PluginWorker> _changed;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly CancellationToken _token;


    private readonly Request _first;
    internal PluginWorker(LoadedPlugin plugin, PluginHostFacade facade, string language, Action<PluginWorker> changed)
    {
        _plugin = plugin;
        _facade = facade;
        _first = new("start", language, Manifest: plugin.Manifest, Folder: plugin.Folder,
            Active: facade.Window.IsActive,
            Minimized: facade.Window.IsMinimized, Mentions: facade.DanmakuNotifications != null, Danmaku: plugin.NativeWidget, Compatibility: plugin.Compatibility);
        _changed = changed;
        _token = _stop.Token;
        try { Subscribe(); }
        catch
        {
            Dispose();
            throw;
        }
    }

#if DEBUG
    internal int ChildProcessId { get; private set; }
    internal Task? ReaderCompletion { get; private set; }
#endif
    internal void Start(SemaphoreSlim boots) => _ = Task.Run(() => RunAsync(boots), _token);

    public bool TryExecuteCommand(string commandId, string? argument)
    {
        var command = new Request("command", commandId, argument);
        return _overlay?.DeferCommand(command) == true || _queue.Writer.TryWrite(command);
    }

    private int _overflow;

    private void Notify(Request request)
    {
        if (_queue.Writer.TryWrite(request) || !_queue.Writer.TryComplete(new IOException("Plugin queue full"))) return;
        Volatile.Write(ref _overflow, 1);
        Revoke();
    }

    internal void SettingsChanged() => Notify(new("settings"));
#if MODULE_FAULT_TESTS
    internal void ProbeDanmakuFault(string mode) => Notify(new("probe.danmaku", mode));
#endif
    private sealed class ProcessObserver(PluginWorker worker) : IGameProcessObserver
    {
        public void OnGameProcessChanged(GameProcessEvent change)
        {
            worker.Notify(new("process", ProcessEvent: change));
        }
    }

    internal async Task<ModContribution?> ContributeAsync(ModLaunchContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<ModContribution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The reader skips completed requests even if the UI dispatcher is stalled.
        using var cancelled = token.Register(() => completion.TrySetCanceled(token));
        if (!_queue.Writer.TryWrite(new("mods.launch", Mod: context, ModVersion: _plugin.ModVersion, Contribution: completion)))
            throw new IOException("Plugin worker unavailable");
        using var stopped = _token.Register(() => completion.TrySetCanceled(_token));
        try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        finally { completion.TrySetCanceled(); }
    }

    public void OnGameLaunching(LaunchSessionInfo session) => Notify(new("launch", Launch: session));
    public void OnGameStarted(LaunchSessionInfo session) => Notify(new("started", Launch: session));
    public void OnGameExited(GameExitInfo session) => Notify(new("exit", Exit: session));
    public async Task<bool> PrepareForGameLaunchAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new("release", Guid.NewGuid().ToString("N"), Ack: ack))) return false;
        using var stopped = _token.Register(() => ack.TrySetResult(false));
        using var cancelled = cancellation.Register(() => ack.TrySetCanceled(cancellation));
        try { return await ack.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { ack.TrySetResult(false); return false; }
    }

    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Revoke();
        Cleanup(() => _overlay?.Detach());
        Cleanup(() => _surface?.Detach());
        Unsubscribe();
    }

    private void Cleanup(Action action) => PluginCallbacks.Run(action, error =>
        LauncherLog.Write("plugins", $"{_plugin.Manifest.Id} cleanup: {error.Message}"));

    private void Revoke()
    {
        _queue.Writer.TryComplete();
        _initialSnapshot.TrySetResult(false);
        _ = CancelAsync();
    }

    private async Task CancelAsync()
    {
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { LauncherLog.Write("plugins", error.Message); }
    }

    private Task Publish(Action update, bool failure = false)
    {
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Apply(object? state)
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || (!failure && _token.IsCancellationRequested)) return;
                update();
                _changed(this);
            }
            catch (Exception e) { LauncherLog.Write("plugins", e.Message); }
            finally { applied.TrySetResult(); }
        }
        if (_ui is null) Apply(null);
        else
        {
            try { CallbackBudget.Post(_ui, Apply, null); }
            catch (Exception error) when (failure)
            {
                // The worker is already revoked. Never retry UI cleanup on the pipe thread.
                applied.TrySetResult();
                LauncherLog.Write("plugins", $"{_plugin.Manifest.Id} failure notification rejected: {error.Message}");
            }
        }
        return applied.Task;
    }

    internal CancellationToken Lifetime => _token;
    internal bool StartupTimedOut { get; private set; }

    private volatile CallbackBudget? _budget;

    private async Task RunAsync(SemaphoreSlim boots)
    {
        bool booting = false;
        bool receivedInitialReply = false;
        bool childExited = false;
        try
        {
            await boots.WaitAsync(_token);
            booting = true;
            var start = new ProcessStartInfo(Path.ChangeExtension(typeof(PluginWorker).Assembly.Location, ".exe"))
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true, ArgumentList = { Switch }
            };
            if (_token.IsCancellationRequested) return;
            using var child = Process.Start(start) ?? throw new IOException();
            _workerPid = child.Id;
#if DEBUG
            ChildProcessId = child.Id;
#endif
            var writer = new Sender(child.StandardInput.BaseStream, _networkSession);
            // Keep network cancellation out of the plugin callback queue, including during a blocked HTTP call.
            var changes = Channel.CreateBounded<bool>(1);
            void NetworkChanged() => changes.Writer.TryWrite(true);
            async Task ForwardNetworkAsync()
            {
                try
                {
                    await foreach (bool _ in changes.Reader.ReadAllAsync(_token))
                        await writer.Send(null).WaitAsync(_token);
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) { _queue.Writer.TryComplete(error); }
            }
            var input = child.StandardOutput.BaseStream;
            var readHandle = (input as FileStream)?.SafeFileHandle;
            Task? reader = null;
            LauncherOnlineStatus.Changed += NetworkChanged;
            try
            {
                _ = ForwardNetworkAsync();
                // A cold native worker can send two dispatcher markers followed by its first frame.
                var replies = Channel.CreateBounded<Reply>(3);
                // A launched application can inherit stdout and keep the pipe open after
                // the worker has died. Revoke all service waits on process exit as well.
                void WorkerExited(object? sender, EventArgs args)
                {
                    if (_queue.Writer.TryComplete(new EndOfStreamException())) _ = CancelAsync();
                }
                child.Exited += WorkerExited;
                child.EnableRaisingEvents = true;
                var exit = reader = StartPipeReader(() => Receive(input, writer, replies.Writer));
#if DEBUG
                ReaderCompletion = exit;
#endif
                // Pay for process creation and CLR startup before starting the DLL's callback clock.
                var bootLimit = TimeSpan.FromSeconds(12);
                var bootStart = Stopwatch.GetTimestamp();
                var ready = await replies.Reader.ReadAsync(_token).AsTask().WaitAsync(bootLimit, _token);
                if (ready.Boot != BootPhase.RuntimeReady) throw new InvalidDataException("Missing worker startup acknowledgement");
                var dispatcherLimit = bootLimit - Stopwatch.GetElapsedTime(bootStart);
                // Release before sending start. Even a hanging Initialize cannot occupy a boot slot.
                booting = false;
                boots.Release();
                async Task<Reply> Exchange(Request request, CallbackBudget budget)
                {
                    await writer.Send(new(Request: request));
                    // A release has one acknowledgement followed by the usual view snapshot.
                    if (request.Ack is { } ack)
                    {
                        var received = replies.Reader.ReadAsync(_token).AsTask();
                        // Cancellation must reach the running callback without waiting behind it.
                        // Drain its reply even when its caller has already moved on.
                        if (await Task.WhenAny(received, ack.Task) == ack.Task && !received.IsCompleted)
                        {
                            _token.ThrowIfCancellationRequested();
                            await writer.Send(new(Request: new("release.cancel", request.Id)));
                        }
                        var result = await received;
                        ack.TrySetResult(result.Released ?? throw new InvalidDataException());
                    }
                    var snapshot = await replies.Reader.ReadAsync(_token);
                    // Only a single dispatcher bootstrap is allowed, and only on the first exchange.
                    // CLR and WinUI share the startup budget. Initialize, GetWidgets and rendering
                    // stay on the same callback clock on both sides of this wait.
                    if (request.Op == "start" && snapshot.Boot == BootPhase.DispatcherStarting)
                    {
                        if (dispatcherLimit <= TimeSpan.Zero) throw new TimeoutException();
                        var started = await budget.HostWaitAsync(() =>
                            replies.Reader.ReadAsync(_token).AsTask().WaitAsync(dispatcherLimit, _token));
                        if (started.Boot != BootPhase.DispatcherReady) throw new InvalidDataException();
                        snapshot = await replies.Reader.ReadAsync(_token);
                    }
                    return snapshot.Boot == BootPhase.None && snapshot.Released is null
                        ? snapshot : throw new InvalidDataException();
                }
                bool native = false;
                // Keep at most eight dispatcher callbacks and one latest ordinary snapshot.
                // Native updates carry interaction feedback and must stay in order.
                const int maxPending = 8;
                var pending = new Queue<Task>(maxPending);
                Task? capacity = null;
                Action? latest = null;
                async Task<Request?> NextAsync()
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(_token);
                    if (native) wait.CancelAfter(TimeSpan.FromSeconds(2));
                    var next = _queue.Reader.WaitToReadAsync(wait.Token).AsTask();
                    while (pending.Count == maxPending)
                    {
                        capacity ??= pending.Peek().WaitAsync(CallbackBudget.HostLimit, _token);
                        if (!native && !capacity.IsCompleted && await Task.WhenAny(capacity, exit, next) == next)
                            break;
                        if (await Task.WhenAny(capacity, exit) == exit) throw new EndOfStreamException();
                        await capacity;
                        capacity = null;
                        _ = pending.Dequeue();
                        if (latest != null)
                        {
                            pending.Enqueue(Publish(latest));
                            latest = null;
                        }
                    }
                    if (await Task.WhenAny(next, exit) == exit) throw new EndOfStreamException();
                    try { return await next && _queue.Reader.TryRead(out var item) ? item : null; }
                    catch (OperationCanceledException) when (wait.IsCancellationRequested && !_token.IsCancellationRequested)
                    {
                        return new Request("probe");
                    }
                }

                byte[]? priorCards = null;
                Card[]? stableCards = null;
                var request = _first;
                while (true)
                {
                    if (request.Op == "draft.pending")
                        request = Interlocked.Exchange(ref _pendingDraft, null) ?? throw new InvalidDataException();
                    if (request.Op == "surface")
                        request = request with { Surface = Interlocked.Exchange(ref _pendingSurface, null) };
                    if (request.Op == "geometry")
                        request = request with { Geometry = Interlocked.Exchange(ref _pendingArea, null) };
                    if (request.Contribution != null && request.ModVersion != _plugin.ModVersion)
                    {
                        request.Contribution.TrySetCanceled();
                    }
                    else
                    {
                        var budget = _budget = new CallbackBudget();
                        Reply reply;
                        try { reply = await budget.WaitAsync(Exchange(request, budget), _token); }
                        finally { _budget = null; }
                        if (request.Op == "start")
                        {
                            receivedInitialReply = true;
                            if (_plugin.NativeWidget) LauncherLog.Write("plugins", $"Danmaku worker ready pid={child.Id}");
                        }
                        native = reply.Native;
                        if (request.Op == "view")
                        {
                            if (reply.View is { } result)
                                _ui?.Post(_ => ApplyView(result), null);
                            goto NextRequest;
                        }
                        // Geometry updates also carry a complete snapshot. Preserve immutable
                        // node identity across identical replies within one worker session.
                        if (reply.Overlay?.Live == true && reply.Cards.Length > 0)
                        {
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply.Cards);
                            if (stableCards != null && bytes.AsSpan().SequenceEqual(priorCards))
                                reply = reply with { Cards = stableCards };
                            else
                            {
                                priorCards = bytes;
                                stableCards = reply.Cards;
                            }
                        }
                        if (request.Op != "probe" || reply.Cards.Length != 0 || reply.Overlay != null || reply.Surface != null)
                        {
                            if (reply.Cards.Length > 64 || reply.Commands.Length > 128) throw new InvalidDataException();
                            request.Contribution?.TrySetResult(reply.Contribution);
                            bool clicked = request.Op == "surface.click";
                            bool starting = request.Op == "start";
                            void ApplySnapshot()
                            {
                                if (reply.Surface is { } surface)
                                {
                                    _surface ??= new SurfaceProxy(this);
                                    _plugin.SurfaceProvider = _surface;
                                    _surface.Update(surface, clicked);
                                }
                                if (reply.Overlay is { } frame)
                                {
                                    _overlay ??= new OverlayProxy(this);
                                    _plugin.OverlayProvider = _overlay;
                                    _overlay.Update(frame);
                                }
                                if (reply.Mods != null)
                                {
                                    _plugin.WorkerMods = reply.Mods;
                                    LauncherPluginHost.CrossCheckMods(_plugin.Manifest, () => reply.Mods);
                                }
                                if (reply.Observer || reply.ProcessObserver)
                                    _plugin.LaunchNotifications ??= new(this, (_, e) => LauncherLog.Write("plugins", e.Message),
                                        reply.Handoff, reply.ProcessObserver ? new ProcessObserver(this) : null);
                                var cards = Array.ConvertAll(reply.Cards, c =>
                                    new WidgetDescriptor { Id = c.Id, Title = c.Title, Glyph = c.Glyph,
                                        PreferredWidth = c.Width, PreferredHeight = c.Height, BuiltInSurfaceOnly = c.Private,
                                        Titles = c.Titles, HideHeader = c.HideHeader, Body = c.Body,
                                        Render = c.HasView ? _ => c.Body ?? new UiNode() : null,
                                        CreateView = c.HasView ? ViewFactory(c) : null });
                                var commands = Array.ConvertAll(reply.Commands, c =>
                                    new PluginCommand { Id = c.Id, Title = c.Title, Glyph = c.Glyph,
                                        Description = c.Description, Execute = () => TryExecuteCommand(c.Id, null) });
                                _plugin.SetWorkerContent(cards, commands);
                                if (starting) _initialSnapshot.TrySetResult(true);
                            }
                            if (pending.Count == maxPending)
                                latest = ApplySnapshot;
                            else
                                pending.Enqueue(Publish(ApplySnapshot));
                        }
                    }
                    NextRequest:
                    do
                    {
                        if (await NextAsync() is not { } item) return;
                        request = item;
                    } while (request.Ack?.Task.IsCompleted == true || request.Contribution?.Task.IsCompleted == true);
                }
            }
            // The exit event can cancel an outstanding wait before pipe EOF is
            // delivered. Both paths mean the child disconnected unexpectedly.
            catch (Exception error) when (error is OperationCanceledException or ChannelClosedException or IOException &&
                child.HasExited)
            {
                throw new EndOfStreamException("Plugin worker exited.", error);
            }
            finally
            {
                LauncherOnlineStatus.Changed -= NetworkChanged;
                changes.Writer.TryComplete();
                Revoke();
                await StopPipeReaderAsync(readHandle, reader);
                if (!child.HasExited)
                {
                    try { await writer.Send(new(Request: new("stop"))).WaitAsync(TimeSpan.FromMilliseconds(150)); }
                    catch (Exception) { }
                    var exited = child.WaitForExitAsync();
                    try { await exited.WaitAsync(TimeSpan.FromMilliseconds(400)); }
                    catch (TimeoutException)
                    {
                        // A worker may have started an independent application, including the game.
                        try { child.Kill(); }
                        catch (InvalidOperationException) when (child.HasExited) { }
                        await exited.WaitAsync(TimeSpan.FromSeconds(1));
                    }
                }
                childExited = true;
            }
        }
        catch (Exception e)
        {
            Revoke();
            _ = Publish(() =>
            {
                StartupTimedOut = !receivedInitialReply && childExited && e is TimeoutException;
                _plugin.Enabled = false;
                _plugin.ReleaseReferences();
                _plugin.Error = Volatile.Read(ref _overflow) != 0 ? "Plugin worker: notification queue full" : $"Plugin worker: {e.GetType().Name}";
                LauncherLog.Write("plugins", $"{_plugin.Manifest.Id} {_plugin.Error}");
            }, failure: true);
        }
        finally { if (booting) boots.Release(); }
    }

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
        {
            Modifiers = { info =>
            {
                if (info.Type == typeof(ModContribution))
                    info.PreferredPropertyObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate;
            } }
        }
    };

    private const int Limit = 512 * 1024;
    private static async Task Write<T>(Stream pipe, T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > Limit) throw new InvalidDataException();
        await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length)).ConfigureAwait(false);
        await pipe.WriteAsync(bytes).ConfigureAwait(false);
        await pipe.FlushAsync().ConfigureAwait(false);
    }

    // Redirected standard streams are synchronous pipes on Windows. ReadAsync can
    // occupy one pool thread per idle DLL and starve unrelated launches and timers.
    // Keep one blocking reader per pipe and leave callback execution on its owner.
    private static Task StartPipeReader(Action receive) => Task.Factory.StartNew(receive,
        CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private static T Read<T>(Stream pipe, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> prefix = stackalloc byte[4];
        pipe.ReadExactly(prefix);
        int count = BitConverter.ToInt32(prefix);
        if (count is <= 0 or > Limit) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        byte[] bytes = new byte[count];
        pipe.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return JsonSerializer.Deserialize<T>(bytes, WireOptions) ?? throw new InvalidDataException();
    }

    internal static int Run(string[] args)
    {
        try
        {
            if (args.Length != 1) return 2;
            using var input = Console.OpenStandardInput();
            var network = new WorkerNetworkSession();
            var inbox = Channel.CreateBounded<Request>(1);
            var results = new ConcurrentDictionary<int, TaskCompletionSource<Result>>();
            var lifetime = new ChildLifetime();
            _ = StartPipeReader(() =>
            {
                try
                {
                    while (true)
                    {
                        var message = Read<Message>(input);
                        if (message.Offline is bool offline)
                        {
                            LauncherOnlineStatus.SetManualOffline(offline);
                            network.Bind(message.Network, LauncherOnlineStatus.NetworkToken);
                        }
                        else if (message.Result != null)
                        {
                            if (results.TryGetValue(message.Id, out var pending)) pending.TrySetResult(message.Result);
                        }
                        else if (message.Request is { } request && lifetime.Receive(request))
                            inbox.Writer.WriteAsync(request).AsTask().GetAwaiter().GetResult();
                    }
                }
                catch (Exception) { Environment.Exit(1); }
            });
            Request Next() => inbox.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
            using var output = Console.OpenStandardOutput();
            Console.SetOut(TextWriter.Null);
            var writer = new Sender(output);
            void Signal(BootPhase phase) => writer.Send(new(Reply: new Reply([], [], false, false, false,
                null, null, null, null, false, Boot: phase))).GetAwaiter().GetResult();
            Signal(BootPhase.RuntimeReady);
            var first = Next();
            // Closing during the bootstrap handshake can make stop the first request.
            if (first.Op == "stop") return 0;
            if (first.Op != "start" || first.Manifest is not { } manifest || first.Folder is not { } folder) return 3;
            if (!LauncherPaths.TryResolveFileInside(folder, manifest.EntryAssembly, out var path)) return 3;
            ILauncherPlugin instance = null!;
            var host = new WorkerHost(first, writer, results, network, lifetime.Stopping);
            ModContribution? contribution = null;
            ModDefinition[]? mods = null;
            WidgetDescriptor[] widgets = [];
            PluginCommand[] commands = [];
            NativeViews? native = null;

            bool Initialize()
            {
                var context = new PluginLoadContext(path, file => LauncherPaths.TryResolveFileInside(folder, file, out _));
                var assembly = context.LoadManaged(path);
                var type = manifest.EntryType.Length > 0 ? assembly.GetType(manifest.EntryType, true)! :
                    assembly.GetTypes().First(t => !t.IsAbstract && typeof(ILauncherPlugin).IsAssignableFrom(t));
                instance = (ILauncherPlugin)Activator.CreateInstance(type)!;
                try
                {
                    instance.Initialize(host);
                    mods = (instance as IModProvider)?.GetMods().Take(129).ToArray();
                    widgets = (instance as IWidgetProvider)?.GetWidgets().Take(65).ToArray() ?? [];
                    commands = (instance as ICommandProvider)?.GetCommands().Take(129).ToArray() ?? [];
                    if (mods is { Length: > 128 } || widgets.Length > 64 || commands.Length > 128)
                        throw new NotSupportedException();
                    return true;
                }
                catch
                {
                    try { instance.Shutdown(); }
                    catch (Exception error) { Console.Error.WriteLine(error); }
                    throw;
                }
            }

            void Execute(string id, string? argument)
            {
                if ((instance as ICommandProviderV10)?.TryExecuteCommand(id, argument) != true)
                    commands.FirstOrDefault(c => c.Id == id)?.Execute?.Invoke();
            }

            if (!first.Compatibility)
            {
                Initialize();
                if (!widgets.Any(w => NeedsNative(w) || HasWidgetView(w)) &&
                    instance is not (IOverlaySurfaceProvider or ISurfaceProvider)) return Exchange();
            }
            Signal(BootPhase.DispatcherStarting);
            native = new NativeViews(Execute);
            return native.Run(() =>
            {
                // Application.Start may still be installing XAML resources when
                // this background loop starts. Verify the queue can dispatch.
                native.Invoke(static () => true);
                Signal(BootPhase.DispatcherReady);
#if MODULE_FAULT_TESTS
                if (first.Danmaku && Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_DANMAKU_RELOAD") == "1")
                {
                    string stall = Path.Combine(LauncherPaths.DataDir, "stall-danmaku");
                    if (File.Exists(stall))
                    {
                        File.Move(stall, stall + "-" + Environment.ProcessId);
                        Thread.Sleep(Timeout.Infinite);
                    }
                }
#endif
                if (first.Compatibility) native.Invoke(Initialize);
                return Exchange();
            });

            T OnViewThread<T>(Func<T> work) => native == null ? work() : native.Invoke(work);

            int Exchange()
            {
                try { ProcessRequests(); }
                catch (OperationCanceledException) when (lifetime.Stopping.IsCancellationRequested) { }
                finally
                {
                    try { native?.Release(); }
                    finally { OnViewThread(() => { instance.Shutdown(); return true; }); }
                }
                return 0;
            }

            void ProcessRequests()
            {
                var overlay = instance as IOverlaySurfaceProvider;
                var surface = instance as ISurfaceProvider;
                Area? area = null;
                SurfaceInput? inputFrame = null;
                while (!lifetime.Stopping.IsCancellationRequested)
                {
                    var reply = OnViewThread(Snapshot);
                    Reply Snapshot()
                    {
                        native?.BeginSnapshot();
                        return new Reply(widgets.Select(w => new Card(w.Id, w.Title, w.Glyph, w.PreferredWidth,
                            w.PreferredHeight, w.BuiltInSurfaceOnly, w.HideHeader, w.Titles,
                            NeedsNative(w) ? native!.Render(w, host.WidgetContext(w)) : host.Render(w),
                            HasWidgetView(w))).ToArray(),
                            commands.Select(c => new Command(c.Id, c.Title, c.Glyph, c.Description)).ToArray(), instance is ILaunchObserver, instance is ILaunchHandoffObserver,
                            instance is IGameProcessObserver, null, mods, contribution,
                            overlay == null ? null : native!.RenderOverlay(overlay, host, area), native != null,
                            surface == null ? null : native!.RenderSurface(surface, host, inputFrame));
                    }
                    writer.Send(new(Reply: reply)).GetAwaiter().GetResult();
                    mods = null;
                    contribution = null;
                    var request = Next();
                    while (request.Op is "probe" or "view" && native != null)
                    {
                        var pong = native.Invoke(() =>
                        {
                            if (request.Placement is { } placement)
                            {
                                var index = Array.FindIndex(widgets, w => w.Id == request.Id);
                                if (!placement.Overlay && index < 0) throw new InvalidDataException();
                                var result = placement.Overlay
                                    ? native.Place(null, host, null, placement)
                                    : native.Place(widgets[index], host, reply.Cards[index].Body, placement);
                                return new Reply([], [], false, false, false, null, null, null, null, true, View: result);
                            }
                            if (!native.Dirty) return new Reply([], [], false, false, false, null, null, null, null, true);
                            native.BeginSnapshot(repaint: true);
                            reply = reply with
                            {
                                Mods = null, Contribution = null,
                                Cards = reply.Cards.Select((card, i) => NeedsNative(widgets[i])
                                    ? card with { Body = native.Repaint(widgets[i]) } : card).ToArray(),
                                Overlay = overlay == null ? null : native.RenderOverlay(overlay, host, null),
                                Surface = surface == null ? null : native.RenderSurface(surface, host, null)
                            };
                            return reply;
                        });
                        writer.Send(new(Reply: pong)).GetAwaiter().GetResult();
                        request = Next();
                    }
                    if (request.Op == "stop") break;
                    area = request.Geometry;
                    inputFrame = request.Surface;
                    OnViewThread(() =>
                    {
#if MODULE_FAULT_TESTS
                        if (request.Op == "probe.danmaku" && first.Danmaku && request.Id is "exit" or "hang" &&
                            Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_DANMAKU") == "1")
                        {
                            File.WriteAllText(Path.Combine(LauncherPaths.DataDir, "danmaku-" + request.Id), Environment.ProcessId.ToString());
                            if (request.Id == "exit") Environment.Exit(71);
                            Thread.Sleep(Timeout.Infinite);
                        }
#endif
                        if (first.Danmaku && request.Op == "danmaku.visible") native?.SetVisible(request.Active);
                        if (first.Danmaku && request.Op == "danmaku.submit" && request.Submit != null)
                            native?.Submit(request.Submit);
                        if (first.Danmaku && request.Op == "danmaku.edit") native?.EditDraft(request.Id, request.Argument, request.Caret);
                        if (first.Danmaku && request.Op == "danmaku.mention" && request.Pick != null) native?.PickMention(request.Pick);
                        if (first.Danmaku && request.Op == "danmaku.panel" && request.Panel != null) native?.HandlePanel(request.Panel);
                        if (first.Danmaku && request.Op == "danmaku.toggle") native?.ToggleBubble(request.Id);
                        if (first.Danmaku && request.Op == "danmaku.style") native?.UpdateDanmaku(request.Argument!);
                        host.Notify(request);
                        if (request.ProcessEvent is { } change && instance is IGameProcessObserver processObserver)
                            processObserver.OnGameProcessChanged(change);
                        if (instance is ILaunchObserver observer)
                        {
                            if (request.Op == "launch") observer.OnGameLaunching(request.Launch!);
                            if (request.Op == "started") observer.OnGameStarted(request.Launch!);
                            if (request.Op == "exit") observer.OnGameExited(request.Exit!);
                        }
                        if (request.Op == "settings" && instance is IPluginSettingsObserver settings)
                        {
                            settings.OnSettingsChanged();
#if MODULE_FAULT_TESTS
                            if (first.Danmaku && Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_DANMAKU") == "1")
                                File.WriteAllText(Path.Combine(LauncherPaths.DataDir, "danmaku-worker"), Environment.ProcessId.ToString());
#endif
                        }
                        if (request.Op == "surface.click") native?.TryClick(request.Id, request.Argument);
                        if (request.Op == "command" && native?.TryClick(request.Id, request.Argument) != true)
                            Execute(request.Id, request.Argument);
                        return true;
                    });
                    if (request.Op == "release")
                    {
                        bool released = lifetime.Release(instance as ILaunchHandoffObserver);
                        writer.Send(new(Reply: new Reply([], [], false, false, false, released,
                            null, null, null, native != null))).GetAwaiter().GetResult();
                    }
                    if (request.Mod is { } contextForMod && instance is IModProvider provider)
                    {
                        contextForMod.Settings = host.Settings;
                        contextForMod.Log = host.Log;
                        contribution = provider.Contribute(contextForMod);
                    }
                }
            }
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private sealed partial class WorkerHost(Request first, Sender writer, ConcurrentDictionary<int, TaskCompletionSource<Result>> results,
        WorkerNetworkSession network, CancellationToken stopping) : IPluginHost, IPluginHostV8, IPluginLog
    {
        public PluginManifest Manifest => first.Manifest!;
        public string Language { get; private set; } = first.Id;
        private LauncherText? _text;
        internal string Text(string key)
        {
            if (_text?.Language != Language)
                _text = new LauncherText(global::System.Globalization.CultureInfo.CurrentUICulture, Language);
            return _text.Get(key);
        }
        internal IWidgetContext WidgetContext(WidgetDescriptor widget) => new Context(this, widget);
        internal UiNode? Render(WidgetDescriptor widget)
        {
            if (widget.Render is null) return widget.Body;
            try { return widget.Render(new Context(this, widget)) ?? widget.Body; }
            catch (Exception error)
            {
                Log.Warn($"Widget {widget.Id}: {error.GetType().Name}");
                return widget.Body;
            }
        }

        private sealed class Context(WorkerHost host, WidgetDescriptor widget) : IWidgetContext
        {
            public string Language { get; } = host.Language;
            public IPluginSettings Settings => host.Settings;
            public ILauncherInfo Launcher => host.Launcher;
            public string Text(string key) => host.Text(key);
            public WidgetPlacement Placement { get; } = new()
            {
                PluginId = host.Manifest.Id, WidgetId = widget.Id,
                InstanceId = $"{host.Manifest.Id}/{widget.Id}",
                Width = widget.PreferredWidth, Height = widget.PreferredHeight
            };
        }
        public IPluginSettings Settings => this;
        public ILauncherInfo Launcher => Sync<LauncherInfoSnapshot>(new("info"));
        public void Info(string message) => Console.Error.WriteLine(message);
        public void Warn(string message) => Info(message);
        public void Error(string message, Exception? error = null) => Info(message);
        public IPluginLog Log => this;
        public bool HasCapability(string capability) => Sync<bool>(new("capability", capability));
        public void RequestRefresh() => Sync<object?>(new("refresh"));
        public void ExecuteCommand(string commandId) => Sync<object?>(new("command", commandId));
        public void ShowNotice(string title, string detail) => Sync<object?>(new("notice", title, detail));
        public void CopyToClipboard(string text) => Sync<object?>(new("copy", text));
        public IPluginServices Services => this;
        private IHttpAccess? _http;
        public IHttpAccess Http => LazyInitializer.EnsureInitialized(ref _http, () =>
            first.Danmaku ? new WidgetHttp(this, network) : new PluginHttpAccess(ReadRoute));
        private PluginHttpAccess.Route ReadRoute() => Sync<PluginHttpAccess.Route>(new("route"));

        private sealed class WidgetHttp(WorkerHost host, WorkerNetworkSession session) : PluginHttpAccess(host.ReadRoute),
            IObservable<CancellationToken>, IProgress<(CancellationToken Session, bool Connected)>
#if MODULE_FAULT_TESTS
            , IHttpAccess
#endif
        {
#if MODULE_FAULT_TESTS
            System.Net.Http.HttpClient IHttpAccess.CreateClient() => new(new OfflineDanmaku())
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
#endif
            public IDisposable Subscribe(IObserver<CancellationToken> observer) => LauncherOnlineStatus.Subscribe(observer);
            public void Report((CancellationToken Session, bool Connected) result)
            {
                Guid id = session.Identify(result.Session);
                if (id != Guid.Empty)
                    host.Sync<object?>(new("danmaku.network", id.ToString("N"), Flag: result.Connected));
            }
        }
        public IHostWindowState Window => this;
        public IPluginAccount Account => this;
        public IThemeService Theme => this;
        private IStorageService? _storage;
        public IStorageService Storage => _storage ??= new PluginStorageService(Manifest.Id, () => first.Folder!,
            () => HasCapability(PluginCapabilities.StorageWrite));
        private ISystemService? _system;
        public ISystemService System => _system ??= new PluginSystemService(() => Sync<MachineLoad>(new("load")));
        public ILauncherEvents Events => this;
        public IRankBadgeService Badges => _badges ??= new WorkerBadges(this);
        private IRankBadgeService? _badges;

        private sealed class WorkerBadges(WorkerHost host) : IRankBadgeService
        {
            public Microsoft.UI.Xaml.FrameworkElement? Create(string rankId, string? colorId = null) =>
                Create(rankId, colorId, 0);

            public Microsoft.UI.Xaml.FrameworkElement? Create(string rankId, string? colorId, double fontSize) =>
                LauncherRankBadge.CreateForPlugin(rankId, colorId, fontSize, host.Language, host.Text,
                    host.Current.HighContrast, !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled);
        }
        public IReadOnlyList<ModDefinition> Mods => Sync<ModDefinition[]>(new("definitions"));
        private IFilePickerService? _files;
        public IFilePickerService Files => _files ??= new PluginFilePickerService(PickAsync);
        public IPluginBus Bus => this;
    }
}
