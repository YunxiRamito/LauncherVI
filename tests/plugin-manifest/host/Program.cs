using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using LauncherVI.Plugins;

// Run with a fresh GTAVI_TMP after building the desktop host. All scan roots must
// belong to the test. Use probe copies and, when supplied, the isolated radio fixture.
string scratch = Path.GetFullPath(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException());
string output = AppContext.BaseDirectory;
string data = Path.Combine(scratch, $"plugin-fixture-{Guid.NewGuid():N}");
if (!output.StartsWith(Path.Combine(scratch, "plugin-host") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
    || Directory.Exists(Path.Combine(output, "widgets")) || Directory.Exists(Path.Combine(output, "plugins")))
    throw new InvalidOperationException("Expected isolated output with no bundled plugins.");
if (args is ["--independent-probe" or "--pipe-probe"])
{
    string marker = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, args[0] == "--pipe-probe" ? "pipe-child" : "independent");
    File.WriteAllText(marker, Environment.ProcessId.ToString());
    if (SpinWait.SpinUntil(() => File.Exists(marker + ".ping"), 30000))
        File.WriteAllText(marker + ".reply", "ok");
    return;
}
Environment.SetEnvironmentVariable("VI_HOST_PROBE_EXE", Environment.ProcessPath);
Environment.SetEnvironmentVariable("VI_HOST_PROBE_DLL", Assembly.GetExecutingAssembly().Location);
Directory.CreateDirectory(data);
foreach (string name in new[] { "LAUNCHER_VI_DATA", "LAUNCHER_APPEARANCE_DIR", "LAUNCHER_CONNECTION_DIR" })
    Environment.SetEnvironmentVariable(name, data);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DECLARATIVE_ONLY", null);
Environment.SetEnvironmentVariable("LAUNCHER_VI_PROBE", "1");

var probe = Assembly.GetExecutingAssembly();
string source = Path.GetFullPath(probe.GetCustomAttributes<AssemblyMetadataAttribute>()
    .Single(item => item.Key == "LauncherVIHost").Value!);
var dependencies = new AssemblyDependencyResolver(source);
AssemblyLoadContext.Default.Resolving += (context, name) =>
    dependencies.ResolveAssemblyToPath(name) is { } path ? context.LoadFromAssemblyPath(path) : null;
var app = AssemblyLoadContext.Default.LoadFromAssemblyPath(source);

// Exercise internal production entry points without changing the public plugin contract.
const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
var hostType = app.GetType("LauncherVI.LauncherPluginHost", throwOnError: true)!;
var servicesType = app.GetType("LauncherVI.LauncherPluginServices", throwOnError: true)!;
string Root(string method) => (string)hostType.GetMethod(method, Members)!.Invoke(null, null)!;
string plugins = Root("UserPluginRoot");
if (!StringComparer.OrdinalIgnoreCase.Equals(plugins, Path.Combine(data, "plugins")) ||
    !StringComparer.OrdinalIgnoreCase.Equals(Root("BuiltInPluginRoot"), Path.Combine(output, "plugins")))
    throw new InvalidOperationException("Unexpected plugin scan roots.");

static object Call(object host, string method, params object[] args) =>
    host.GetType().GetMethod(method, Members)!.Invoke(host, args)!;
static bool Flag(object value, string name) => (bool)value.GetType().GetProperty(name, Members)!.GetValue(value)!;
static bool PluginFlag(object host, string id, string name) => Flag(Call(host, "FindPlugin", id), name);

object Start()
{
    var services = servicesType.GetConstructors(Members).Single(ctor => !ctor.IsStatic)
        .Invoke([new Func<string>(() => "zh-CN"), new Func<string>(() => "Test"), null, null, null]);
    var host = hostType.GetConstructors(Members).Single(ctor => !ctor.IsStatic).Invoke([services]);
    Call(host, "Start");
    return host;
}

void Install(string id, bool code)
{
    string folder = Directory.CreateDirectory(Path.Combine(plugins, id)).FullName;
    var manifest = new PluginManifest { Id = id, Name = id, ContractVersion = PluginContract.Version };
    if (code)
    {
        manifest.EntryAssembly = Path.GetFileName(probe.Location);
        manifest.EntryType = id == "probe.process" ? nameof(ProcessFixture) : nameof(PluginFixture);
        if (id == "probe.canvas") manifest.EntryType = nameof(CanvasFixture);
        if (id.StartsWith("probe.native")) manifest.EntryType = nameof(NativeFixture);
        if (id is "probe.command" or "probe.rival")
        {
            manifest.Capabilities.Add(PluginCapabilities.ThemeRead);
            manifest.Capabilities.Add(PluginCapabilities.ThemeOverride);
        }
        if (id == "probe.process") manifest.Capabilities.Add(PluginCapabilities.StorageWrite);
        if (id.StartsWith("probe.mod."))
        {
            manifest.EntryType = id == "probe.mod.readiness" ? nameof(LaunchFixture) : nameof(ModFixture);
            manifest.Capabilities.Add(PluginCapabilities.ModsLaunch);
            manifest.Mods.Add(new ModDefinition { Id = id });
        }
        File.Copy(probe.Location, Path.Combine(folder, manifest.EntryAssembly));
    }
    else manifest.Widgets.Add(new DeclarativeWidget { Id = "clock" });
    File.WriteAllText(Path.Combine(folder, "plugin.json"), JsonSerializer.Serialize(manifest));
}

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name);
    count++;
}

void CheckSettingsWrites()
{
    var type = app.GetType("LauncherVI.PluginSettingsStore", true)!;
    IPluginSettings Open(string id) => (IPluginSettings)type.GetConstructors(Members)
        .Single(c => !c.IsStatic).Invoke([id]);
    string root = Directory.CreateDirectory(Path.Combine(data, "plugin-settings")).FullName;
    foreach (string id in new[] { "save.a", "save.b" })
    {
        string other = id == "save.a" ? "save.b" : "save.a";
        string file = Path.Combine(root, id + ".json");
        File.WriteAllText(file, """{"old":"preserved"}""");
        Task<bool> Load(IPluginSettings source, CancellationToken ct = default) =>
            (Task<bool>)Call(source, "LoadAsync", ct);
        var cold = Open(id);
        var gate = (SemaphoreSlim)type.GetField("_loading", Members)!.GetValue(cold)!;
        gate.Wait();
        using (var revoke = new CancellationTokenSource())
        {
            var queued = Load(cold, revoke.Token);
            var delayed = Load(cold);
            try
            {
                Check(!queued.IsCompleted && !delayed.IsCompleted && Load(Open(other)).Wait(3000),
                    id + " cold settings load isolated");
                revoke.Cancel();
                Check(SpinWait.SpinUntil(() => queued.IsCanceled, 2000), id + " queued read revoked");
                cold.Set("old", "edited");
            }
            finally { gate.Release(); }
            Check(delayed.Wait(2000) && delayed.Result && cold.Get("old") == "edited",
                id + " delayed read preserves UI edit");
        }
        var retryLoad = Open(id);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(!Load(retryLoad).GetAwaiter().GetResult(), id + " cold read reports locked file");
        Check(Load(retryLoad).GetAwaiter().GetResult() && retryLoad.Get("old") == "preserved",
            id + " cold read recovers after unlock");
        var store = Open(id);
        store.Save();
        Check(store.Get("old") == "preserved", id + " save before loading preserves data");
        var peer = Open(other);
        object publish = type.GetField("_publish", Members)!.GetValue(store)!;
        foreach (bool cancel in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            store.Set("key", "stale");
            Task write;
            lock (publish)
            {
                write = (Task)Call(store, "SaveAsync", stop.Token);
                Check(SpinWait.SpinUntil(() => Directory.EnumerateFiles(root, id + ".json.*.tmp").Any(), 3000)
                    && !write.IsCompleted, id + " staged before commit");
                var read = Task.Run(() => store.Get("old"));
                peer.Set("key", "independent");
                Check(read.Wait(2000) && read.Result == "preserved" &&
                    ((Task)Call(peer, "SaveAsync", CancellationToken.None)).Wait(2000) &&
                    Open(other).Get("key") == "independent", id + " blocked commit allows reads and peer writes");
                if (cancel) stop.Cancel();
                else
                {
                    store.Set("key", "latest");
                    store.Save();
                }
            }
            try { write.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (cancel) { }
            Check(write.IsCanceled == cancel && Open(id).Get("key") == "latest" &&
                !Directory.EnumerateFiles(root, id + ".json.*.tmp").Any(), id + " stale or revoked write discarded");
        }
        var locked = Open(id);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked.Set("key", "bad");
        locked.Save();
        Check(Open(id).Get("key") == "latest", id + " failed read cannot overwrite settings");
        Check(locked.Get("key") == "latest", id + " transient read recovers");
        locked.Set("retry", "updated");
        locked.Save();
        var recovered = Open(id);
        Check(recovered.Get("retry") == "updated" && recovered.Get("old") == "preserved" &&
            recovered.Get("key") == "latest", id + " retry preserves unrelated fields");
    }
}
CheckSettingsWrites();

const string Main = "probe.main", Disabled = "probe.disabled", Swap = "probe.swap", Widget = "probe.widget";
string list = Path.Combine(data, "plugins-disabled.json");
File.WriteAllText(list, "[]");
File.WriteAllText(Path.Combine(data, "plugins-prefs.json"), """{"plugin:probe.disabled:enabled":false}""");
Install(Main, true);
Install(Disabled, true);
Install(Swap, false);
Install(Widget, false);

Install("probe.canvas", true);
Install("probe.hang", true);
Install("probe.crash", true);
Install("probe.command", true);
Install("probe.process", true);
Install("probe.mod.quick", true);
Install("probe.mod.slow", true);
const string Radio = "com.betterradio.quick";
var radioDll = Environment.GetEnvironmentVariable("VI_RADIO_TEST_DLL");
bool coldStart = args is ["--repository-radio", "--cold-start"];
bool repositoryRadio = coldStart || args is ["--repository-radio"];
if (repositoryRadio && string.IsNullOrWhiteSpace(radioDll))
    throw new InvalidOperationException("The repository radio check requires VI_RADIO_TEST_DLL.");
string[] nativeBatch = ["probe.native", "probe.native.hang", "probe.native.dynamic", "probe.native.crash"];
string[] peers = ["probe.idle", "probe.uiwait"];
if (coldStart)
    foreach (string id in nativeBatch.Concat(peers).Append("probe.native.timer")) Install(id, true);
if (radioDll != null)
{
    string radio = Directory.CreateDirectory(Path.Combine(plugins, Radio)).FullName;
    File.Copy(radioDll, Path.Combine(radio, "BetterRadio.Quick.dll"));
    File.Copy("plugins/com.betterradio.quick/plugin.json", Path.Combine(radio, "plugin.json"));
}
Environment.SetEnvironmentVariable("LAUNCHER_VI_DECLARATIVE_ONLY", "1");
var forced = Start();
Check(PluginFlag(forced, Main, "EntryBlocked") && PluginFlag(forced, Widget, "Enabled"), "forced mode keeps data widgets only");
Check(!(bool)Call(forced, "Reload", Main) && PluginFlag(forced, Main, "EntryBlocked"), "forced mode blocks DLL reload");
Call(forced, "Shutdown");
Environment.SetEnvironmentVariable("LAUNCHER_VI_DECLARATIVE_ONLY", null);
var host = Start();
object Find(string id) => Call(host, "FindPlugin", id);
IReadOnlyList<WidgetDescriptor> Cards(object plugin) =>
    (IReadOnlyList<WidgetDescriptor>)plugin.GetType().GetProperty("CodeWidgets", Members)!.GetValue(plugin)!;
IReadOnlyList<PluginCommand> Commands(object plugin) =>
    (IReadOnlyList<PluginCommand>)plugin.GetType().GetProperty("Commands", Members)!.GetValue(plugin)!;
object? Observer(object plugin, string field)
{
    var notifications = plugin.GetType().GetProperty("LaunchNotifications", Members)!.GetValue(plugin);
    return notifications?.GetType().GetProperty(field, Members)!.GetValue(notifications);
}
string Marker(string id) => Path.Combine(data, id);
bool Ready(string id) => SpinWait.SpinUntil(() => File.Exists(Marker(id)), 8000);
Check(PluginFlag(host, Widget, "Enabled"), "declarative widget starts normally");
Check(PluginFlag(host, Disabled, "UserDisabled"), "manual disable survives a missing list entry");
if (coldStart)
{
    // Run the original 19-plugin cold scan separately from single-reload timings.
    // Every healthy DLL must publish its first snapshot despite simultaneous failures.
    string[] healthy = [Main, Radio, "probe.canvas", "probe.command", .. peers, "probe.native",
        "probe.native.dynamic", "probe.process", "probe.mod.quick", "probe.mod.slow"];
    var snapshots = healthy.Select(id =>
    {
        var instance = Worker(id) ?? throw new InvalidOperationException("Missing cold worker " + id);
        return (Id: id, Ready: (Task<bool>)instance.GetType().GetProperty("InitialSnapshot", Members)!.GetValue(instance)!);
    }).ToArray();
    Task.WhenAll(snapshots.Select(item => item.Ready)).WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
    foreach (var item in snapshots)
    {
        var plugin = Find(item.Id);
        if (!item.Ready.Result || !PluginFlag(host, item.Id, "Enabled"))
        {
            var error = plugin.GetType().GetProperty("Error", Members)!;
            SpinWait.SpinUntil(() => !string.IsNullOrWhiteSpace(error.GetValue(plugin)?.ToString()), 500);
            Console.WriteLine($"Cold worker {item.Id}: {error.GetValue(plugin)}, view={File.Exists(Marker(item.Id + ".view"))}");
        }
        Check(item.Ready.Result && PluginFlag(host, item.Id, "Enabled"), "cold first snapshot " + item.Id);
    }
}
var canvas = Find("probe.canvas");
// Render failures also publish a provider, but only with an invisible fallback frame.
Check(SpinWait.SpinUntil(() =>
    canvas.GetType().GetProperty("OverlayProvider", Members)!.GetValue(canvas) is { } provider &&
    provider.GetType().GetField("_frame", Members)!.GetValue(provider) is { } frame &&
    Flag(frame, "Live") && Flag(frame, "Visible"), 15000),
    "Canvas overlay published without terminating isolated worker");
Check(PluginFlag(host, "probe.canvas", "Enabled"), "Canvas worker still enabled");
if (radioDll != null)
{
    void CheckRadio()
    {
        var radio = Find(Radio);
        IReadOnlyList<WidgetDescriptor> cards = [];
        Check(SpinWait.SpinUntil(() => (cards = Cards(radio)) is [{ Body: not null }], 10000), "Better Radio isolated render");
        // The in-tree 2.1 widget supplies Render only. Its snapshot must not acquire
        // a native factory. Keep the stronger native contract for external builds.
        if (repositoryRadio)
            Check(cards[0] is { Id: "radio", HideHeader: true, CreateView: null, Render: null },
                "repository Better Radio publishes only its rendered snapshot");
        else
            Check(cards[0].CreateView != null && cards[0].Render != null, "Better Radio native view and fallback both available");
        Check(cards[0].BuiltInSurfaceOnly && PluginFlag(host, Radio, "Enabled"), "Better Radio surface constraints");
        var handoff = (ILaunchHandoffObserver)Observer(radio, "Handoff")!;
        handoff.OnGameLaunching(new());
        Check(handoff.PrepareForGameLaunchAsync(CancellationToken.None).GetAwaiter().GetResult(), "Better Radio launch handoff");
        handoff.OnGameExited(new());
    }
    CheckRadio();
    var oldRadio = Worker(Radio);
    var peer = Worker(Main);
#if DEBUG
    int RadioPid(object worker) => (int)worker.GetType().GetProperty("ChildProcessId", Members)!.GetValue(worker)!;
    using var oldChild = System.Diagnostics.Process.GetProcessById(RadioPid(oldRadio));
#endif
    Check((bool)Call(host, "Reload", Radio), "Better Radio reload accepted");
    CheckRadio();
    Check(!ReferenceEquals(oldRadio, Worker(Radio)) && ReferenceEquals(peer, Worker(Main)) &&
        PluginFlag(host, Main, "Enabled"), "Better Radio replaced independently");
#if DEBUG
    Check(oldChild.WaitForExit(4000) && !Gone(RadioPid(Worker(Radio))), "Better Radio old process reclaimed and replacement live");
#endif
}
Check(Ready(Main) && PluginFixture.Starts == 0, "DLL starts in a separate process");
Check(Ready("probe.crash.entered") && Ready("probe.hang.entered"), "fault fixtures reached Initialize");
Check(SpinWait.SpinUntil(() => !PluginFlag(host, "probe.crash", "Enabled"), 8000), "child crash contained");
Check(SpinWait.SpinUntil(() => !PluginFlag(host, "probe.hang", "Enabled"), 8000), "startup timeout contained");
Check(SpinWait.SpinUntil(() => Gone(int.Parse(File.ReadAllText(Marker("probe.hang.entered")))), 4000),
    "startup timeout reclaims worker before checking independent child");
Check(Ready("independent"), "independent program started by worker");
File.WriteAllText(Marker("independent.ping"), "ping");
Check(Ready("independent.reply"), "independent program survives worker timeout");
Check(SpinWait.SpinUntil(() => Gone(int.Parse(File.ReadAllText(Marker("independent")))), 4000),
    "independent probe exits by itself");
if (coldStart)
{
    Call(host, "Shutdown");
    Console.WriteLine($"{count} plugin cold-start checks passed");
    return;
}
// Exercise concurrent failures with healthy peers in each batch. Do not spend a
// hot reload's observation window queued behind unrelated WinUI cold starts.
foreach (var id in nativeBatch) Install(id, true);
Call(host, "ScanForNew", false);
void Send(string id, string command) =>
    hostType.GetMethod("ExecuteCommand", Members, [typeof(string), typeof(string)])!.Invoke(host, [id, command]);
foreach (var id in new[] { "probe.native.crash", "probe.native.hang" })
{
    Check(Ready(id + ".view"), id + " reached native view");
    Check(SpinWait.SpinUntil(() => !PluginFlag(host, id, "Enabled") &&
        Gone(int.Parse(File.ReadAllText(Marker(id + ".view")))), 8000), id + " isolated and reclaimed");
}
// Observe this first frame before its own intentionally blocked dispatcher is reclaimed.
Install("probe.native.timer", true);
Call(host, "ScanForNew", false);
var timed = Find("probe.native.timer");
Check(SpinWait.SpinUntil(() => Cards(timed).Count == 1, 4000), "timer fixture delivered its first frame");
Check(Ready("probe.native.timer.blocked"), "native dispatcher blocked after first frame");
foreach (var id in peers) Install(id, true);
Call(host, "ScanForNew", false);
Check(SpinWait.SpinUntil(() => !PluginFlag(host, "probe.native.timer", "Enabled") &&
    Gone(int.Parse(File.ReadAllText(Marker("probe.native.timer.view")))), 10000),
    "idle dispatcher hang reclaimed without a command");
var dynamicPlugin = Find("probe.native.dynamic");
Check(SpinWait.SpinUntil(() => Cards(dynamicPlugin).FirstOrDefault()?.Body?.Children is
    [{ Text: "updated:1" }, { Value: 75 }, _, _], 5000), "async native changes arrive without re-entering Update");
Check((bool)Call(host, "SetEnabled", "probe.native.dynamic", false) && Ready("probe.native.dynamic.disposed"),
    "dynamic widget released normally");
var nativePlugin = Find("probe.native");
IReadOnlyList<WidgetDescriptor> nativeCards = [];
Check(SpinWait.SpinUntil(() => (nativeCards = Cards(nativePlugin)).FirstOrDefault()?.Body?.Children is
    [{ Text: "1" }, { Value: 25 }, { Text: "click" }, { Disabled: true }] && nativeCards[0].CreateView is null, 5000), "native view snapshot");
Check(nativeCards is [_, { Id: "hybrid", HideHeader: true, CreateView: not null, Render: not null, Body.Text: "fallback" }],
    "isolated native view and fallback both available");
var staleButton = nativeCards[0].Body!.Children[2];
Call(Worker("probe.native"), "SettingsChanged");
Check(SpinWait.SpinUntil(() => Cards(nativePlugin).FirstOrDefault()?.Body?.Children.FirstOrDefault()?.Text == "2", 5000),
    "worker updates existing native view");
Check(nativeCards is [{ Body.Children: [{ Text: "1" }, _, _, _] }, _] &&
    !ReferenceEquals(nativeCards, Cards(nativePlugin)), "an updated view preserves the complete previous snapshot");
void Press(UiNode node) => hostType.GetMethod("ExecuteCommand", Members,
    [typeof(string), typeof(string), typeof(string)])!.Invoke(host, ["probe.native", node.Command, node.Argument]);
Press(staleButton);
Check(SpinWait.SpinUntil(() => Cards(nativePlugin).FirstOrDefault()?.Body?.Children[0].Text == "3", 5000)
    && !File.Exists(Marker("probe.native.click")), "previous view command expires");
Press(Cards(nativePlugin)[0].Body!.Children[3]);
Check(SpinWait.SpinUntil(() => Cards(nativePlugin).FirstOrDefault()?.Body?.Children[0].Text == "4", 5000)
    && !File.Exists(Marker("probe.native.click")), "disabled view command ignored");
Press(Cards(nativePlugin)[0].Body!.Children[2]);
Check(Ready("probe.native.click") && File.ReadAllText(Marker("probe.native.click")) == "x",
    "native button click runs once on widget dispatcher");
Press(new UiNode { Command = "launcher.native.click", Argument = "own" });
Check(SpinWait.SpinUntil(() => Cards(nativePlugin).FirstOrDefault()?.Body?.Children[0].Text == "6", 5000),
    "plugin command with native routing name completes");
Check(((ILaunchHandoffObserver)Worker("probe.native")).PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(),
    "native handoff yields on background thread");
Check((bool)Call(host, "SetEnabled", "probe.native", false) && Ready("probe.native.disposed"), "native view disposed on its dispatcher");
string? shutdownResult = null;
Check(SpinWait.SpinUntil(() =>
{
    try
    {
        shutdownResult = File.ReadAllText(Marker("probe.native.shutdown"));
        return true;
    }
    catch (FileNotFoundException) { return false; }
    catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { return false; }
}, 8000) && shutdownResult == "True",
    "native shutdown runs on view thread");
Check(File.ReadAllText(Marker("probe.native.commands")) == "action/参数,legacy,launcher.native.click/own,",
    "native commands preserve arguments and legacy fallback, ignore stale and disposed contexts");
Check(Ready("probe.command"), "second healthy worker started");
bool CommandsReady(string id) =>
    SpinWait.SpinUntil(() => Commands(Find(id)).Any(c => c.Id == "ping"), 5000);
void Hang(string id)
{
    var plugin = Find(id);
    Check(SpinWait.SpinUntil(() =>
    {
        var commands = Commands(plugin);
        return commands.Any(c => c.Id == "hang") && commands.Any(c => c.Id == "ping");
    }, 5000), id + " commands ready");
    Send(id, "hang");
    Check(Ready(id + ".blocked") && !Gone(int.Parse(File.ReadAllText(Marker(id)))), id + " entered hung callback");
}
Check(Observer(Find(Main), "Legacy") is ILaunchObserver && Observer(Find(Main), "Handoff") is null,
    "plain observer excluded from resource handoff");
((ILaunchObserver)Observer(Find(Main), "Legacy")!).OnGameLaunching(new());
Check(Ready(Main + ".launch"), "plain observer still receives launch events");
var processPlugin = Find("probe.process");
Check(SpinWait.SpinUntil(() => Observer(processPlugin, "Handoff") != null, 5000)
    && Observer(processPlugin, "Legacy") == null, "process observer replaces legacy callbacks only");
IReadOnlyList<WidgetDescriptor> fallbackCards = [];
Check(SpinWait.SpinUntil(() => (fallbackCards = Cards(processPlugin)).Count == 2, 5000)
    && fallbackCards[0].Body?.Text == File.ReadAllText(Marker("probe.process"))
    && fallbackCards[0].BuiltInSurfaceOnly && fallbackCards[1].Body?.Text == "fallback"
    && fallbackCards.All(card => card.CreateView == null), "worker uses Render and Body without native view factories");
var windowState = hostType.GetProperty("Window", Members)!.GetValue(host)!;
var events = hostType.GetProperty("Events", Members)!.GetValue(host)!;
void SwitchContext(bool active, string language, string expected)
{
    Call(windowState, "SetActive", active);
    Call(windowState, "SetMinimized", !active);
    Call(events, "RaiseLanguageChanged", language);
    Check(SpinWait.SpinUntil(() => Cards(processPlugin).FirstOrDefault()?.Body?.Text == expected, 5000),
        $"unsubscribed widget follows window state and {language}");
}
SwitchContext(false, "en", "background");
SwitchContext(true, "zh-CN", File.ReadAllText(Marker("probe.process")));
void StorageGrant(bool grant, string marker)
{
    Call(host, "SetPluginCapabilityWithResult", "probe.process", PluginCapabilities.StorageWrite, grant);
    Send("probe.process", "storage");
    Check(Ready("probe.process." + marker), "worker storage " + marker);
}
StorageGrant(true, "written");
StorageGrant(false, "revoked");
Send("probe.process", "nested");
Check(Ready("probe.process.reply") && Ready("probe.process.copied") && !File.Exists(Marker("probe.command.reply")),
    "isolated clipboard bridge returns and nested command stays with its own plugin");
using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
{
    listener.Start();
    File.WriteAllText(Marker("probe.process.url"), $"http://{listener.LocalEndpoint}/");
    var offline = app.GetType("LauncherVI.LauncherOnlineStatus")!.GetMethod("SetManualOffline", Members)!;
    Send("probe.process", "http");
    using var stalled = listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    try
    {
        offline.Invoke(null, [true]);
        Check(Ready("probe.process.aborted"), "offline switch interrupts worker HTTP callback");
        for (int i = 0; i < 32; i++)
        {
            offline.Invoke(null, [false]);
            offline.Invoke(null, [true]);
        }
        Send("probe.process", "http");
        Check(Ready("probe.process.offline") && !listener.Pending(), "offline precedes next command after rapid transitions");
    }
    finally { offline.Invoke(null, [false]); }
    Send("probe.process", "http");
    using var resumed = listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    var stream = resumed.GetStream();
    stream.ReadTimeout = 3000;
    using var reader = new StreamReader(stream);
    while (reader.ReadLine() is { Length: > 0 }) { }
    stream.Write("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8);
    Check(Ready("probe.process.connected"), "worker HTTP resumes in new network session");
}
using (var site = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
using (var external = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
{
    site.Start();
    external.Start();
    Environment.SetEnvironmentVariable("LAUNCHER_AUTH_ORIGIN", $"http://{site.LocalEndpoint}");
    File.WriteAllText(Marker("probe.process.site"), $"http://{site.LocalEndpoint}/");
    File.WriteAllText(Marker("probe.process.external"), $"http://{external.LocalEndpoint}/");
    var accountType = app.GetType("LauncherVI.LauncherAccount")!;
    var user = Activator.CreateInstance(accountType, "fixture", "Tester", "avatar", new string[] { "probe" })!;
    accountType.GetProperty("Uid")!.SetValue(user, 456L);
    var sessions = app.GetType("LauncherVI.LauncherAccountClient")!.GetField("Sessions", Members)!.GetValue(null)!;
    void Login()
    {
        var stored = Activator.CreateInstance(app.GetType("LauncherVI.LauncherStoredSession")!, "local-test", user, null, null)!;
        Call(sessions, "Activate", sessions.GetType().GetProperty("Current", Members)!.GetValue(sessions)!, stored, true);
        var source = System.Linq.Expressions.Expression.Lambda(System.Linq.Expressions.Expression.Constant(user, accountType)).Compile();
        Call(host, "AttachAccount", source, null!);
    }
    Check(Ready("probe.process.guest"), "guest worker gets no authorized client");
    Login();
    Check(Ready("probe.process.login"), "account change delivered with display data");
    void Respond(System.Net.Sockets.TcpListener server, bool authorized)
    {
        using var socket = server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        var stream = socket.GetStream();
        stream.ReadTimeout = 3000;
        using var reader = new StreamReader(stream);
        bool identity = false;
        while (reader.ReadLine() is { Length: > 0 } line)
            if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) identity = line.EndsWith("Bearer local-test");
        Check(identity == authorized, authorized ? "site sees fixture identity" : "other origin stays anonymous");
        stream.Write("HTTP/1.1 200 OK\r\nContent-Length: 65537\r\nConnection: close\r\n\r\n"u8);
        stream.Write(new byte[65537]);
    }
    Send("probe.process", "headers");
    Respond(site, true);
    Check(Ready("probe.process.headers"), "response intentionally left unread");
    var owner = Worker("probe.process");
    var transfers = (System.Collections.IDictionary)owner.GetType().GetField("_transfers", Members)!.GetValue(owner)!;
    object transfer;
    lock (transfers) transfer = transfers.Values.Cast<object>().Single();
    var deadline = (CancellationTokenSource)transfer.GetType().GetField("Stop", Members)!.GetValue(transfer)!;
    deadline.CancelAfter(10);
    Check(SpinWait.SpinUntil(() => { lock (transfers) return transfers.Count == 0; }, 2000),
        "idle account response reclaimed on deadline");
    var paused = new HeldUi();
    var uiField = owner.GetType().GetField("_ui", Members)!;
    var original = uiField.GetValue(owner);
    try
    {
        uiField.SetValue(owner, paused);
        Send("probe.process", "account");
        Respond(site, true);
        Respond(external, false);
        Check(Ready("probe.process.streamed"), "worker reads multi-frame account responses with UI suspended");
    }
    finally
    {
        uiField.SetValue(owner, original);
        // A publisher may already hold the old context but not yet have queued
        // the account snapshot. It must still complete after this test resumes.
        paused.Resume();
    }
    var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    paused.Post(_ => posted.TrySetResult(), null);
    Check(posted.Task.Wait(2000), "resumed account dispatcher delivers late snapshots");
    Login();
    Send("probe.process", "stale");
    Check(Ready("probe.process.stale") && !site.Pending(), "old account client rejected on same UID relogin");
}
bool desktop = Environment.GetEnvironmentVariable("VI_PICKER_TEST") == "1";
System.Diagnostics.Process OpenPicker()
{
    var child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Marker("probe.process"))));
    Send("probe.process", "picker");
    Check(SpinWait.SpinUntil(() => { child.Refresh(); return child.MainWindowTitle == "VI picker probe"; }, 8000),
        "native picker belongs to worker");
    return child;
}
if (desktop)
{
    using var child = OpenPicker();
    Check(Ready("probe.process.single"), "second picker refused");
    Thread.Sleep(5500);
    Send("probe.command", "ping");
    Check(Ready("probe.command.reply") && child.CloseMainWindow(), "peer responds while native picker is open");
    Check(Ready("probe.process.cancelled"), "picker cancellation returns null");
    File.Delete(Marker("probe.command.reply"));
}
var dialogWorker = Worker("probe.process");
var facade = dialogWorker.GetType().GetField("_facade", Members)!.GetValue(dialogWorker)!;
var dialogs = new SlowDialogs();
facade.GetType().GetField("_dialogs", Members)!.SetValue(facade, dialogs);
Send("probe.process", "confirm");
Check(dialogs.Entered.Wait(3000), "worker waiting for user confirmation");
Send("probe.command", "ping");
Check(Ready("probe.command.reply"), "other worker responds during dialog");
Thread.Sleep(6100);
dialogs.Answer.SetResult(true);
Check(Ready("probe.process.confirmed") && PluginFlag(host, "probe.process", "Enabled"),
    "waiting for user input does not consume callback timeout");
var firstAttempt = Guid.NewGuid();
var secondAttempt = Guid.NewGuid();
void Transition(Guid id, GameProcessStage stage, int pid = 0) =>
    Call(host, "NotifyProcess", new GameProcessEvent(id, stage, "repo", "game", pid,
        stage == GameProcessStage.Exited ? 42 : null, 0));
Transition(firstAttempt, GameProcessStage.Launching);
Transition(secondAttempt, GameProcessStage.Launching);
Transition(firstAttempt, GameProcessStage.Launching);
Transition(firstAttempt, GameProcessStage.Started, 17);
Transition(firstAttempt, GameProcessStage.Exited, 18);
Transition(secondAttempt, GameProcessStage.Aborted);
Transition(firstAttempt, GameProcessStage.Exited, 17);
Check(((ILaunchHandoffObserver)Observer(processPlugin, "Handoff")!)
    .PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(), "process observer releases resources");
Check(File.ReadAllLines(Marker("probe.process.events")).SequenceEqual(new[] {
    $"{firstAttempt} Launching 0 -", $"{secondAttempt} Launching 0 -", $"{firstAttempt} Started 17 -",
    $"{secondAttempt} Aborted 0 -", $"{firstAttempt} Exited 17 42" })
    && int.Parse(File.ReadAllText(Marker("probe.process"))) != Environment.ProcessId,
    "isolated process events preserve attempt pairing and reject duplicate or mismatched PID");
var processHandoff = (ILaunchHandoffObserver)Observer(processPlugin, "Handoff")!;
string gate = Marker("probe.process.holdRender");
File.WriteAllText(gate, "hold");
try
{
    var result = processHandoff.PrepareForGameLaunchAsync(default);
    Check(Ready(gate + ".entered"), "post-release renderer suspended");
    Check(result.GetAwaiter().GetResult(), "handoff completes before post-release render");
}
finally { File.Delete(gate); }
File.WriteAllText(gate + ".deny", "deny");
Check(!processHandoff.PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(), "handoff rejection preserved");
File.Delete(gate + ".deny");
Check(processHandoff.PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(), "handoff after rejection");

const string quick = "probe.mod.quick", slow = "probe.mod.slow";
void GrantMod(string id, bool granted) => Call(host, "SetPluginCapabilityWithResult", id, PluginCapabilities.ModsLaunch, granted);
var planType = app.GetType("LauncherVI.Engine.LaunchPlan", true)!;
object Plan() => Activator.CreateInstance(planType)!;
List<string> ArgsFor(object plan) => (List<string>)planType.GetProperty("Args", Members)!.GetValue(plan)!;
Task<List<string>> Apply(object plan) => (Task<List<string>>)Call(host, "ApplyModsAsync", plan, "repo", "Repo", "1", CancellationToken.None);
Check(SpinWait.SpinUntil(() => ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", quick)).Count == 2
    && ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", slow)).Count == 2, 5000), "worker mod declarations available");
GrantMod(quick, false);
GrantMod(slow, false);
Apply(Plan()).GetAwaiter().GetResult();
Check(!File.Exists(Marker(quick + ".mod")), "ungranted worker receives no plan");
GrantMod(quick, true);
GrantMod(slow, true);
var modPlan = Plan();
var merge = Apply(modPlan);
Check(!merge.IsCompleted && Ready(slow + ".mod"), "slow contribution does not block caller");
var modNotes = merge.GetAwaiter().GetResult();
Check(ArgsFor(modPlan).Contains("--worker") && modNotes.Any(note => note.Contains("worker-note"))
    && ((Dictionary<string,string>)planType.GetProperty("Env", Members)!.GetValue(modPlan)!)["VI_PROBE"] == "repo",
    "healthy contribution survives peer timeout");
Check(SpinWait.SpinUntil(() => !PluginFlag(host, slow, "Enabled"), 6000), "hung mod worker reclaimed");
File.WriteAllText(Marker(quick + ".delay"), "hold");
var revokedPlan = Plan();
var pendingMod = Apply(revokedPlan);
Check(Ready(quick + ".waiting"), "mod request in flight");
var queuedPlan = Plan();
var queuedMod = Apply(queuedPlan);
GrantMod(quick, false);
GrantMod(quick, true);
File.WriteAllText(Marker(quick + ".resume"), "resume");
pendingMod.GetAwaiter().GetResult();
Check(ArgsFor(revokedPlan).Count == 0, "revoked contribution discarded");
queuedMod.GetAwaiter().GetResult();
Check(ArgsFor(queuedPlan).Count == 0 && File.ReadAllLines(Marker(quick + ".mod")).Length == 2,
    "regrant cannot revive queued requests");
{
    var original = Find(quick);
    int version = (int)original.GetType().GetProperty("ModVersion", Members)!.GetValue(original)!;
    void WriteStep(string target) => Call(host, "ApplyQueuedModFile", original, version, data,
        new ModFileAction { Kind = ModFileActionKind.EnsureDirectory, RelativeTarget = target });
    WriteStep("mod-active");
    Check(Directory.Exists(Marker("mod-active")), "active mod session can write");
    Check((bool)Call(host, "Reload", quick) && SpinWait.SpinUntil(() =>
        ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", quick)).Count == 2, 5000), "mod session reloaded");
    WriteStep("mod-retired");
    Check(!Directory.Exists(Marker("mod-retired")), "reload discards queued file step from previous mod session");
}
{
    File.Delete(Marker(quick + ".resume"));
    File.Delete(Marker(quick + ".waiting"));
    var head = Apply(Plan());
    Check(Ready(quick + ".waiting"), "blocked mod holds queue for cancellation");
    var pause = new HeldUi();
    var priorModContext = SynchronizationContext.Current;
    using var cancelled = new CancellationTokenSource();
    Task queued;
    try
    {
        SynchronizationContext.SetSynchronizationContext(pause);
        queued = (Task)Call(Worker(quick), "ContributeAsync",
            new ModLaunchContext { RepositoryId = "cancel" }, cancelled.Token);
    }
    finally { SynchronizationContext.SetSynchronizationContext(priorModContext); }
    cancelled.Cancel();
    bool finished = SpinWait.SpinUntil(() => queued.IsCanceled, 750);
    File.WriteAllText(Marker(quick + ".resume"), "resume");
    head.GetAwaiter().GetResult();
    var afterCancel = Plan();
    Apply(afterCancel).GetAwaiter().GetResult();
    pause.Drain();
    Check(!File.Exists(Marker(quick + ".cancel")), "queued cancellation never reaches plugin with paused UI");
    Check(finished && ArgsFor(afterCancel).Contains("--worker"), "cancellation and retry independent of UI");
}
using var cancelMod = new CancellationTokenSource();
var cancelledPlan = Plan();
var cancelledMod = (Task<List<string>>)Call(host, "ApplyModsAsync", cancelledPlan, "cancel", "Repo", "1", cancelMod.Token);
Check(Ready(quick + ".cancel"), "cancellable request entered");
cancelMod.Cancel();
try { cancelledMod.GetAwaiter().GetResult(); throw new Exception("cancelled mod completed"); }
catch (OperationCanceledException) { Check(ArgsFor(cancelledPlan).Count == 0, "cancelled plan untouched"); }
var retryPlan = Plan();
Apply(retryPlan).GetAwaiter().GetResult();
Check(((Dictionary<string,string>)planType.GetProperty("Env", Members)!.GetValue(retryPlan)!)["VI_PROBE"] == "repo",
    "late reply cannot reach retry");
void CheckLaunchLifetime()
{
    const string id = "probe.mod.readiness";
    Install(id, true);
    string hold = Marker(id + ".hold");
    File.WriteAllText(hold, "hold");
    Call(host, "ScanForNew", false);
    GrantMod(id, true);
    Check(Ready(id + ".initializing"), "launch fixture entered Initialize");
    using var cancel = new CancellationTokenSource();
    var interrupted = (Task)Call(host, "ApplyModsAsync", Plan(), "cancel-start", "Repo", "1", cancel.Token);
    Check(!interrupted.IsCompleted, "launch awaits an in-flight first snapshot");
    cancel.Cancel();
    try { interrupted.GetAwaiter().GetResult(); throw new Exception("startup wait ignored cancellation"); }
    catch (OperationCanceledException) { }
    var plan = Plan();
    var first = Apply(plan);
    Check(!first.IsCompleted, "cancelling one launch leaves worker readiness available to a retry");
    File.Delete(hold);
    first.GetAwaiter().GetResult();
    Check(ArgsFor(plan).Contains("--first-frame"), "first launch includes the pending provider");
    var plugin = Find(id);
    var observer = (ILaunchHandoffObserver)Observer(plugin, "Handoff")!;
    var notifications = plugin.GetType().GetProperty("LaunchNotifications", Members)!.GetValue(plugin)!;
    var info = new LaunchSessionInfo { RepositoryId = id };
    Call(notifications, "Launching", info);
    Check(observer.PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(), "first launch handoff");
    Call(notifications, "Started", info);
    Call(notifications, "Exited", new GameExitInfo { RepositoryId = id });
    Check(observer.PrepareForGameLaunchAsync(default).GetAwaiter().GetResult() &&
        File.ReadAllLines(Marker(id + ".events")).SequenceEqual(["launch", "handoff", "start", "exit", "handoff"]),
        "initial observer receives an ordered launch and exit");

    foreach (string mode in new[] { "cancel", "deadline" })
    {
        using var stop = new CancellationTokenSource();
        File.WriteAllText(Marker(id + ".wait"), mode);
        var releasing = observer.PrepareForGameLaunchAsync(stop.Token);
        Check(Ready(id + "." + mode + ".entered"), "entered handoff before " + mode);
        if (mode == "cancel")
        {
            stop.Cancel();
            try { releasing.GetAwaiter().GetResult(); throw new Exception("handoff ignored cancellation"); }
            catch (OperationCanceledException) { }
        }
        else Check(!releasing.GetAwaiter().GetResult(), "unconfirmed handoff respects deadline");
        Check(Ready(id + "." + mode + ".cancelled"), "running callback received " + mode);
        File.Delete(Marker(id + ".wait"));
        Check(observer.PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(),
            "cancelled acknowledgement cannot reach the next handoff");
    }

    Check((bool)Call(host, "PreparePluginReplace", id) && Ready(id + ".shutdown"),
        "replacement runs cleanup after bus unsubscription");
    File.Delete(Marker(id + ".shutdown"));
    Call(host, "CompletePluginReplace", id, true);
    Check(SpinWait.SpinUntil(() => Observer(Find(id), "Handoff") != null, 8000), "replacement observer ready");
    Check((bool)Call(host, "SetEnabled", id, false) && Ready(id + ".shutdown"),
        "disable runs cleanup after bus unsubscription");
}
CheckLaunchLifetime();
var idle = Find("probe.idle");
var oldWidget = (Action<string, string?>)Call(host, "BindWidgetCommand", idle, true);
Check(SpinWait.SpinUntil(() => Commands(idle).Count == 2, 5000), "idle worker ready");
void RequestIdleExit(string mode)
{
    string path = Marker("probe.idle.exit");
    File.WriteAllText(path + ".tmp", mode);
    File.Move(path + ".tmp", path);
}
if (Environment.GetEnvironmentVariable("VI_DELAY_IDLE_EXIT") == "1")
{
    var delay = File.GetLastWriteTimeUtc(Marker("probe.idle.entered")).AddSeconds(31) - DateTime.UtcNow;
    if (delay > TimeSpan.Zero) Thread.Sleep(delay);
}
#if DEBUG
var idleReader = (Task)Worker("probe.idle").GetType().GetProperty("ReaderCompletion", Members)!.GetValue(Worker("probe.idle"))!;
#endif
RequestIdleExit("inherit");
Check(SpinWait.SpinUntil(() => !PluginFlag(host, "probe.idle", "Enabled")
    && Worker("probe.idle") is null && idle.GetType().GetProperty("CommandProviderV10", Members)!.GetValue(idle) is null,
    5000), "idle crash detaches worker and command provider");
Check(Ready("pipe-child"), "independent output holder ready");
#if DEBUG
Check(idleReader.Wait(3000), "worker releases its pipe reader even while an independent program holds stdout");
#endif
File.WriteAllText(Marker("pipe-child.ping"), "ping");
Check(Ready("pipe-child.reply"), "idle worker exit leaves independent program alive");
Check(!(bool)Call(host, "Reload", "probe.idle"), "inactive worker rejects live reload");
var held = new HeldUi();
var previousUi = SynchronizationContext.Current;
try
{
    SynchronizationContext.SetSynchronizationContext(held);
    Check((bool)Call(host, "SetEnabled", "probe.idle", true), "re-enable failed worker");
}
finally { SynchronizationContext.SetSynchronizationContext(previousUi); }
var fresh = Find("probe.idle");
Check(SpinWait.SpinUntil(() => { held.Drain(); return Commands(fresh).Count == 2; }, 5000), "new worker publishes commands");
oldWidget("hang", null);
var newWidget = (Action<string, string?>)Call(host, "BindWidgetCommand", fresh, false);
newWidget("ping", null);
Check(Ready("probe.idle.reply"), "re-enabled worker responds");
Check(!File.Exists(Marker("probe.idle.blocked")), "old widget cannot send commands to replacement worker");
var idleWorker = Worker("probe.idle");
int publishedViews = 0;
held.Repeat = true;
var once = (Task)Call(idleWorker, "Publish", (Action)(() => publishedViews++), false);
held.Drain();
held.Repeat = false;
Check(once.IsCompletedSuccessfully && publishedViews == 1, "duplicate dispatch applies one worker snapshot");
held.Reject = true;
var dropped = (Task)Call(idleWorker, "Publish", (Action)(() => publishedViews++), true);
held.Reject = false;
held.Drain();
Check(dropped.IsCompletedSuccessfully && publishedViews == 1, "failure notice rejected by closing dispatcher stays dropped");
var lifetime = (CancellationToken)idleWorker.GetType().GetField("_token", Members)!.GetValue(idleWorker)!;
held.Drain();
var burst = Enumerable.Range(0, 20).Select(_ => ((ILaunchHandoffObserver)idleWorker)
    .PrepareForGameLaunchAsync(default)).ToArray();
Check(SpinWait.SpinUntil(() => held.Count >= 8, 2000), "worker reaches UI publication limit");
Check(((ILaunchHandoffObserver)Worker("probe.process")).PrepareForGameLaunchAsync(default)
    .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(), "peer responds with blocked UI consumer");
Check(Task.WhenAll(burst).GetAwaiter().GetResult().All(ok => ok), "twenty handoffs before UI resumes");
Check(held.Count == 8, "worker never posts beyond eight undelivered snapshots");
Check(SpinWait.SpinUntil(() => { held.Drain(); return burst.All(t => t.IsCompletedSuccessfully && t.Result); }, 2500),
    "worker resumes all pending handoffs after UI drains");
Hang("probe.idle");
var busy = (ICommandProviderV10)idleWorker;
for (int i = 0; i < 32; i++) busy.TryExecuteCommand("ping", null);
Check(!busy.TryExecuteCommand("ping", null) && !lifetime.IsCancellationRequested,
    "command backpressure does not revoke a worker");
((ILaunchObserver)idleWorker).OnGameLaunching(new());
Check(lifetime.IsCancellationRequested && !((ILaunchHandoffObserver)idleWorker)
    .PrepareForGameLaunchAsync(default).GetAwaiter().GetResult(), "lost launch notification revokes overloaded worker immediately");
Check(SpinWait.SpinUntil(() => lifetime.IsCancellationRequested, 8000) && PluginFlag(host, "probe.idle", "Enabled"),
    "worker revoked before UI processes pending callbacks");
Check(SpinWait.SpinUntil(() => { held.Drain(); return Worker("probe.idle") is null; }, 4000),
    "delayed failure still detaches the worker");
Check(fresh.GetType().GetProperty("Error", Members)!.GetValue(fresh)?.ToString()?.Contains("queue full") == true,
    "delayed UI reports queue overflow");
// Both workers publish to the same blocked dispatcher.
try
{
    SynchronizationContext.SetSynchronizationContext(held);
    Check((bool)Call(host, "Reload", "probe.uiwait"), "reload peer onto shared dispatcher");
    Check((bool)Call(host, "SetEnabled", "probe.idle", true), "restart on shared dispatcher");
}
finally { SynchronizationContext.SetSynchronizationContext(previousUi); }
var pair = new[] { "probe.idle", "probe.uiwait" }.Select(id => Worker(id)).ToArray();
Check(SpinWait.SpinUntil(() =>
{
    held.Drain();
    return new[] { "probe.idle", "probe.uiwait" }.All(id =>
        Commands(Find(id)).Count == 2);
}, 5000), "shared workers started");
held.Drain();
foreach (var instance in pair)
    Check(Enumerable.Range(0, 12).All(_ => ((ICommandProviderV10)instance).TryExecuteCommand("ping", null)),
        "shared dispatcher accepts burst");
Check(SpinWait.SpinUntil(() => held.Count == 16, 3000), "both consumers reach eight outstanding snapshots");
Thread.Sleep(5500);
Check(held.Count == 16 && pair.All(w => !((CancellationToken)w.GetType().GetField("_token", Members)!.GetValue(w)!).IsCancellationRequested),
    "shared UI stall does not expire healthy plugin callbacks");
var pausedAcks = pair.Cast<ILaunchHandoffObserver>().Select(w => w.PrepareForGameLaunchAsync(default));
Check(Task.WhenAll(pausedAcks).GetAwaiter().GetResult().All(ok => ok) && held.Count == 16,
    "both workers acknowledge while the shared dispatcher remains suspended");
Check(SpinWait.SpinUntil(() =>
{
    held.Drain();
    return new[] { "probe.idle", "probe.uiwait" }.All(id =>
        Commands(Find(id)).Single(c => c.Id == "ping").Description == "12");
}, 2500), "both views converge on the final command state");
foreach (var instance in pair)
{
    var ack = ((ILaunchHandoffObserver)instance).PrepareForGameLaunchAsync(default);
    Check(SpinWait.SpinUntil(() => { held.Drain(); return ack.IsCompleted; }, 2500) && ack.Result,
        "shared dispatcher recovers pending handoffs");
}
held.Drain();
File.Delete(Marker("probe.uiwait.reply"));
File.WriteAllText(Marker("probe.uiwait.rpc"), "go");
Check(((ICommandProviderV10)pair[1]).TryExecuteCommand("ping", null) &&
    SpinWait.SpinUntil(() => held.Count > 0, 2500), "worker host call waiting for dispatcher");
Thread.Sleep(5500);
Check(!File.Exists(Marker("probe.uiwait.reply")) &&
    SpinWait.SpinUntil(() => { held.Drain(); return File.Exists(Marker("probe.uiwait.reply")); }, 3000),
    "queued host call does not consume plugin execution time");
Check((bool)Call(host, "SetEnabled", "probe.idle", false), "retire shared test instance");
Check((bool)Call(host, "SetEnabled", "probe.uiwait", false), "retire shared test peer");
held.Drain();
foreach (bool crash in Environment.GetEnvironmentVariable("VI_LONG_UI_TEST") == "1" ? new[] { true, false } : new[] { true })
{
    File.Delete(Marker("probe.idle.exit"));
    try
    {
        SynchronizationContext.SetSynchronizationContext(held);
        Check((bool)Call(host, "SetEnabled", "probe.idle", true), "restart after blocked UI");
    }
    finally { SynchronizationContext.SetSynchronizationContext(previousUi); }
    var loaded = Find("probe.idle");
    Check(SpinWait.SpinUntil(() => { held.Drain(); return Commands(loaded).Count == 2; }, 5000), "backlog fixture ready");
    var instance = Worker("probe.idle");
    var stopped = (CancellationToken)instance.GetType().GetField("_token", Members)!.GetValue(instance)!;
    using var process = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Marker("probe.idle"))));
    for (int i = 0; i < 12; i++)
        Check(((ICommandProviderV10)instance).TryExecuteCommand("ping", null), "queue short reply");
    Check(SpinWait.SpinUntil(() => held.Count == 8, 3000), "saturated UI before worker stop");
    if (crash) RequestIdleExit("stop");
    Check(SpinWait.SpinUntil(() => stopped.IsCancellationRequested, crash ? 3500 : 190000) &&
        process.WaitForExit(3000), "saturated worker reclaimed without UI dispatch");
    Check(SpinWait.SpinUntil(() => { held.Drain(); return Worker("probe.idle") is null; }, 3000) &&
        !PluginFlag(host, "probe.idle", "Enabled") && Commands(loaded).Count == 0, "queued snapshots cannot restore dead worker");
    Check(loaded.GetType().GetProperty("Error", Members)!.GetValue(loaded)?.ToString()?.Contains(
        crash ? "EndOfStreamException" : "TimeoutException") == true, "backlog termination cause");
    Check(Worker("probe.process") is ILaunchHandoffObserver peerWorker &&
        peerWorker.PrepareForGameLaunchAsync(default).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(),
        ("peer survives saturated worker stop " + processPlugin.GetType().GetProperty("Error", Members)!.GetValue(processPlugin)).Trim());
}
if (int.TryParse(Environment.GetEnvironmentVariable("VI_WORKER_CYCLES"), out int cycles) && cycles > 0)
{
    var healthy = (ILaunchHandoffObserver)Worker("probe.process");
    var retired = new List<WeakReference>();
    using var parent = System.Diagnostics.Process.GetCurrentProcess();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    void Sample()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        parent.Refresh();
        Console.WriteLine($"SOAK cycles={retired.Count} live={retired.Count(w => w.IsAlive)} " +
            $"handles={parent.HandleCount} private={parent.PrivateMemorySize64} seconds={watch.Elapsed.TotalSeconds:F1}");
    }
    WeakReference Restart(bool hang)
    {
        const string id = "probe.idle";
        File.Delete(Marker(id + ".exit"));
        File.Delete(Marker(id + ".blocked"));
        Check((bool)Call(host, "SetEnabled", id, true) && CommandsReady(id), "cycle ready");
        var worker = Worker(id);
        using var process = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Marker(id))));
        if (hang) Hang(id); else RequestIdleExit("stop");
        var deadline = Environment.TickCount64 + 10000;
        do
        {
            Check(ReferenceEquals(healthy, Worker("probe.process")) && healthy.PrepareForGameLaunchAsync(default)
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(), "cycle peer responds");
        } while (!process.WaitForExit(500) && Environment.TickCount64 < deadline);
        Check(process.HasExited && SpinWait.SpinUntil(() => Worker(id) is null &&
            !PluginFlag(host, id, "Enabled"), 3000), "cycle process and binding retired");
        return new WeakReference(worker);
    }
    Sample();
    for (int cycle = 1; cycle <= cycles; cycle++)
    {
        retired.Add(Restart(cycle % 2 == 0));
        if (cycle % 5 == 0) Sample();
    }
    Check(SpinWait.SpinUntil(() =>
    {
        GC.Collect();
        return retired.All(w => !w.IsAlive);
    }, 5000), "retired worker references reclaimed");
    Sample();
}
Call(host, "RaiseThemeChanged");
Check(Ready("probe.command.theme"), "worker theme notification");
Send("probe.command", "paint");
Check(Ready("probe.command.denied"), "ungranted theme override refused");
Call(host, "SetPluginCapabilityWithResult", "probe.command", PluginCapabilities.ThemeOverride, true);
Send("probe.command", "paint");
Check(Ready("probe.command.painted"), "worker theme ARGB roundtrip");
{
    const string themeId = "probe.command";
    var initial = Call(host, "SettingsFor", themeId);
    var publish = initial.GetType().GetField("_publish", Members)!.GetValue(initial)!;
    foreach (string operation in new[] { "clear-one", "paint", "clear-all", "paint" })
    {
        string marker = Marker(themeId + "." + (operation == "paint" ? "painted" : operation));
        File.Delete(marker);
        lock (publish)
        {
            Send(themeId, operation);
            Check(SpinWait.SpinUntil(() => Directory.EnumerateFiles(Path.Combine(data, "plugin-settings"),
                themeId + ".json.*.tmp").Any(), 2000) && !File.Exists(marker), operation + " pending disk write");
            Check(((ILaunchHandoffObserver)Worker("probe.process")).PrepareForGameLaunchAsync(default)
                .GetAwaiter().GetResult(), operation + " peer responsive");
        }
        Check(Ready(themeId + "." + (operation == "paint" ? "painted" : operation)), operation + " completed");
    }
    lock (publish)
    {
        File.Delete(Marker(themeId + ".painted"));
        Send(themeId, "paint");
        Check(Ready(themeId + ".painted"), "same color avoids disk commit");
    }
    var stores = (IDictionary<string, IPluginSettings>)hostType.GetField("_settings", Members)!.GetValue(host)!;
    stores.Remove(themeId);
    var coldTheme = Call(host, "SettingsFor", themeId);
    var loading = (SemaphoreSlim)coldTheme.GetType().GetField("_loading", Members)!.GetValue(coldTheme)!;
    Call(host, "DropRuntimeBrushes", themeId);
    loading.Wait();
    try
    {
        File.Delete(Marker(themeId));
        Check((bool)Call(host, "Reload", themeId), "cold theme reload queued");
        var waiting = Worker(themeId);
        var revoked = (CancellationToken)waiting.GetType().GetProperty("Lifetime", Members)!.GetValue(waiting)!;
        Check(((ILaunchHandoffObserver)Worker("probe.process")).PrepareForGameLaunchAsync(default)
            .GetAwaiter().GetResult() && !File.Exists(Marker(themeId)), "peer active during theme restore");
        Check((bool)Call(host, "Reload", themeId) && revoked.IsCancellationRequested, "pending theme worker revoked");
        Check(Ready(themeId) && ((System.Collections.IDictionary)Call(host, "OverridesOf", themeId)).Count == 0,
            "theme timeout starts worker without stale brushes");
    }
    finally { loading.Release(); }
    Check((bool)Call(host, "Reload", themeId) &&
        SpinWait.SpinUntil(() => ((System.Collections.IDictionary)Call(host, "OverridesOf", themeId)).Count > 0, 5000),
        "subsequent theme reload restores saved brush");
    Check(CommandsReady(themeId), "reloaded theme command ready");
}
{
    const string first = "probe.command", second = "probe.rival";
    Install(second, true);
    Call(host, "ScanForNew", false);
    Call(host, "SetPluginCapabilityWithResult", second, PluginCapabilities.ThemeOverride, true);
    IThemeService Theme(string id) => (IThemeService)Find(id).GetType().GetProperty("Theme", Members)!.GetValue(Find(id))!;
    IPluginSettings Settings(string id) => (IPluginSettings)Call(host, "SettingsFor", id);
    void Restore(string id) => Call(host, "RestoreBrushOverrides",
        Find(id).GetType().GetProperty("Manifest", Members)!.GetValue(Find(id))!, Settings(id), Find(id));
    var entry = Theme(first).BrushOverrides.First();
    string key = entry.Key;
    Settings(second).Set("theme.brush." + key, "#FF123456");
    foreach (bool reverse in new[] { true, false })
    {
        Call(host, "DropRuntimeBrushes", first);
        Restore(reverse ? second : first);
        Check(Theme(reverse ? second : first).BrushOverrides.ContainsKey(key), "first available brush is visible");
        Restore(reverse ? first : second);
        Check(Theme(first).BrushOverrides[key] == entry.Value && !Theme(second).OverrideBrush(key, entry.Value),
            "scan order wins and live conflict returns false");
    }
    Call(host, "DropRuntimeBrushes", first);
    Restore(second);
    var live = Theme(second).BrushOverrides[key];
    Check(Theme(second).OverrideBrush(key, live), "same color explicit claim succeeds");
    Restore(first);
    Check(Theme(second).BrushOverrides[key] == live, "late restore cannot overwrite explicit claim");
    Check(Theme(second).ClearBrushOverride(key), "clear live override");
    Restore(first);
    Check(!Theme(first).BrushOverrides.ContainsKey(key), "cleared brush ignores pending restore");
    Check((bool)Call(host, "Reload", first) &&
        SpinWait.SpinUntil(() => Theme(first).BrushOverrides.ContainsKey(key), 5000) && CommandsReady(first), "new load can restore after clear");
}
Send("probe.process", "broadcast");
Check(Ready("probe.command.received"), "worker bus publisher identity and payload");
Hang("probe.command");
Send("probe.process", "broadcast");
Check(Ready("probe.process.sent2") && !File.Exists(Marker("probe.command.duplicate")), "publisher survives hung subscriber");
Send(Main, "ping");
Check(Ready(Main + ".reply"), "healthy command survives both failures");
Check(SpinWait.SpinUntil(() => !PluginFlag(host, "probe.command", "Enabled"), 8000), "hung command times out");
bool Gone(int pid)
{
    try { using var process = System.Diagnostics.Process.GetProcessById(pid); return process.HasExited; }
    catch (ArgumentException) { return true; }
}
Check(Gone(int.Parse(File.ReadAllText(Marker("probe.command")))) &&
    Gone(int.Parse(File.ReadAllText(Marker("probe.hang.entered")))), "timed-out processes gone");
Check(SpinWait.SpinUntil(() => ((System.Collections.IDictionary)Call(host, "OverridesOf", "probe.command")).Count == 0, 3000),
    "hung worker releases runtime brushes");
if (desktop)
{
    using var child = OpenPicker();
    Check((bool)Call(host, "Reload", "probe.process") && child.WaitForExit(4000), "unload closes worker and picker");
}
int previous = int.Parse(File.ReadAllText(Marker(Main)));
Check((bool)Call(host, "Reload", Main), "DLL plugin reload");
Check(SpinWait.SpinUntil(() => Gone(previous), 4000), "old process reclaimed after reload");
Install("probe.new", true);
Call(host, "ScanForNew", false);
Check(Ready("probe.new"), "rescan loads new DLLs");
Check((bool)Call(Catalog(host), "DefaultFor", "plugin:probe.new.worker"), "worker registers its own channel");
Check((bool)Call(host, "PreparePluginReplace", Swap), "prepare replacement of a declarative plugin");
Install(Swap, true);
Call(host, "CompletePluginReplace", Swap, true);
Check(Ready(Swap) && PluginFixture.Starts == 0, "hot replacement isolated");
Check((bool)Call(host, "Reload", Widget), "declarative plugins can still reload");
int nextPid = int.Parse(File.ReadAllText(Marker("probe.new")));
Hang(Main);
Send("probe.new", "ping");
Check(Ready("probe.new.reply"), "reverse failure isolation");
Call(host, "RequestLegacy", Find(Main), true);
Check(PluginFixture.Starts == 0, "grant requires restart");
object Worker(string id) => Find(id).GetType().GetProperty("Worker", Members)!.GetValue(Find(id))!;
var blocked = (ILaunchHandoffObserver)Worker(Main);
Check(blocked.PrepareForGameLaunchAsync(new CancellationToken(true)).IsCanceled, "pre-cancelled handoff");
var pending = blocked.PrepareForGameLaunchAsync(CancellationToken.None);
Check(!pending.IsCompleted, "handoff queued behind blocked plugin");
var worker = Worker("probe.new");
var sourceToken = (CancellationTokenSource)worker.GetType().GetField("_stop", Members)!.GetValue(worker)!;
using var unblock = new ManualResetEventSlim();
using var entered = new ManualResetEventSlim();
using var callback = sourceToken.Token.Register(() => { entered.Set(); unblock.Wait(4000); });
var elapsed = System.Diagnostics.Stopwatch.StartNew();
Call(host, "StopWorkers");
Check(elapsed.ElapsedMilliseconds < 1500 && entered.Wait(2000), "blocking cancellation does not block shutdown");
unblock.Set();
Check(pending.Wait(1200) && !pending.Result, "stop rejects queued handoff without timing out");
Call(host, "Shutdown");
Check(SpinWait.SpinUntil(() => Gone(nextPid), 4000), "shutdown reclaims worker");
host = Start();
bool Compatible(object owner, string id) => PluginFlag(owner, id, "Compatibility");
Check(PluginFixture.Starts == 0 && Compatible(host, Main) && !Compatible(host, quick) && Worker(Main) != null,
    "only selected DLL uses isolated compatibility");
var other = Start();
Check(PluginFixture.Starts == 0 && Compatible(other, Main) && WorkerFrom(other) != null, "another session uses its own approved instance");
object Catalog(object owner) => hostType.GetProperty("NotificationCatalog", Members)!.GetValue(owner)!;
IPluginNotifications Channels(object owner)
{
    var plugin = Call(owner, "FindPlugin", Main);
    return (IPluginNotifications)plugin.GetType().GetProperty("Notifications", Members)!.GetValue(plugin)!;
}
bool DefaultOn(object owner) => (bool)Call(Catalog(owner), "DefaultFor", "plugin:" + Main + ".test");
var previousChannels = Channels(other);
int notices = 0;
Call(Catalog(other), "add_Changed", (Action)(() => throw new InvalidOperationException("subscriber")));
Call(Catalog(other), "add_Changed", (Action)(() => notices++));
Channels(host).Register("test", "primary");
previousChannels.Register("test", "secondary", "", false);
Check(DefaultOn(host) && !DefaultOn(other) && notices == 1, "notification defaults and failing subscriber isolated by host");
Call(host, "RequestLegacy", Find(Main), false);
Check((bool)Call(other, "Reload", Main) && WorkerFrom(other) != null && !Compatible(other, Main) && PluginFixture.Starts == 0,
    "other session observes revoked grant");
Check(DefaultOn(host) && notices == 2, "unloading duplicate ID preserves other host");
Channels(other).Register("test", "new", "", false);
previousChannels.Register("test", "expired");
previousChannels.Show("general", "expired", "");
Check(!DefaultOn(other) && notices == 3, "late notification registration ignored after reload");
object? WorkerFrom(object owner)
{
    var plugin = Call(owner, "FindPlugin", Main);
    return plugin.GetType().GetProperty("Worker", Members)!.GetValue(plugin);
}
Call(host, "RequestLegacy", Find(Main), true);
Check((bool)Call(other, "Reload", Main) && WorkerFrom(other) != null, "regrant still requires restart");
var cleanupWorker = WorkerFrom(other)!;
var cleanupSubscriptions = (Dictionary<int, IDisposable>)cleanupWorker.GetType()
    .GetField("_subscriptions", Members)!.GetValue(cleanupWorker)!;
int cleanupCount = 0;
lock (cleanupSubscriptions)
{
    cleanupSubscriptions.Add(-1, new CleanupFixture(() => throw new IOException("cleanup")));
    cleanupSubscriptions.Add(-2, new CleanupFixture(() => cleanupCount++));
}
Call(other, "Shutdown");
Call(other, "Shutdown");
Check(cleanupCount == 1 && cleanupSubscriptions.Count == 0, "failed cleanup cannot strand other subscriptions");
Call(host, "Shutdown");
Call(host, "Shutdown");
foreach (var owner in new[] { host, other })
{
    Call(owner, "Start");
    Check(!(bool)Call(owner, "Reload", Main) && !(bool)Call(owner, "SetEnabled", Main, true) &&
        ((System.Collections.IList)Call(owner, "ScanForNew", false)).Count == 0 &&
        !PluginFlag(owner, Main, "Enabled") && WorkerFrom(owner) == null,
        "closed host rejects activation, late scans and reload");
    var retired = Call(owner, "FindPlugin", Main);
    Check(!(bool)Call(owner, "RequestLegacy", retired, false) &&
        !(bool)Call(owner, "RequestLegacy", retired, true) &&
        (bool)Call(owner, "LegacyRequested", retired), "closed host preserves restart consent");
    foreach (string key in new[] { "allowMods", "allowThemeOverrides", "allowStorage" })
    {
        bool original = (bool)Call(owner, "GetPreference", key, true);
        Call(owner, "Set" + char.ToUpperInvariant(key[0]) + key[1..], !original);
        Check((bool)Call(owner, "GetPreference", key, true) == original, $"closed host preserves {key}");
    }
    var registry = hostType.GetField("_capabilitySessions", Members)!.GetValue(owner)!;
    Check(((System.Collections.IDictionary)registry.GetType().GetField("_active", Members)!.GetValue(registry)!).Count == 0,
        "shutdown retires all capability sessions");
}
Check(PluginFixture.Stops == 0, "no compatibility lifecycle callbacks in host");
var consent = Directory.GetFiles(Path.Combine(data, "plugin-compatibility"), "plugins-dll-consent.v1", SearchOption.AllDirectories).Single();
File.WriteAllBytes(consent, [1, 1]);
var damaged = Start();
Check(!Compatible(damaged, Main) && WorkerFrom(damaged) != null && PluginFixture.Starts == 0, "damaged consent does not load DLL in process");
Check((bool)Call(damaged, "RequestLegacy", Call(damaged, "FindPlugin", quick), true), "grant mixed Mod fixture");
Call(damaged, "Shutdown");
host = Start();
try
{
    var ordered = (System.Collections.IList)hostType.GetField("_plugins", Members)!.GetValue(host)!;
    var legacy = Find(quick);
    ordered.Remove(legacy);
    ordered.Insert(0, legacy);
    string Describe(string id)
    {
        var item = Find(id);
        return $"{id} enabled={Flag(item, "Enabled")} worker={Worker(id) != null} " +
            $"error={item.GetType().GetProperty("Error", Members)!.GetValue(item)}";
    }
    Check(Compatible(host, quick) && Worker(quick) != null && Flag(legacy, "Enabled") &&
        SpinWait.SpinUntil(() => ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", quick)).Count == 2, 8000)
        && Ready(quick + ".dispatcher"), "mixed isolated WinUI provider " + Describe(quick));
    int declarations = 0;
    bool isolated = SpinWait.SpinUntil(() =>
        (declarations = ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", slow)).Count) == 2, 5000);
    Check(isolated && Worker(slow) != null && PluginFlag(host, slow, "Enabled"),
        $"mixed isolated provider {Describe(slow)} declarations={declarations}");
    GrantMod(quick, true);
    GrantMod(slow, true);
    Check(Observer(legacy, "Legacy") != null && Observer(Find(slow), "Legacy") != null, "mixed launch subscriptions");
    Call(host, "NotifyLaunching", new LaunchSessionInfo { RepositoryId = "fixture/mixed-launch" });
    string ready = Marker(quick + ".peer.ready"), late = Marker(quick + ".peer.late");
    Check(SpinWait.SpinUntil(() => File.Exists(ready) || File.Exists(late), 8000)
        && File.Exists(ready) && !File.Exists(late), "worker receives launch before legacy callback returns");
    var mixedPlan = Plan();
    ((Task<List<string>>)Call(host, "ApplyModsAsync", mixedPlan, "mixed", "Repo", "1", CancellationToken.None))
        .GetAwaiter().GetResult();
    Check(File.ReadAllText(Marker("mixed.callback")) == File.ReadAllText(Marker(quick + ".dispatcher")), "isolated Mod reached peer during compatibility callback");
    Check(ArgsFor(mixedPlan).SequenceEqual(["--legacy", "--isolated"]), "mixed Mod merge keeps declaration order");
    foreach (string target in new[] { quick, slow, "global" })
    {
        var plan = Plan();
        string key = "hold-" + target;
        var waiting = (Task<List<string>>)Call(host, "ApplyModsAsync", plan, key, "Repo", "1", CancellationToken.None);
        try
        {
            Check(Ready(key) && !waiting.IsCompleted, $"mixed pending {target}");
            if (target == "global")
            {
                Call(host, "SetAllowMods", false);
                Call(host, "SetAllowMods", true);
            }
            else
            {
                GrantMod(target, false);
                GrantMod(target, true);
            }
        }
        finally { File.WriteAllText(Marker(key + ".resume"), "go"); }
        var mixedNotes = waiting.GetAwaiter().GetResult();
        string[] expected = target == quick ? ["--isolated"] : target == slow ? ["--legacy"] : [];
        Check(ArgsFor(plan).SequenceEqual(expected),
            $"discard revoked mixed result {target} (got {string.Join(",", ArgsFor(plan))}, notes {string.Join(",", mixedNotes)})");
    }
    var freshPlan = Plan();
    ((Task<List<string>>)Call(host, "ApplyModsAsync", freshPlan, "mixed", "Repo", "1", CancellationToken.None))
        .GetAwaiter().GetResult();
    Check(ArgsFor(freshPlan).SequenceEqual(["--legacy", "--isolated"]), "fresh mixed launch after regrant");
    File.WriteAllText(Marker(quick + ".fail"), "fail");
    try
    {
        Call(host, "Reload", quick);
        Check(Ready(quick + ".cleanup") && SpinWait.SpinUntil(() => !PluginFlag(host, quick, "Enabled"), 8000),
            "failed compatibility initialization rejected");
    }
    finally { File.Delete(Marker(quick + ".fail")); }
    Check(File.ReadAllText(Marker(quick + ".cleanup")) == "stop" && PluginFixture.Stops == 0,
        "failed compatibility instance cleaned exactly once in worker");
    Check(PluginFlag(host, slow, "Enabled") && (bool)Call(host, "SetEnabled", quick, true) &&
        SpinWait.SpinUntil(() => ((IReadOnlyList<ModDefinition>)Call(host, "ModsFor", quick)).Count == 2, 8000),
        "peer survives failed initialization and re-enable works");
    foreach (var fault in new[] { "hang", "crash-compat" })
    {
        Check(Compatible(host, quick) && CommandsReady(quick) && CommandsReady(slow), "compatibility workers ready");
        int pid = int.Parse(File.ReadAllText(Marker(quick)));
        Check(pid != Environment.ProcessId && !Gone(pid), "compatibility process is separate");
        File.Delete(Marker(slow + ".reply"));
        if (fault == "hang") Hang(quick); else Send(quick, fault);
        Send(slow, "ping");
        Check(Ready(slow + ".reply") && PluginFlag(host, slow, "Enabled"), "peer survives compatibility " + fault);
        Check(SpinWait.SpinUntil(() => Gone(pid) && !PluginFlag(host, quick, "Enabled"), 10000),
            "compatibility worker reclaimed after " + fault);
        if (fault == "hang") Check((bool)Call(host, "SetEnabled", quick, true), "compatibility restart");
    }
}
finally { Call(host, "Shutdown"); }
File.WriteAllText(list, "null");
var badList = Start();
Check(File.ReadAllText(list) == "null", "invalid disabled list is preserved");
Call(badList, "Shutdown");
Console.WriteLine($"{count} plugin host checks passed");

public class PluginFixture : ILauncherPlugin, ICommandProvider, ILaunchObserver
{
    // Each load has its own AssemblyLoadContext. Use a counter shared by this test process.
    private const string Counter = "LauncherVI.PluginHostChecks.Starts";
    internal static int Starts => AppContext.GetData(Counter) as int? ?? 0;
    protected string _file = "";
    protected IPluginHost? _bridge;
    private System.Net.Http.HttpClient? _authorized;
    private IPluginBus? _waitBus;
    public void OnGameLaunching(LaunchSessionInfo session)
    {
        File.WriteAllText(_file + ".launch", "ok");
        if (session.RepositoryId != "fixture/mixed-launch") return;
        var marker = Path.Combine(Path.GetDirectoryName(_file)!, "mixed.launch");
        if (Path.GetFileName(_file) == "probe.mod.slow") File.WriteAllText(marker, "ok");
        if (Path.GetFileName(_file) == "probe.mod.quick")
        {
            // Windows can expose a renamed file before the rename handle closes.
            // Encode the outcome in the name so the observer never opens the file.
            bool arrived = SpinWait.SpinUntil(() => File.Exists(marker), 2000);
            File.WriteAllText(_file + (arrived ? ".peer.ready" : ".peer.late"), string.Empty);
        }
    }
    public void OnGameStarted(LaunchSessionInfo session) { }
    public void OnGameExited(GameExitInfo session) { }
    public void Initialize(IPluginHost host)
    {
        AppContext.SetData(Counter, Starts + 1);
        string id = host.Manifest.Id;
        if (id == "probe.uiwait") _waitBus = host.Services.Get<IPluginBus>();
        if (id == "probe.mod.quick" && SynchronizationContext.Current != null)
        {
            _file = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, id);
            File.WriteAllText(_file + ".dispatcher", Environment.ProcessId.ToString());
            if (File.Exists(_file + ".fail"))
            {
                _failed = true;
                throw new InvalidOperationException("fixture initialize failed");
            }
        }
        if (id == "probe.command")
        {
            _bridge = host;
            IDisposable? subscription = null;
            subscription = host.Services.Get<IPluginBus>().Subscribe("example", (sender, body) =>
            {
                if (sender != "probe.process" || body != "sample") return;
                subscription!.Dispose();
                subscription.Dispose();
                File.WriteAllText(_file + (File.Exists(_file + ".received") ? ".duplicate" : ".received"), "ok");
            });
            host.Bus.Subscribe("example", (_, _) => { });
            host.Services.Get<IThemeService>().Changed += (_, e) => File.WriteAllText(_file + ".theme", e.Snapshot.Material);
        }
        if (id == "probe.process")
        {
            if (host.Services.TryGet<IDanmakuNotifications>() != null)
                throw new InvalidOperationException("Third-party worker received private mention service");
            _bridge = host;
            var core = host.Services.Get<IPluginHostV8>();
            _ = core.Services.Get<ISystemService>().ReadLoad();
            if (core.Manifest.Id != id || host.Mods.Count != 0) throw new InvalidOperationException();
        }
        if (id == "probe.new") host.Services.Get<IPluginNotifications>().Register("worker", "Worker");
        _file = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, id);
        if (id == "probe.process")
        {
            var account = host.Services.Get<IPluginAccount>();
            if (!account.SignedIn && account.CreateAuthorizedClient() == null)
                File.WriteAllText(_file + ".guest", "ok");
            account.Changed += (_, _) =>
            {
                if (account.SignedIn && account.DisplayName == "Tester" && account.AvatarUrl == "avatar" && account.BadgeId == "probe")
                    File.WriteAllText(_file + ".login", "ok");
            };
        }
        File.WriteAllText(_file + ".entered", Environment.ProcessId.ToString());
        if (id == "probe.idle" && Environment.ProcessPath!.EndsWith("LauncherVI.exe"))
        {
            if (File.Exists(_file + ".exit")) File.WriteAllText(_file + ".reloaded", "ready");
            else _ = Task.Run(async () =>
            {
                while (!File.Exists(_file + ".exit")) await Task.Delay(25);
                if (File.ReadAllText(_file + ".exit") == "inherit")
                {
                    using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        Environment.GetEnvironmentVariable("VI_HOST_PROBE_EXE")!)
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                        ArgumentList = { Environment.GetEnvironmentVariable("VI_HOST_PROBE_DLL")!, "--pipe-probe" }
                    });
                }
                Environment.Exit(8);
            });
        }
        if (id == "probe.hang")
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Environment.GetEnvironmentVariable("VI_HOST_PROBE_EXE")!)
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { Environment.GetEnvironmentVariable("VI_HOST_PROBE_DLL")!, "--independent-probe" }
            });
            Thread.Sleep(12000);
        }
        if (id == "probe.crash" && Environment.ProcessPath!.EndsWith("LauncherVI.exe")) Environment.Exit(7);
        _file = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, id);
        File.WriteAllText(_file, Environment.ProcessId.ToString());
    }
    public IEnumerable<PluginCommand> GetCommands()
    {
        if (_file.EndsWith("probe.mod.quick") && Environment.ProcessPath!.EndsWith("LauncherVI.exe"))
            yield return new() { Id = "crash-compat", Execute = () => Environment.Exit(72) };
        yield return new() { Id = "hang", Execute = () => { File.WriteAllText(_file + ".blocked", Environment.ProcessId.ToString()); Thread.Sleep(12000); } };
        var ping = new PluginCommand { Id = "ping" };
        int calls = 0;
        ping.Execute = () =>
        {
            ping.Description = (++calls).ToString();
            if (_waitBus != null && File.Exists(_file + ".rpc")) _waitBus.Publish("uiwait", "ok");
            File.WriteAllText(_file + ".reply", "ok");
        };
        yield return ping;
        if (_bridge is { } bridge)
        {
            yield return new() { Id = "headers", Execute = () =>
            {
                _authorized = bridge.Account.CreateAuthorizedClient()!;
                _ = _authorized.GetAsync(File.ReadAllText(_file + ".site"),
                    System.Net.Http.HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                File.WriteAllText(_file + ".headers", "ok");
            }};
            yield return new() { Id = "account", Execute = () =>
            {
                _authorized = bridge.Account.CreateAuthorizedClient()!;
                foreach (var suffix in new[] { ".site", ".external" })
                    if (_authorized.GetByteArrayAsync(File.ReadAllText(_file + suffix)).GetAwaiter().GetResult().Length != 65537) return;
                File.WriteAllText(_file + ".streamed", "ok");
            }};
            yield return new() { Id = "stale", Execute = () =>
            {
                try { _authorized!.GetAsync(File.ReadAllText(_file + ".site")).GetAwaiter().GetResult(); }
                catch (System.Net.Http.HttpRequestException) { File.WriteAllText(_file + ".stale", "ok"); }
            }};
            yield return new() { Id = "http", Execute = () =>
            {
                using var client = bridge.Services.Get<IHttpAccess>().CreateClient();
                try
                {
                    if (client.GetStringAsync(File.ReadAllText(_file + ".url")).GetAwaiter().GetResult() == "ok")
                        File.WriteAllText(_file + ".connected", "ok");
                }
                catch (System.Net.Http.HttpRequestException error) when (error.InnerException is OperationCanceledException)
                { File.WriteAllText(_file + ".aborted", "ok"); }
                catch (System.Net.Http.HttpRequestException error) when (error.Message == "Launcher VI is in offline mode.")
                { File.WriteAllText(_file + ".offline", "ok"); }
            }};
            yield return new() { Id = "picker", Execute = () =>
            {
                var first = bridge.Services.Get<IFilePickerService>().PickFileAsync("VI picker probe", [new("Text", "txt")]);
                if (bridge.Files.PickFolderAsync("VI duplicate").GetAwaiter().GetResult() == null)
                    File.WriteAllText(_file + ".single", "ok");
                if (first.GetAwaiter().GetResult() == null) File.WriteAllText(_file + ".cancelled", "ok");
            }};
            yield return new() { Id = "broadcast", Execute = () =>
            {
                bridge.Bus.Publish("example", "sample");
                if (bridge.Bus.KnownTopics.Contains("example"))
                    File.WriteAllText(_file + (File.Exists(_file + ".sent1") ? ".sent2" : ".sent1"), "ok");
            }};
            yield return new() { Id = "clear-one", Execute = () =>
            {
                if (bridge.Theme.ClearBrushOverride(bridge.Theme.OverridableBrushKeys.First()))
                    File.WriteAllText(_file + ".clear-one", "ok");
            }};
            yield return new() { Id = "clear-all", Execute = () =>
            {
                bridge.Theme.ClearBrushOverrides();
                if (bridge.Theme.BrushOverrides.Count == 0) File.WriteAllText(_file + ".clear-all", "ok");
            }};
            yield return new() { Id = "paint", Execute = () =>
            {
                var theme = bridge.Theme;
                var key = theme.OverridableBrushKeys.First();
                var color = Windows.UI.Color.FromArgb(200, 5, 17, 95);
                if (!theme.OverrideBrush(key, color)) File.WriteAllText(_file + ".denied", "ok");
                else if (theme.BrushOverrides[key] == color) File.WriteAllText(_file + ".painted", "ok");
            }};
            var storage = bridge.Storage;
            yield return new() { Id = "storage", Execute = () =>
            {
                var allowed = bridge.Services.Has<IStorageService>();
                if (storage.Resolve("../invalid") != "" || storage.TryWriteText("probe.txt", allowed ? "ok" : "bad") != allowed
                    || !storage.TryReadText("probe.txt", out var value) || value != "ok") return;
                File.WriteAllText(_file + (allowed ? ".written" : ".revoked"), "ok");
            }};
            yield return new() { Id = "confirm", Execute = () =>
            {
                if (bridge.Services.Get<IPluginDialogService>().ConfirmAsync("probe", "?", "ok", "cancel").GetAwaiter().GetResult())
                    File.WriteAllText(_file + ".confirmed", "ok");
            }};
            yield return new() { Id = "nested", Execute = () =>
            {
                bridge.CopyToClipboard("probe");
                File.WriteAllText(_file + ".copied", "ok");
                bridge.ExecuteCommand("PING");
            }};
        }
    }
    internal static int Stops => AppContext.GetData(Counter + ".stops") as int? ?? 0;
    private bool _failed;
    public void Shutdown()
    {
        if (_failed) File.AppendAllText(_file + ".cleanup", "stop");
        AppContext.SetData(Counter + ".stops", Stops + 1);
    }
}

public sealed class ProcessFixture : PluginFixture, IGameProcessObserver, ILaunchHandoffObserver, IWidgetProvider
{
    public IEnumerable<WidgetDescriptor> GetWidgets() =>
    [
        new() { Id = "dynamic", CreateView = () => throw new InvalidOperationException(),
            BuiltInSurfaceOnly = true, PreferredWidth = 211, PreferredHeight = 97,
            Render = context => new UiNode { Text = context.Placement is
                { InstanceId: "probe.process/dynamic", PluginId: "probe.process", WidgetId: "dynamic", Width: 211, Height: 97 }
                ? context.Text("settings") switch
                {
                    "设置" when _bridge!.Window.IsActive && !_bridge.Window.IsMinimized => Environment.ProcessId.ToString(),
                    "Settings" when !_bridge!.Window.IsActive && _bridge.Window.IsMinimized => "background",
                    _ => "transition"
                } : "invalid context" } },
        new() { Id = "fixed", CreateView = () => throw new InvalidOperationException(),
            Render = _ =>
            {
                if (_holdRender)
                {
                    _holdRender = false;
                    File.WriteAllText(Gate + ".entered", "ok");
                    SpinWait.SpinUntil(() => !File.Exists(Gate), 4100);
                }
                throw new InvalidOperationException("render");
            }, Body = new UiNode { Text = "fallback" } }
    ];
    public void OnGameProcessChanged(GameProcessEvent change) =>
        File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, "probe.process.events"),
            $"{change.AttemptId} {change.Stage} {change.ProcessId} {change.ExitCode?.ToString() ?? "-"}{Environment.NewLine}");
    private string Gate => _file + ".holdRender";
    private volatile bool _holdRender;
    public Task<bool> PrepareForGameLaunchAsync(CancellationToken cancellation)
    {
        _holdRender = File.Exists(Gate);
        return Task.FromResult(!File.Exists(Gate + ".deny"));
    }
}

public sealed class LaunchFixture : ILauncherPlugin, ILaunchHandoffObserver, IModProvider
{
    private string _file = "";
    private IDisposable? _subscription;
    public void Initialize(IPluginHost host)
    {
        _file = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, host.Manifest.Id);
        _subscription = host.Bus.Subscribe("lifetime", (_, _) => { });
        File.WriteAllText(_file + ".initializing", "ok");
        if (!SpinWait.SpinUntil(() => !File.Exists(_file + ".hold"), 4000))
            throw new TimeoutException("first snapshot not released");
    }
    public IEnumerable<ModDefinition> GetMods() => [new() { Id = Path.GetFileName(_file) }];
    public ModContribution? Contribute(ModLaunchContext context) => new() { Arguments = { "--first-frame" } };
    private void Record(string stage) => File.AppendAllText(_file + ".events", stage + Environment.NewLine);
    public void OnGameLaunching(LaunchSessionInfo info) => Record("launch");
    public void OnGameStarted(LaunchSessionInfo info) => Record("start");
    public void OnGameExited(GameExitInfo info) => Record("exit");
    public async Task<bool> PrepareForGameLaunchAsync(CancellationToken token)
    {
        Record("handoff");
        if (!File.Exists(_file + ".wait")) return true;
        string marker = _file + "." + File.ReadAllText(_file + ".wait");
        File.WriteAllText(marker + ".entered", "ok");
        try { await Task.Delay(Timeout.Infinite, token); }
        finally { if (token.IsCancellationRequested) File.WriteAllText(marker + ".cancelled", "ok"); }
        return false;
    }
    public void Shutdown()
    {
        _subscription?.Dispose();
        // The test consumes this signal before starting the replacement worker.
        File.WriteAllText(_file + ".shutdown.tmp", "done");
        File.Move(_file + ".shutdown.tmp", _file + ".shutdown", overwrite: true);
    }
}

public sealed class ModFixture : PluginFixture, IModProvider
{
    public IEnumerable<ModDefinition> GetMods() => [new() { Id = Path.GetFileName(_file) }];
    public ModContribution? Contribute(ModLaunchContext context)
    {
        File.AppendAllText(_file + ".mod", context.RepositoryId + Environment.NewLine);
        if (context.RepositoryId.StartsWith("hold-", StringComparison.Ordinal))
        {
            bool legacy = _file.EndsWith(".quick");
            if (!legacy)
            {
                string signal = Path.Combine(Path.GetDirectoryName(_file)!, context.RepositoryId);
                File.WriteAllText(signal, "waiting");
                SpinWait.SpinUntil(() => File.Exists(signal + ".resume"), 4000);
            }
            return new ModContribution { Arguments = { legacy ? "--legacy" : "--isolated" } };
        }
        if (context.RepositoryId == "mixed")
        {
            var directory = Path.GetDirectoryName(_file)!;
            string signal = Path.Combine(directory, "mixed.request");
            bool legacy = _file.EndsWith(".quick");
            if (legacy)
            {
                bool sent = SpinWait.SpinUntil(() => File.Exists(signal), 1500);
                File.WriteAllText(Path.Combine(directory, "mixed.callback"), sent ? Environment.ProcessId.ToString() : "late");
            }
            else File.WriteAllText(signal, "ready");
            return new ModContribution { Arguments = { legacy ? "--legacy" : "--isolated" } };
        }
        if (context.RepositoryId == "cancel")
        {
            File.WriteAllText(_file + ".cancel", "entered");
            Thread.Sleep(500);
        }
        if (_file.EndsWith(".slow")) Thread.Sleep(12000);
        if (File.Exists(_file + ".delay"))
        {
            File.WriteAllText(_file + ".waiting", "waiting");
            SpinWait.SpinUntil(() => File.Exists(_file + ".resume"), 4000);
        }
        return new ModContribution
        {
            Arguments = { "--worker" }, Environment = { ["VI_PROBE"] = context.RepositoryId },
            ActiveMods = { Path.GetFileName(_file) }, Notes = { "worker-note" }
        };
    }
}

sealed class HeldUi : SynchronizationContext
{
    private readonly global::System.Collections.Concurrent.ConcurrentQueue<Action> _pending = new();
    internal bool Repeat, Reject;
    private volatile bool _resumed;
    public override void Post(SendOrPostCallback callback, object? state)
    {
        _pending.Enqueue(() => callback(state));
        if (Repeat) _pending.Enqueue(() => callback(state));
        if (Reject) throw new InvalidOperationException("closing dispatcher");
        if (_resumed) Drain();
    }
    internal int Count => _pending.Count;
    internal void Resume()
    {
        _resumed = true;
        Drain();
    }
    internal void Drain()
    {
        while (_pending.TryDequeue(out var work)) work();
    }
}

sealed class SlowDialogs : IPluginDialogService
{
    public readonly ManualResetEventSlim Entered = new();
    public readonly TaskCompletionSource<bool> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive = false)
    {
        Entered.Set();
        return Answer.Task;
    }
    public Task<string?> PickHotkeyAsync(string title, string currentKey, string? defaultKey, string? hint) =>
        throw new NotSupportedException();
    public Task<IPluginQrDialog?> ShowQrDialogAsync(string title, string subtitle, string? initialStatus, CancellationToken cancellation) =>
        throw new NotSupportedException();
}

public sealed class NativeFixture : ILauncherPlugin, IWidgetProvider, ICommandProviderV10, ICommandProvider, IPluginSettingsObserver, ILaunchHandoffObserver
{
    private string _path = "";
    private IPluginHost _host = null!;
    public void Initialize(IPluginHost host)
    {
        _host = host;
        _path = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, host.Manifest.Id);
    }
    private int _owner;
    public void Shutdown()
    {
        File.WriteAllText(_path + ".shutdown.tmp", (_owner == Environment.CurrentManagedThreadId).ToString());
        File.Move(_path + ".shutdown.tmp", _path + ".shutdown", true);
    }
    public void OnSettingsChanged()
    {
        if (_owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("settings thread");
    }
    public void OnGameLaunching(LaunchSessionInfo session) { }
    public void OnGameStarted(LaunchSessionInfo session) { }
    public void OnGameExited(GameExitInfo session) { }
    public async Task<bool> PrepareForGameLaunchAsync(CancellationToken token)
    {
        if (Environment.CurrentManagedThreadId == _owner) return false;
        await Task.Yield();
        return true;
    }
    public bool TryExecuteCommand(string id, string? argument)
    {
        if (_owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("command thread");
        if (id == "legacy") return false;
        File.AppendAllText(_path + ".commands", id + "/" + argument + ",");
        return true;
    }
    public IEnumerable<PluginCommand> GetCommands() =>
        [new() { Id = "legacy", Execute = () => File.AppendAllText(_path + ".commands", "legacy,") }];
    public IEnumerable<WidgetDescriptor> GetWidgets()
    {
        yield return new() { Id = "native", Title = "Native", CreateView = () =>
        {
            _owner = Environment.CurrentManagedThreadId;
            var badges = _host.Services.Get<IRankBadgeService>();
            if (_host.Badges.Create("ai") == null || badges.Create("sponsor", "mint", 9.7) == null ||
                badges.Create("unknown-rank") != null) throw new InvalidOperationException("badge service");
            return new NativeCard(_path);
        } };
        if (_host.Manifest.Id != "probe.native") yield break;
        yield return new()
        {
            Id = "hybrid", Title = "Hybrid", HideHeader = true,
            CreateView = () => new NativeCard(_path + ".hybrid"),
            Render = _ => new UiNode { Text = "fallback" }
        };
    }

    private sealed class NativeCard : IWidgetView
    {
        private readonly string _path;
        private readonly Microsoft.UI.Xaml.Controls.TextBlock _text = new();
        private WidgetViewContext? _context;
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private int _count;
        public Microsoft.UI.Xaml.FrameworkElement Root { get; }

        public NativeCard(string path)
        {
            _path = path;
            File.WriteAllText(path + ".view", Environment.ProcessId.ToString());
            if (path.EndsWith(".timer"))
            {
                async Task BlockDispatcherAsync()
                {
                    await Task.Delay(750);
                    if (Environment.CurrentManagedThreadId != _owner) return;
                    File.WriteAllText(path + ".blocked", "dispatcher");
                    Thread.Sleep(Timeout.Infinite);
                }
                _ = BlockDispatcherAsync();
            }
            if (path.EndsWith(".hang")) Thread.Sleep(Timeout.Infinite);
            if (path.EndsWith(".crash")) Environment.Exit(88);
            var panel = new Microsoft.UI.Xaml.Controls.StackPanel();
            panel.Children.Add(_text);
            var bar = new Microsoft.UI.Xaml.Controls.ProgressBar { Maximum = 4, Value = 1 };
            panel.Children.Add(bar);
            if (path.EndsWith(".dynamic"))
            {
                async Task ChangeAsync()
                {
                    await Task.Delay(350);
                    _text.Text = "changing";
                    bar.Value = 2;
                    _text.Text = "updated:" + _count;
                    bar.Value = 3;
                }
                _ = ChangeAsync();
            }
            foreach (bool enabled in new[] { true, false })
            {
                var button = new Microsoft.UI.Xaml.Controls.Button { Content = "click", IsEnabled = enabled };
                button.Click += (_, _) =>
                {
                    _context!.Command("action", "参数");
                    _context.Command("legacy", null);
                };
                button.Click += (_, _) => File.AppendAllText(path + ".click",
                    _owner == Environment.CurrentManagedThreadId ? "x" : "wrong thread");
                panel.Children.Add(button);
            }
            Root = new Microsoft.UI.Xaml.Controls.Border { Child = panel };
        }

        public bool Update(UiNode body, WidgetViewContext context)
        {
            if (context.Widget.Settings.Get("worker-test", "ok") != "ok") throw new InvalidOperationException("settings");
            _context?.Command("stale", null);
            _context = context;
            _text.Text = (++_count).ToString();
            return true;
        }

        public void Dispose()
        {
            _context?.Command("disposed", null);
            if (_owner == Environment.CurrentManagedThreadId) File.WriteAllText(_path + ".disposed", "ok");
        }
    }
}

public sealed class CanvasFixture : ILauncherPlugin, IOverlaySurfaceProvider
{
    public void Initialize(IPluginHost host) { }
    public void Shutdown() { }
    public Microsoft.UI.Xaml.FrameworkElement CreateOverlay(IOverlayContext context)
    {
        context.SetHitTestVisible(true);
        var panel = new Microsoft.UI.Xaml.Controls.Canvas();
        var input = new Microsoft.UI.Xaml.Controls.TextBox { Width = 160, PlaceholderText = "Overlay test" };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(input, 40);
        Microsoft.UI.Xaml.Controls.Canvas.SetTop(input, 300);
        panel.Children.Add(input);
        return panel;
    }
}

public sealed class OverlayFixture : ILauncherPlugin, IOverlaySurfaceProvider
{
    public void Initialize(IPluginHost host) { }
    public void Shutdown() { }
    public Microsoft.UI.Xaml.FrameworkElement CreateOverlay(IOverlayContext context)
    {
        var button = new Microsoft.UI.Xaml.Controls.Button { Content = "waiting" };
        context.SetHitTestVisible(true);
        context.GeometryChanged += (_, args) =>
        {
            if (args.Width is 601 or 602 && args.Height == 201 && context.AnchorRect.Width == 47)
            {
                File.WriteAllText(Path.Combine(context.DataDirectory, $"fault-{(int)args.Width}"), Environment.ProcessId.ToString());
                if (args.Width == 601) Environment.Exit(88);
                Thread.Sleep(Timeout.Infinite);
            }
            button.Content = $"worker:{(int)args.Width}:{(int)context.AnchorRect.Width}";
            context.SetOverlayVisible(args.Width > 0);
        };
        button.Click += (_, _) =>
        {
            button.Content = "clicked";
            context.SetHitTestVisible(false);
        };
        return button;
    }
}

public sealed class SurfaceFixture : ILauncherPlugin, ISurfaceProvider, IWidgetProvider
{
    private Microsoft.UI.Xaml.Controls.Button? _button;
    private ISurfaceContext? _stage;
    public void Initialize(IPluginHost host) { }
    public void Shutdown() { }
    public IEnumerable<WidgetDescriptor> GetWidgets() =>
        [new() { Id = "private", BuiltInSurfaceOnly = true, Body = new UiNode { Text = "private" } }];
    public Microsoft.UI.Xaml.FrameworkElement CreateSurface(ISurfaceContext context)
    {
        if (context.Settings.Get("canvas-test", "ok") != "ok" || context.StageWidth <= 0 || context.StageHeight <= 0 ||
            context.Widgets.Any(w => w.WidgetId == "private" || w.CreateView != null) ||
            !context.Widgets.Any(w => w.PluginId == "probe.shared" && w.Body?.Text == "public"))
            throw new InvalidOperationException("Surface contribution boundary");
        context.SetShellInteractive(false);
        var account = context.Movables.Single(m => m.Id == "account");
        if (account.Element != null) throw new InvalidOperationException("Leaked host element");
        account.Move!(17, 13);
        account.Move!(double.MaxValue, 0);
        _stage = context;
        var previous = context.Widgets.Single(c => c.PluginId == "probe.shared");
        _button = new Microsoft.UI.Xaml.Controls.Button { Content = "initial" };
        _button.Click += (_, _) =>
        {
            if (!File.Exists(Path.Combine(context.DataDirectory, "shared-command")))
            {
                var current = context.Widgets.Single(c => c.PluginId == "probe.target");
                previous.ExecuteCommandWithArgument!("old", null);
                current.ExecuteCommandWithArgument!("disabled", null);
                current.ExecuteCommand!("unknown");
                current.ExecuteCommandWithArgument!("ping", "wrong");
                current.ExecuteCommandWithArgument!("ping", "ok");
                return;
            }
            File.WriteAllText(Path.Combine(context.DataDirectory, "surface-click"), Environment.ProcessId.ToString());
            Environment.Exit(88);
        };
        return _button;
    }

    public void RefreshWidgets()
    {
        if (_button != null && _stage!.Widgets.Any(c => c.PluginId == "probe.target")) _button.Content = "refreshed";
    }
}

public sealed class TargetFixture : ILauncherPlugin, IWidgetProvider, ICommandProviderV10
{
    private IPluginHost _host = null!;
    public void Initialize(IPluginHost host) => _host = host;
    public void Shutdown() { }
    public IEnumerable<WidgetDescriptor> GetWidgets() => [new()
    {
        Id = "shared", Title = "Shared",
        Body = new UiNode { Children = [
            new() { Kind = "button", Text = "test", Command = "ping", Argument = "ok" },
            new() { Kind = "button", Text = "off", Command = "disabled", Disabled = true }
        ] }
    }];
    public bool TryExecuteCommand(string id, string? argument)
    {
        if (id == "theme-test")
        {
            var data = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!;
            var theme = _host.Services.Get<IThemeService>();
            if (argument == "exit")
                _ = Task.Run(async () =>
                {
                    for (int i = 0; i < 300; i++)
                    {
                        if (File.Exists(Path.Combine(data, "exit-during-extraction"))) Environment.Exit(73);
                        await Task.Delay(20);
                    }
                });
            bool ok = argument is "install" or "revoke" or "global" or "exit"
                ? theme.InstallThemePackAsync(Path.Combine(data, "worker.vitheme")).GetAwaiter().GetResult()?.Id == "worker-theme"
                : theme.UninstallThemePack("worker-theme");
            File.WriteAllText(Path.Combine(data, $"theme-{argument}-{ok}"), Environment.ProcessId.ToString());
            return true;
        }
        File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, "shared-command"),
            id + "/" + argument + ",");
        return true;
    }
}

sealed class CleanupFixture(Action dispose) : IDisposable
{
    public void Dispose() => dispose();
}
