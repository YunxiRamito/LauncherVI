using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using LauncherVI;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;

// Mock child host mode invoked by tests via self-executable
if (args.Length >= 2 && args[0] == "--mock-host")
{
    string mode = args[1];
    string pipeName = args.Length >= 3 ? args[2] : "";
    if (mode == "stall")
    {
        Thread.Sleep(20_000);
        return 0;
    }
    if (mode == "crash")
    {
        return 42;
    }
    if (mode is "deliver" or "visible-hang" or "no-visible" or "ai-preview")
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
        client.Connect(5000);
        using var reader = new StreamReader(client, new UTF8Encoding(false));
        string? line = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(line)) return 2;
        if (mode == "ai-preview")
        {
            using var payload = System.Text.Json.JsonDocument.Parse(line);
            var root = payload.RootElement;
            if (!root.GetProperty("TwoLinePreview").GetBoolean() ||
                !root.GetProperty("PlainText").GetBoolean() ||
                root.GetProperty("Detail").GetString() != "summary") return 4;
        }
        if (mode == "no-visible")
        {
            Thread.Sleep(20_000);
            return 3;
        }
        Console.WriteLine("visible");
        Console.Out.Flush();
        Thread.Sleep(mode == "deliver" ? 80 : 20_000);
        return 0;
    }
    return 1;
}

static void Assert(bool cond, string msg)
{
    if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
}

static Process MakeSelfHost(string mode)
{
    string exe = Environment.ProcessPath!;
    var p = new Process
    {
        StartInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        }
    };
    if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        p.StartInfo.ArgumentList.Add(typeof(LauncherInfoWindowClient).Assembly.Location);
    p.StartInfo.ArgumentList.Add("--mock-host");
    p.StartInfo.ArgumentList.Add(mode);
    return p;
}

static bool HostGone(int pid)
{
    try { using var process = Process.GetProcessById(pid); return process.HasExited; }
    catch (ArgumentException) { return true; }
}

static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
{
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        if (predicate()) return true;
        await Task.Delay(20);
    }
    return predicate();
}

static LauncherInfoWindowClient NewClient(Func<Process> factory, int connectTimeoutMs = 8000, int dismissGraceMs = 250)
{
    LauncherRuntime.Settings.Notifications.Enabled = true;
    LauncherRuntime.Settings.Notifications.Quiet = false;
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = false;
    LauncherRuntime.Settings.Notifications.Volume = 0;
    LauncherRuntime.Settings.Notifications.DisabledIds.Clear();
    FullscreenApp.IsActive = false;

    var client = new LauncherInfoWindowClient
    {
        HostFactory = factory,
        ConnectTimeoutMs = connectTimeoutMs,
        DismissGraceMs = dismissGraceMs,
    };
    client.Attach(new DispatcherQueue(), new LauncherText(),
        () => new NoticeAppearance("Dark", "Mica", "Windows11", "#FF5C9D", true), () => 1);
    return client;
}

{
    int calls = 0;
    using var client = NewClient(() => { calls++; return MakeSelfHost("ai-preview"); });
    var settings = LauncherRuntime.Settings.Notifications;
    void Reply() => client.Enqueue(LauncherInfoWindowClient.AiReplyId, "AI", "summary");
    settings.DisabledIds.Add(LauncherInfoWindowClient.AiReplyId);
    Reply();
    settings.DisabledIds.Clear();
    settings.Quiet = true;
    Reply();
    settings.Quiet = false;
    Assert(calls == 0 && client.QueuedNoticeCount == 0, "Muted AI replies reached the host");
    settings.AvoidFullscreen = FullscreenApp.IsActive = true;
    Reply();
    client.Enqueue("ports.done", "Other", "keep");
    Assert(client.QueuedNoticeCount == 2, "AI notice did not defer");
    client.ClearAiReply();
    Assert(client.QueuedNoticeCount == 1, "Reopening AI did not clear only its preview");
    Reply();
    client.ResetAccount();
    Assert(client.QueuedNoticeCount == 1 && calls == 0, "Account change retained private AI preview");
    settings.DisabledIds.Add("ports.done");
    FullscreenApp.IsActive = false;
    Reply();
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Missing two-line plain AI summary");
    client.ClearAiReply();
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 1800), "Visible AI notice not dismissed");
    Console.WriteLine("PASS AI preview: opt-out, quiet, deferral, account reset, two-line payload and reopen");
    if (args.Contains("--ai-only")) return 0;
}

{
    int calls = 0, receipts = 0;
    using var client = NewClient(() => MakeSelfHost(++calls == 1 ? "crash" : "deliver"));
    var settings = LauncherRuntime.Settings.Notifications;
    void Notify(string version, int value) => client.Enqueue("ports.available", "Updates", version,
        () => Interlocked.Add(ref receipts, value));
    settings.Quiet = true;
    Notify("muted", 100);
    settings.Quiet = false;
    Notify("failed", 100);
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 5000) && calls == 1 && receipts == 0, "False delivery on mute or crash");
    settings.AvoidFullscreen = FullscreenApp.IsActive = true;
    Notify("old", 100);
    Notify("latest", 1);
    Assert(receipts == 0 && client.QueuedNoticeCount == 1, "Deferral must not count as delivery");
    FullscreenApp.IsActive = false;
    client.Pump();
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 5000) && calls == 2 && receipts == 1,
        "Only the latest visible repository summary should be acknowledged");
    Console.WriteLine("PASS: repository notice muted, crashed, deferred, replaced and confirmed visible");
}

{
    int calls = 0, receipts = 0;
    using var client = NewClient(() => MakeSelfHost(++calls == 1 ? "stall" : "visible-hang"));
    const string id = "ports.available";
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = true;
    client.Enqueue(id, "Updates", "old", () => Interlocked.Add(ref receipts, 100));
    FullscreenApp.IsActive = true;
    client.Enqueue(id, "Updates", "new", () => Interlocked.Add(ref receipts, 100));
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 1800) && client.QueuedNoticeCount == 1,
        "Superseded host must not requeue its old snapshot on fullscreen");
    Assert(client.ClearPendingSnapshot(id) && !client.ClearPendingSnapshot(id), "Clear resolved update once");
    FullscreenApp.IsActive = false;
    client.Enqueue(id, "Updates", "current", () => Interlocked.Increment(ref receipts));
    Assert(await WaitUntilAsync(() => receipts == 1, 5000), "Latest notice did not appear");
    FullscreenApp.IsActive = true;
    client.Pump();
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 1800) && client.QueuedNoticeCount == 0 && calls == 2,
        "A confirmed repository notice must not replay after fullscreen");
    Console.WriteLine("PASS: stale, resolved and already-visible repository reminders do not replay");
}

// 1. Synchronous failure and reentrant callbacks must not recurse into another host launch.
{
    int calls = 0;
    using var client = NewClient(() =>
    {
        if (++calls < 100)
            LauncherInfoWindowClient.Current!.Enqueue("ports.done", $"next {calls}", "");
        throw new IOException("fixture startup failure");
    });
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = true;
    FullscreenApp.IsActive = true;
    int deferred = 0, delivered = 0;
    client.Mention("a", "sender", "queued", true, held =>
    {
        if (held) deferred++; else delivered++;
        client.ResetAccount();
        client.Pump();
    });
    Assert(deferred == 1 && delivered == 0 && client.QueuedNoticeCount == 0, "reset sent a false receipt");
    FullscreenApp.IsActive = false;
    client.Enqueue("ports.done", "first", "");
    Assert(calls == 100 && !client.HasActiveNotice && client.QueuedNoticeCount == 0, "pump stalled on a synchronous failure");
    Console.WriteLine("PASS 1: Reentrant reset and 100 synchronous launch failures");
}

// 2. Single-item Dismiss during pipe-connect wait cancels immediately (<1800ms, not 8000ms) & delivers next item
{
    int hostCalls = 0;
    using var client = NewClient(() =>
    {
        int n = Interlocked.Increment(ref hostCalls);
        return MakeSelfHost(n == 1 ? "stall" : "deliver");
    }, connectTimeoutMs: 8000, dismissGraceMs: 250);

    client.Enqueue("ports.available", "First stalling", "detail1");
    Assert(await WaitUntilAsync(() => client.ActiveNoticePid is not null, 2000), "first host did not start");
    int firstPid = client.ActiveNoticePid!.Value;

    client.Enqueue("launcher.check", "Second deliverable", "detail2");
    var sw = Stopwatch.StartNew();
    LauncherRuntime.Settings.Notifications.DisabledIds.Add("ports.available");
    client.Dispatch(() => client.Pump());

    Assert(await WaitUntilAsync(() => hostCalls >= 2, 1800), $"dismiss did not unblock within 1.8s (elapsed={sw.ElapsedMilliseconds}ms)");
    long unblockMs = sw.ElapsedMilliseconds;
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice && client.QueuedNoticeCount == 0, 3000), "second notice did not finish");
    bool firstGone = await WaitUntilAsync(() => HostGone(firstPid), 1500);
    Assert(firstGone, "first stalled host process leaked");
    Assert(hostCalls == 2, $"expected 2 host runs, got {hostCalls}");
    Console.WriteLine($"PASS 2: Single-item Dismiss unblocked in {unblockMs}ms and delivered subsequent item");
}

// 3. Child abnormal exit before pipe connect aborts WaitForConnectionAsync immediately (<1800ms) & delivers next item
{
    int hostCalls = 0;
    using var client = NewClient(() =>
    {
        int n = Interlocked.Increment(ref hostCalls);
        return MakeSelfHost(n == 1 ? "crash" : "deliver");
    }, connectTimeoutMs: 8000, dismissGraceMs: 250);

    var sw = Stopwatch.StartNew();
    client.Enqueue("ports.available", "Crashing notice", "boom");
    client.Enqueue("launcher.check", "Subsequent notice", "ok");
    Assert(await WaitUntilAsync(() => hostCalls >= 2, 1800), $"crash recovery took too long ({sw.ElapsedMilliseconds}ms)");
    long recoverMs = sw.ElapsedMilliseconds;
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice && client.QueuedNoticeCount == 0, 3000), "subsequent notice after crash did not finish");
    Console.WriteLine($"PASS 3: Abnormal child exit recovered in {recoverMs}ms and delivered subsequent item");
}

// 4–6 are intentional cancellation paths. No warning about a broken helper should be emitted.
using var log = new StringWriter();
using var listener = new TextWriterTraceListener(log);
Trace.Listeners.Add(listener);
// 4. ResetAccount cancels active account notice during connect wait & delivers subsequent non-account notice
{
    int hostCalls = 0;
    using var client = NewClient(() =>
    {
        int n = Interlocked.Increment(ref hostCalls);
        return MakeSelfHost(n == 1 ? "stall" : "deliver");
    }, connectTimeoutMs: 8000, dismissGraceMs: 250);

    int receipts = 0;
    client.Mention("active", "a", "detail", true, _ => Interlocked.Increment(ref receipts));
    Assert(await WaitUntilAsync(() => client.ActiveNoticePid is not null, 2000), "account host did not start");
    client.Enqueue("account.center", "Queued account notice", "should be dropped");
    client.Mention("queued", "b", "detail", true, _ => Interlocked.Increment(ref receipts));
    client.Enqueue("ports.done", "Non-account notice", "must deliver");

    var sw = Stopwatch.StartNew();
    client.ResetAccount();
    Assert(await WaitUntilAsync(() => hostCalls == 2, 1800), $"ResetAccount did not unblock within 1.8s ({sw.ElapsedMilliseconds}ms)");
    long switchMs = sw.ElapsedMilliseconds;
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice && client.QueuedNoticeCount == 0, 3000), "non-account notice after ResetAccount did not finish");
    Assert(hostCalls == 2, $"queued account.center should have been removed; hostCalls={hostCalls}");
    Assert(receipts == 0, "reset produced a false positive delivery");
    Console.WriteLine($"PASS 4: ResetAccount unblocked in {switchMs}ms, dropped queued account item, delivered non-account item");
}

// 5. Dismiss after visible respects bounded grace and releases _active
{
    using var client = NewClient(() => MakeSelfHost("visible-hang"), connectTimeoutMs: 8000, dismissGraceMs: 250);
    var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Mention("visible", "a", "detail", true, held => { if (!held) visible.TrySetResult(); });
    Assert(await WaitUntilAsync(() => client.ActiveNoticePid is not null, 2000), "visible-hang host did not start");
    await visible.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var sw = Stopwatch.StartNew();
    LauncherRuntime.Settings.Notifications.Enabled = false;
    client.Dispatch(() => client.Pump());
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 1800), $"visible dismiss exceeded bounded grace ({sw.ElapsedMilliseconds}ms)");
    Assert(sw.ElapsedMilliseconds >= 180, "visible host did not receive time to close");
    Console.WriteLine($"PASS 5: Visible notice dismissed within bounded grace ({sw.ElapsedMilliseconds}ms)");
}

// 6. Shutdown (Dispose) cancels waiting connect immediately & cleans up child process
{
    var client = NewClient(() => MakeSelfHost("stall"), connectTimeoutMs: 8000, dismissGraceMs: 250);
    client.Enqueue("ports.available", "Shutdown notice", "detail");
    Assert(await WaitUntilAsync(() => client.ActiveNoticePid is not null, 2000), "shutdown host did not start");
    int pid = client.ActiveNoticePid!.Value;

    var sw = Stopwatch.StartNew();
    client.Dispose();
    Assert(await WaitUntilAsync(() => HostGone(pid), 1500), "shutdown did not kill InfoHost");
    client.Dispose();
    Console.WriteLine($"PASS 6: Shutdown cancelled and cleaned up host in {sw.ElapsedMilliseconds}ms");
}

Trace.Listeners.Remove(listener);
Assert(!log.ToString().Contains("InfoHost:"), "intentional cancellation logged as a failure");

// 7. A child that connects but never acknowledges visibility cannot block subsequent delivery.
{
    int calls = 0, delivered = 0;
    using var client = NewClient(() => MakeSelfHost(++calls == 1 ? "no-visible" : "deliver"), connectTimeoutMs: 1400);
    client.Mention("unconfirmed", "a", "detail", true, _ => Interlocked.Increment(ref delivered));
    client.Mention("confirmed", "b", "detail", true, held => { if (!held) Interlocked.Increment(ref delivered); });
    Assert(await WaitUntilAsync(() => calls == 2 && !client.HasActiveNotice, 5000), "visibility timeout blocked queue");
    Assert(delivered == 1, "only a visible notice may produce a delivery");
    Console.WriteLine("PASS 7: Timed out handshake did not report success");
}

// 8. Fullscreen deferral can reuse the same item. The previous run must not release its replacement.
{
    int calls = 0, deferred = 0, delivered = 0;
    using var client = NewClient(() => MakeSelfHost(++calls == 1 ? "stall" : "visible-hang"));
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = true;
    client.Mention("again", "a", "detail", true, held =>
    {
        if (held) Interlocked.Increment(ref deferred); else Interlocked.Increment(ref delivered);
    });
    FullscreenApp.IsActive = true;
    client.Dispatch(client.Pump);
    FullscreenApp.IsActive = false;
    client.Dispatch(client.Pump);
    Assert(await WaitUntilAsync(() => delivered == 1, 5000), "resumed notice did not become visible");
    Assert(calls == 2 && deferred == 1 && client.HasActiveNotice, "old run released or duplicated the resumed notice");
    client.ResetAccount();
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 1800), "resumed notice did not dismiss");
    Console.WriteLine("PASS 8: Fullscreen replay preserved the new run and delivered once");
}

Console.WriteLine("NoticeDismissChecks: ALL PASSED");
return 0;
