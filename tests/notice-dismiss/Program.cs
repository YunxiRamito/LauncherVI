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
    if (mode is "paired" or "paired-early" or "paired-hold" or "scout-only")
    {
        bool paired = mode != "scout-only";
        if (pipeName != (paired ? "--cloud-save-backup" : "--star-scout-report") ||
            args.Contains("--result-only") == paired) return 10;
        bool uploaded = false, switched = false;
        while (Console.ReadLine() is { } line)
        {
            using var frame = System.Text.Json.JsonDocument.Parse(line);
            var root = frame.RootElement;
            string? title = root.GetProperty("title").GetString();
            bool done = root.GetProperty("done").GetBoolean();
            bool transition = root.TryGetProperty("switchToScout", out var flag) && flag.GetBoolean();
            if (title == "savesCloudTitle")
            {
                if (!paired || switched || done || transition || root.TryGetProperty("sound", out _)) return 11;
                if (!uploaded && root.GetProperty("percent").GetInt32() != 58) return 12;
                if (!uploaded) Console.WriteLine("cloud");
                uploaded = true;
                continue;
            }
            string? sound = root.GetProperty("sound").GetString();
            if (done)
            {
                if (switched != paired || transition || title != "noticeScoutSent" || !root.GetProperty("ok").GetBoolean()
                    || sound != (mode == "paired-early" ? "none" : "scout")) return 13;
                if (mode == "paired-hold")
                {
                    Console.WriteLine("result");
                    if (Console.ReadLine() != "dismiss") return 16;
                }
                return 0;
            }
            if (!uploaded || switched || !transition || title != "noticeScoutTitle" || sound != "none" ||
                (mode == "paired" && root.GetProperty("percent").GetInt32() != 85)) return 14;
            switched = true;
            Console.WriteLine("scout");
        }
        return 15;
    }
    if (mode is "backup-ok" or "backup-failed" or "pack-failed")
    {
        bool resultOnly = mode == "pack-failed";
        if (pipeName != "--cloud-save-backup" || !args.Contains("--title=savesCloudTitle") ||
            !args.Contains("--accent=#F4CB7D") || !args.Contains("--reduce-motion") ||
            args.Contains("--result-only") != resultOnly ||
            (!resultOnly && !args.Contains("--detail=Uploading: 0.00/1.00 MB"))) return 5;
        int frames = 0;
        while (Console.ReadLine() is { } line)
        {
            using var frame = System.Text.Json.JsonDocument.Parse(line);
            var root = frame.RootElement;
            if (root.GetProperty("title").GetString() != "savesCloudTitle" || root.TryGetProperty("sound", out _)) return 6;
            if (root.GetProperty("done").GetBoolean())
            {
                bool success = mode == "backup-ok";
                return frames == (resultOnly ? 0 : 2) && root.GetProperty("ok").GetBoolean() == success &&
                    root.GetProperty("text").GetString() == (success ? "Backed up 1/1" : "savesCloudUploadFailed") ? 0 : 7;
            }
            if (root.GetProperty("percent").GetInt32() != (frames == 0 ? 58 : 100) ||
                root.GetProperty("text").GetString() != (frames == 0 ? "Uploading: 0.58/1.00 MB" : "Uploading: 1.00/1.00 MB")) return 8;
            Console.WriteLine(++frames);
        }
        return 9;
    }
    if (mode == "stall")
    {
        Thread.Sleep(20_000);
        return 0;
    }
    if (mode == "crash")
    {
        return 42;
    }
    if (mode is "deliver" or "visible-hang" or "no-visible" or "ai-preview" or "tracked-hold")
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
        if (mode == "tracked-hold") return Console.ReadLine() == "dismiss" ? 0 : 17;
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
            RedirectStandardInput = mode == "tracked-hold",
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
    LauncherRuntime.Settings.Notifications.ScoutSound = false;
    LauncherRuntime.Settings.Notifications.Volume = 0;
    LauncherRuntime.Settings.Notifications.DisabledIds.Clear();
    FullscreenApp.IsActive = false;

    var client = new LauncherInfoWindowClient(() => LauncherRuntime.Settings.Notifications)
    {
        HostFactory = factory,
        ConnectTimeoutMs = connectTimeoutMs,
        DismissGraceMs = dismissGraceMs,
    };
    client.Attach(new DispatcherQueue(), new LauncherText(),
        () => new NoticeAppearance("Dark", "Mica", "Windows11", "#FF5C9D", true), () => 1);
    return client;
}

static Process BackupHost(string mode, TaskCompletionSource<int> exited)
{
    var child = MakeSelfHost(mode);
    child.EnableRaisingEvents = true;
    child.Exited += (_, _) => exited.TrySetResult(child.ExitCode);
    return child;
}

// The real WinUI dispatcher serializes both posted callbacks and their continuations.
{
    var dispatcher = new DispatcherQueue();
    async Task<bool> CheckContinuationAsync()
    {
        await Task.Yield();
        return dispatcher.HasThreadAccess;
    }
    Task<bool>? check = null;
    dispatcher.TryEnqueue(() => check = CheckContinuationAsync());
    Assert(await check!.WaitAsync(TimeSpan.FromSeconds(5)), "Continuation escaped the notice dispatcher");
}

foreach (string timing in new[] { "normal", "early", "late", "fullscreen" })
{
    bool early = timing is "early" or "fullscreen";
    bool late = timing == "late";
    int calls = 0;
    Process? mock = null;
    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = NewClient(() => { calls++; return mock = BackupHost(early ? "paired-early" : "paired", exited); });
    LauncherRuntime.Settings.Notifications.Volume = 80;
    LauncherRuntime.Settings.Notifications.ScoutSound = !early;
    if (timing == "fullscreen") LauncherRuntime.Settings.Notifications.AvoidFullscreen = FullscreenApp.IsActive = true;
    using var scout = new StarScoutReportHost(client) { WaitForBackup = true };
    void UpdateScout(int percent)
    {
        if (percent == 100) scout.Complete(true, "");
        else scout.SendProgress(percent, "");
    }
    if (!late) UpdateScout(15);
    Assert(calls == 0 && client.QueuedNoticeCount == 0, "Scout overtook the backup decision");
    var (report, finish) = client.BeginCloudBackup(scout, out var closed);
    report(580_000, 1_000_000);
    if (timing == "fullscreen")
    {
        UpdateScout(100);
        finish(true);
        client.ReleaseScout(scout);
        Assert(calls == 0 && !closed.IsCompleted && !scout.Closed.IsCompleted, "Fullscreen did not defer paired notices");
        FullscreenApp.IsActive = false;
        client.Dispatch(client.Pump);
    }
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Paired upload did not start");
    Assert(await mock!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "cloud", "Cloud was not first");
    if (timing != "fullscreen")
    {
        if (!late) UpdateScout(early ? 100 : 85);
        finish(true);
        client.ReleaseScout(scout);
        if (late)
        {
            await Task.Delay(60);
            UpdateScout(85);
        }
    }
    if (!early)
    {
        Assert(await mock.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "scout", "No in-place transition");
        UpdateScout(100);
    }
    Assert(await exited.Task.WaitAsync(TimeSpan.FromSeconds(8)) == 0, "Invalid cloud-to-scout frame order or audio");
    await Task.WhenAll(closed, scout.Closed).WaitAsync(TimeSpan.FromSeconds(3));
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 5000) && calls == 1 && client.QueuedNoticeCount == 0,
        $"Scout replayed after the handoff ({timing})");
}
foreach (bool failed in new[] { false, true })
{
    int calls = 0;
    var backupExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var scoutExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = NewClient(() => ++calls == 1 && failed
        ? BackupHost("pack-failed", backupExit) : BackupHost("scout-only", scoutExit));
    LauncherRuntime.Settings.Notifications.Volume = 80;
    LauncherRuntime.Settings.Notifications.ScoutSound = true;
    using var scout = new StarScoutReportHost(client) { WaitForBackup = true };
    scout.Complete(true, "");
    Assert(calls == 0 && !scout.Closed.IsCompleted, "A completed scout overtook the backup decision");
    Task closed = Task.CompletedTask;
    if (failed) client.BeginCloudBackup(scout, out closed).Finish(false);
    client.ReleaseScout(scout);
    if (failed) Assert(await backupExit.Task.WaitAsync(TimeSpan.FromSeconds(8)) == 0, "Scout hid the failure result");
    Assert(await scoutExit.Task.WaitAsync(TimeSpan.FromSeconds(8)) == 0 && calls == (failed ? 2 : 1),
        "Failed or unchanged save stranded the scout result");
    await Task.WhenAll(closed, scout.Closed).WaitAsync(TimeSpan.FromSeconds(3));
}
Console.WriteLine("PASS cloud-to-scout: progress, early completion, late start, fullscreen, sound preference, failed and unchanged backup");

foreach (string scenario in new[] { "success", "failure", "canceled-scout", "disabled-progress", "disabled-result" })
{
    bool success = scenario != "failure";
    int calls = 0;
    Process? mock = null;
    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = NewClient(() => { calls++; return mock = BackupHost(success ? "backup-ok" : "backup-failed", exited); });
    LauncherRuntime.Settings.Notifications.Volume = 100;
    LauncherRuntime.Settings.Notifications.ScoutSound = true;
    using StarScoutReportHost? scout = scenario is "success" or "failure" ? null : new(client) { WaitForBackup = true };
    if (scenario == "disabled-progress") LauncherRuntime.Settings.Notifications.DisabledIds.Add("scout.progress");
    if (scenario == "disabled-result") LauncherRuntime.Settings.Notifications.DisabledIds.Add("scout.success");
    var (report, finish) = client.BeginCloudBackup(scout, out var closed);
    report(580_000, 1_000_000);
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible && client.ActiveNoticePid != null, 5000), "Cloud backup did not start InfoHost");
    Assert(await mock!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "1", "Missing upload progress");
    report(1_000_000, 1_000_000);
    Assert(await mock.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "2", "Missing final byte count");
    if (scenario == "canceled-scout") scout!.Dispose();
    if (scenario == "disabled-result") scout!.Complete(true, "");
    if (scenario == "disabled-progress") scout!.SendProgress(85, "");
    finish(success);
    finish(!success);
    if (scout != null) client.ReleaseScout(scout);
    Assert(await exited.Task.WaitAsync(TimeSpan.FromSeconds(8)) == 0 && calls == 1, "Backup did not show the confirmed result exactly once");
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 5000) && calls == 1, "Canceled or disabled scout replayed");
    scout?.Dispose();
    await Task.WhenAll(closed, scout?.Closed ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(3));
}
{
    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = NewClient(() => BackupHost("pack-failed", exited));
    client.BeginCloudBackup().Finish(false);
    Assert(await exited.Task.WaitAsync(TimeSpan.FromSeconds(8)) == 0, "Packing failure must show only the failure result");
}
{
    int calls = 0;
    using var client = NewClient(() => { calls++; return MakeSelfHost("stall"); });
    var settings = LauncherRuntime.Settings.Notifications;
    settings.Quiet = true;
    client.BeginCloudBackup(null, out var muted).Finish(true);
    await muted.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(calls == 0, "Muted backup started InfoHost");
    settings.Quiet = false;
    var cancel = client.BeginCloudBackup(null, out var cancelled);
    cancel.Report(0, 100);
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Cancelled upload did not start");
    int pid = client.ActiveNoticePid!.Value;
    cancel.Finish(null);
    await cancelled.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(HostGone(pid), "Cloud close was reported before the canceled host exited");
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 3000), "Cancelled backup kept InfoHost open");
    var late = client.BeginCloudBackup(null, out var signedOut);
    client.ResetAccount();
    late.Finish(true);
    await signedOut.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice, 3000) && calls == 2, "Backup outlived login");
    Console.WriteLine("PASS cloud backup: started, confirmed, failed, cancelled, muted and signed out");
}

// The same InfoHost may finish drawing the result well after both producers finish.
{
    int calls = 0;
    Process? paired = null;
    using var client = NewClient(() => ++calls == 1 ? paired = MakeSelfHost("paired-hold") : MakeSelfHost("stall"));
    LauncherRuntime.Settings.Notifications.ScoutSound = true;
    using var scout = new StarScoutReportHost(client) { WaitForBackup = true };
    var backup = client.BeginCloudBackup(scout, out var cloudClosed);
    Task scoutClosed = scout.Closed;
    backup.Report(58, 100);
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Missing paired host");
    Assert(await paired!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "cloud", "Missing cloud frame");
    int pid = paired.Id;
    scout.Complete(true, "");
    backup.Finish(true);
    client.ReleaseScout(scout);
    Assert(await paired.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "scout" &&
           await paired.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "result", "Missing paired result");
    client.Enqueue("ports.done", "Unrelated", "");
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    try { await scoutClosed.WaitAsync(cancel.Token); throw new Exception("Unexpected completed scout"); }
    catch (OperationCanceledException) { }
    Assert(!cloudClosed.IsCompleted && !scoutClosed.IsCompleted, "A result frame or canceled waiter closed the shared host");
    await paired.StandardInput.WriteLineAsync("dismiss");
    await Task.WhenAll(cloudClosed, scoutClosed).WaitAsync(TimeSpan.FromSeconds(3));
    Assert(HostGone(pid) && await WaitUntilAsync(() => calls == 2 && client.HasActiveNotice, 2000),
        "A pending unrelated notice delayed the pair or the host was still alive");
}
{
    using var client = NewClient(() => throw new IOException("Simulated host startup failure"));
    using var scout = new StarScoutReportHost(client);
    scout.Complete(false, "");
    client.BeginCloudBackup(null, out var failed).Finish(false);
    await Task.WhenAll(failed, scout.Closed, client.EnqueueTrackedAsync("scout.capture", "Capture", "Failed"))
        .WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!client.HasActiveNotice, "Startup failure retained a host");
    using var skipped = new StarScoutReportHost(client) { WaitForBackup = true };
    skipped.Dispose();
    await skipped.Closed.WaitAsync(TimeSpan.FromSeconds(2));
    client.ReleaseScout(skipped);
    Assert(!client.HasActiveNotice, "An ineligible scout reached the queue");
}
{
    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = NewClient(() => BackupHost("scout-only", exited));
    var settings = LauncherRuntime.Settings.Notifications;
    settings.ScoutSound = true;
    settings.DisabledIds.Add("scout.progress");
    using var scout = new StarScoutReportHost(client);
    scout.SendProgress(20, "");
    Assert(!scout.Closed.IsCompleted && !client.HasActiveNotice,
        "A hidden progress frame closed the run before its enabled result");
    scout.Complete(true, "");
    await scout.Closed.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(await exited.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 0, "Standalone result was not shown");
}
{
    using var client = NewClient(() => MakeSelfHost("stall"));
    using var scout = new StarScoutReportHost(client);
    scout.SendProgress(50, "");
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Standalone scout did not appear");
    int pid = client.ActiveNoticePid!.Value;
    scout.Dispose();
    await scout.Closed.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(HostGone(pid) && !client.HasActiveNotice, "Canceling a visible scout left its host running");
}
{
    using var client = NewClient(() => throw new Exception("A blocked host must not run"));
    var settings = LauncherRuntime.Settings.Notifications;
    settings.AvoidFullscreen = FullscreenApp.IsActive = true;
    using var first = new StarScoutReportHost(client);
    using var second = new StarScoutReportHost(client);
    first.Complete(true, "");
    second.Complete(false, "");
    await first.Closed.WaitAsync(TimeSpan.FromSeconds(2));
    client.BeginCloudBackup(null, out var replaced).Finish(true);
    var pending = client.BeginCloudBackup(null, out var queued);
    await replaced.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!queued.IsCompleted && !second.Closed.IsCompleted && client.QueuedNoticeCount == 2, "Replacement settled a newer notice");
    settings.DisabledIds.Add("scout.failure");
    client.Dispatch(client.Pump);
    await second.Closed.WaitAsync(TimeSpan.FromSeconds(2));
    for (int i = 0; i < 128; i++) client.Enqueue("ports." + i, "Other", "");
    await queued.WaitAsync(TimeSpan.FromSeconds(2));
    pending.Finish(true);
    Assert(client.QueuedNoticeCount == 128, "Evicted backup was requeued");
}
{
    using var client = NewClient(() => MakeSelfHost("stall"));
    var backup = client.BeginCloudBackup(null, out var closed);
    backup.Report(1, 10);
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Missing deferral fixture");
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = FullscreenApp.IsActive = true;
    client.Dispatch(client.Pump);
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice && client.QueuedNoticeCount == 1, 4000) && !closed.IsCompleted,
        "The first process exiting must not close a requeued backup");
    backup.Finish(null);
    await closed.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(client.QueuedNoticeCount == 0, "Canceled deferred backup remained queued");
}
{
    using var client = NewClient(() => MakeSelfHost("stall"));
    using var scout = new StarScoutReportHost(client) { WaitForBackup = true };
    Task waiting = scout.Closed;
    client.BeginCloudBackup(scout, out var unopened);
    client.Dispose();
    client.BeginCloudBackup(null, out var afterShutdown).Finish(false);
    await Task.WhenAll(unopened, waiting, afterShutdown).WaitAsync(TimeSpan.FromSeconds(2));
}
{
    using var client = NewClient(() => throw new Exception("Rejected dispatch reached a host"));
    client.Attach(new DispatcherQueue { Accepting = false }, new LauncherText(),
        () => new NoticeAppearance("Dark", "Mica", "Windows11", "#FF5C9D", true), () => 1);
    using var scout = new StarScoutReportHost(client);
    scout.Complete(true, "");
    client.BeginCloudBackup(scout, out var closed).Finish(true);
    await Task.WhenAll(closed, scout.Closed, client.EnqueueTrackedAsync("scout.capture", "Capture", "Rejected"))
        .WaitAsync(TimeSpan.FromSeconds(2));
}
Console.WriteLine("PASS scoped notice close receipts: shared process, cancellation, drop, requeue and shutdown");
{
    int calls = 0;
    Process? held = null;
    using var client = NewClient(() => ++calls == 1 ? held = MakeSelfHost("tracked-hold") : MakeSelfHost("stall"));
    var first = client.EnqueueTrackedAsync("scout.capture", "Capture", "Ready");
    var duplicate = client.EnqueueTrackedAsync("scout.capture", "Capture", "Ready");
    client.Enqueue("ports.done", "Unrelated", "");
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Capture notice was not shown");
    int pid = held!.Id;
    Assert(!first.IsCompleted && !duplicate.IsCompleted && client.QueuedNoticeCount == 1,
        "A visible duplicate did not share the active notice");
    await held.StandardInput.WriteLineAsync("dismiss");
    await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(3));
    Assert(HostGone(pid) && await WaitUntilAsync(() => calls == 2 && client.HasActiveNotice, 2000),
        "Capture wait ended before host exit or included the unrelated notice");
}
{
    int calls = 0;
    using var client = NewClient(() => MakeSelfHost(++calls == 1 ? "visible-hang" : "deliver"));
    var tracked = client.EnqueueTrackedAsync("scout.capture", "Capture", "Ready");
    Assert(await WaitUntilAsync(() => client.ActiveNoticeVisible, 5000), "Missing capture deferral fixture");
    LauncherRuntime.Settings.Notifications.AvoidFullscreen = FullscreenApp.IsActive = true;
    client.Dispatch(client.Pump);
    var merged = client.EnqueueTrackedAsync("scout.capture", "Capture", "Ready");
    client.Enqueue("scout.capture", "Capture", "Ready");
    Assert(await WaitUntilAsync(() => !client.HasActiveNotice && client.QueuedNoticeCount == 1, 4000) &&
           !tracked.IsCompleted && !merged.IsCompleted, "Full-screen replay lost a capture waiter");
    FullscreenApp.IsActive = false;
    client.Dispatch(client.Pump);
    await Task.WhenAll(tracked, merged).WaitAsync(TimeSpan.FromSeconds(5));
    Assert(calls == 2 && !client.HasActiveNotice, "A queued duplicate ran twice or did not resume");
}
{
    using var client = NewClient(() => throw new Exception("A blocked capture must not run"));
    var settings = LauncherRuntime.Settings.Notifications;
    settings.AvoidFullscreen = FullscreenApp.IsActive = true;
    var obsolete = client.EnqueueTrackedAsync("scout.capture", "Capture", "Old");
    var latest = client.EnqueueTrackedAsync("scout.capture", "Capture", "New");
    await obsolete.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!latest.IsCompleted && client.QueuedNoticeCount == 1, "Replacement closed the latest capture");
    settings.DisabledIds.Add("scout.capture");
    client.Dispatch(client.Pump);
    await Task.WhenAll(latest, client.EnqueueTrackedAsync("scout.capture", "Capture", "Muted"),
        client.EnqueueTrackedAsync("ports.done", "", "")).WaitAsync(TimeSpan.FromSeconds(2));
    Assert(client.QueuedNoticeCount == 0, "Disabled or invalid capture remained queued");
    settings.DisabledIds.Clear();
    client.Enqueue("ports.available", "Updates", "New", () => throw new Exception("Snapshot never appeared"));
    var snapshot = client.EnqueueTrackedAsync("ports.available", "Updates", "New");
    Assert(!snapshot.IsCompleted && client.ClearPendingSnapshot("ports.available"),
        "Tracking a queued duplicate displaced the snapshot acknowledgement");
    await snapshot.WaitAsync(TimeSpan.FromSeconds(2));
    var pending = client.EnqueueTrackedAsync("scout.capture", "Capture", "Pending");
    client.Dispose();
    await Task.WhenAll(pending, client.EnqueueTrackedAsync("scout.capture", "Capture", "Closed"))
        .WaitAsync(TimeSpan.FromSeconds(2));
}
Console.WriteLine("PASS tracked notices: duplicates, unrelated queue, full-screen replay, replacement, mute and shutdown");
if (args.Contains("--cloud-only")) return 0;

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

{
    using var first = NewClient(() => throw new IOException());
    using var second = NewClient(() => throw new IOException());
    int delivered = 0;
    first.Dispose();
    first.Dispatch(() => delivered += 10);
    second.Dispatch(() => delivered++);
    Assert(delivered == 1, "Only the live window receives callbacks");
    Console.WriteLine("PASS: separate notification client lifetimes");
}

// 1. Synchronous failure and reentrant callbacks must not recurse into another host launch.
{
    int calls = 0;
    LauncherInfoWindowClient? owner = null;
    using var client = owner = NewClient(() =>
    {
        if (++calls < 100)
            owner!.Enqueue("ports.done", $"next {calls}", "");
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
