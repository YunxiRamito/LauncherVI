using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;

namespace LauncherVI;

internal sealed record NoticeAppearance(string Theme, string Material, string WindowStyle, string Accent, bool ReduceMotion);

/// <summary>Queue mutations run on the launcher dispatcher. The stream can query initial deferral before enqueueing.</summary>
internal sealed class LauncherInfoWindowClient(Func<NotificationSettings> readNotifications, Func<string, bool>? pluginDefault = null) : IDisposable, IDanmakuNotifications
{
    internal const string AiReplyId = "ai.reply";
    private NotificationSettings Settings => readNotifications();
    private readonly List<Item> _queue = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DispatcherQueue _dispatcher = null!;
    private DispatcherQueueTimer _timer = null!;
    private LauncherText _text = null!;
    private Func<NoticeAppearance> _style = null!;
    private Func<long> _uid = null!;
    private Item? _active;
    private Process? _preview;
    private string? _playing;
    private long _nextTone;
    private volatile bool _disposed;
    private bool _pumping, _pumpAgain;
#if MODULE_FAULT_TESTS
    internal int? VisibleHostPid => _active is { Visible: true, Host: { HasExited: false } host } ? host.Id : null;
#endif
#if NOTICE_DISMISS_TESTS
    internal required Func<Process> HostFactory { private get; init; }
    internal int ConnectTimeoutMs { private get; init; } = 8000;
    internal int DismissGraceMs { private get; init; } = 600;
    internal bool HasActiveNotice => _active is not null;
    internal bool ActiveNoticeVisible => _active?.Visible == true;
    internal int QueuedNoticeCount => _queue.Count;
    internal int? ActiveNoticePid
    {
        get
        {
            try { return _active?.Host is { HasExited: false } p ? p.Id : null; }
            catch (InvalidOperationException) { return null; }
        }
    }
#else
    private const int ConnectTimeoutMs = 8000, DismissGraceMs = 600;
#endif
    private bool Blocked => Settings.AvoidFullscreen && FullscreenApp.Active();
    public long CurrentUid => _uid?.Invoke() ?? 0;
    public bool IsDeferred(bool everyone) => Settings.Allows(everyone ? "mention.all" : "mention.direct") && Blocked;

    private sealed record UploadProgress(long Sent, long Total);

    private sealed class CloudBackupNotice(StarScoutReportHost? scout)
    {
        internal readonly StarScoutReportHost? Scout = scout;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal UploadProgress? Latest;

        // Network callbacks must never wait for the dispatcher or InfoHost's stdin.
        internal void Report(long sent, long total)
        {
            Interlocked.Exchange(ref Latest, new UploadProgress(sent, total));
            Ready.TrySetResult();
        }
    }

    private sealed class Item(string id, string title, string detail)
    {
        internal string Id = id, Title = title, Detail = detail;
        internal string? Sender;
        internal bool Mention => Id.StartsWith("mention.", StringComparison.Ordinal);
        internal bool Played, Deferred, Closing, Visible;
        internal int Count = 1;
        internal long Time = Environment.TickCount64;
        internal readonly List<Action<bool>> Receipts = [];
        // Unlike mentions, only the latest queued snapshot is shown and acknowledged.
        internal Action? OnVisible;
        internal Process? Host;
        internal CancellationTokenSource? Run;
        internal StarScoutReportHost? Scout;
        internal CloudBackupNotice? CloudBackup;
        // Keep completion on the item across full-screen deferral or a backup-to-Scout handoff.
        internal Action? OnClosed;
        internal void Report(bool deferred)
        {
            var callbacks = Receipts.ToArray();
            if (!deferred) Receipts.Clear();
            foreach (var callback in callbacks)
                try { callback(deferred); } catch (Exception ex) { Trace.TraceWarning(ex.GetType().Name); }
        }
    }

    internal void Attach(DispatcherQueue dispatcher, LauncherText text, Func<NoticeAppearance> style, Func<long> uid)
    {
        _dispatcher = dispatcher;
        _text = text;
        _style = style;
        _uid = uid;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(300);
        _timer.Tick += (_, _) => Pump();
    }

    internal Task UntilShutdown(Task closed) => Task.WhenAny(closed, _stopped.Task);

    internal void Dispatch(Action action) => TryDispatch(action);

    internal bool TryDispatch(Action action)
    {
        if (_disposed || _dispatcher is null) return false;
        if (!_dispatcher.HasThreadAccess) return _dispatcher.TryEnqueue(() => { if (!_disposed) action(); });
        action();
        return true;
    }

    public void Mention(string messageId, string sender, string original, bool everyone, Action<bool>? delivery)
    {
        long uid = CurrentUid;
        Dispatch(() =>
        {
            if (uid != CurrentUid || (!everyone && uid <= 0)) return;
            var item = new Item(everyone ? "mention.all" : "mention.direct",
                string.Format(_text.Get(everyone ? "noticeAllTitle" : "noticeDirectTitle"), sender), original) { Sender = sender };
            if (delivery is not null) item.Receipts.Add(delivery);
            if (Allowed(item) && Settings.MentionSound && Settings.Volume > 0 && (!Blocked || Settings.FullscreenMentions))
                MentionSoundSync.Claim(messageId);
            Add(item);
        });
    }

    internal void ClearAiReply() => Dispatch(() => RemoveNotices(item => item.Id == AiReplyId));

    internal void ResetAccount() => Dispatch(() => RemoveNotices(item =>
        item.Mention || item.Id.StartsWith("account.") || item.Id == AiReplyId || item.CloudBackup != null));

    // One progress window per explicit backup. Never include account, path or save data in the host arguments.
    internal (Action<long, long> Report, Action<bool?> Finish) BeginCloudBackup() => BeginCloudBackup(null);

    internal (Action<long, long> Report, Action<bool?> Finish) BeginCloudBackup(StarScoutReportHost? scout) =>
        BeginCloudBackup(scout, out _);

    internal (Action<long, long> Report, Action<bool?> Finish) BeginCloudBackup(StarScoutReportHost? scout, out Task closed)
    {
        if (_disposed || _dispatcher is null)
        {
            closed = Task.CompletedTask;
            return (static (_, _) => { }, static _ => { });
        }
        var backup = new CloudBackupNotice(scout);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        closed = UntilShutdown(signal.Task);
        var item = new Item("saves.cloud", _text.Get("savesCloudTitle"), "")
        {
            CloudBackup = backup,
            OnClosed = () => signal.TrySetResult()
        };
        if (!TryDispatch(() =>
        {
            RemoveNotices(i => i.CloudBackup != null);
            Add(item);
        })) signal.TrySetResult();
        void Finish(bool? outcome) => Dispatch(() =>
        {
            if (backup.Result.TrySetResult(outcome) && outcome is null)
                RemoveNotices(i => i == item);
        });
        return (backup.Report, Finish);
    }

    private string UploadDetail(long sent, long total) => string.Format(System.Globalization.CultureInfo.InvariantCulture,
        _text.Get("savesCloudUploadProgress"), sent / 1_000_000d, total / 1_000_000d);

    private void CloseIfIdle(StarScoutReportHost scout)
    {
        // A progress frame can be replaced, deferred or disabled before the final result.
        if (scout.Done && (!scout.WaitForBackup || scout.Canceled) &&
            _active?.Scout != scout && !_queue.Any(item => item.Scout == scout))
            scout.CloseNotice();
    }

    private void Retire(Item item)
    {
        if (item.OnClosed == null && item.Scout == null) return;
        // A full-screen transition can leave this item both queued and still closing.
        if (_active == item || _queue.Contains(item)) return;
        item.OnClosed?.Invoke();
        if (item.Scout is { } scout) CloseIfIdle(scout);
    }

    private bool DropQueued(Predicate<Item> match)
    {
        bool removed = false;
        for (int i = _queue.Count - 1; i >= 0; i--)
        {
            var item = _queue[i];
            if (!match(item)) continue;
            _queue.RemoveAt(i);
            removed = true;
            Retire(item);
        }
        return removed;
    }

    private void RemoveNotices(Predicate<Item> match)
    {
        DropQueued(match);
        if (_active is { } item && match(item)) Dismiss(item);
    }

    // Called on the launcher dispatcher. A completed check supersedes any unseen snapshot,
    // including an InfoHost that is still waiting for its pipe connection.
    internal bool ClearPendingSnapshot(string id)
    {
        bool removed = DropQueued(item => item.Id == id && item.OnVisible != null);
        if (_active is { Closing: false, Visible: false, OnVisible: not null } active && active.Id == id)
        {
            Dismiss(active);
            removed = true;
        }
        return removed;
    }

    internal void Enqueue(string id, string title, string detail) => Enqueue(id, title, detail, null);

    internal void Enqueue(string id, string title, string detail, Action? onVisible) =>
        TryEnqueueNotice(id, title, detail, onVisible, null);

    internal Task EnqueueTrackedAsync(string id, string title, string detail)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return TryEnqueueNotice(id, title, detail, null, () => signal.TrySetResult())
            ? UntilShutdown(signal.Task) : Task.CompletedTask;
    }

    private bool TryEnqueueNotice(string id, string title, string detail, Action? onVisible, Action? onClosed)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || detail is null || detail.Length > 4096) return false;
        return TryDispatch(() =>
        {
            if (onVisible != null)
                ClearPendingSnapshot(id);
            Add(new(id, title, detail) { OnVisible = onVisible, OnClosed = onClosed });
        });
    }

    private bool Allowed(Item item) => Settings.Allows(item.Id,
        !item.Id.StartsWith("plugin:") || pluginDefault?.Invoke(item.Id) == true);

    private void Add(Item item)
    {
        if (!Allowed(item)) { Retire(item); return; }
        bool blocked = Blocked;
        if (_active is { Closing: false } current && !item.Mention && item.Scout == null &&
            current.Id == item.Id && current.Title == item.Title && current.Detail == item.Detail &&
            (item.OnVisible != null || item.Time - current.Time < 3500))
        {
            current.OnClosed += item.OnClosed;
            return;
        }
        var old = _queue.LastOrDefault(x => (x.Id == item.Id || (blocked && item.Scout != null && x.Scout != null))
            && (blocked || (item.Time - x.Time < 3500 && (item.Mention ? x.Sender == item.Sender :
                 item.Title == x.Title && item.Detail == x.Detail))));
        if (old != null)
        {
            // An identical ordinary notice shares the queued display, even if its previous
            // host is still closing. Different text supersedes the old notice instead.
            if ((item.OnClosed != null || old.OnClosed != null) &&
                !item.Mention && item.Scout == null && old.Scout == null &&
                item.CloudBackup == null && old.CloudBackup == null &&
                item.Title == old.Title && item.Detail == old.Detail)
            {
                old.OnClosed += item.OnClosed;
                old.OnVisible = item.OnVisible ?? old.OnVisible;
                old.Time = item.Time;
                Pump();
                return;
            }
            item.Receipts.AddRange(old.Receipts);
            item.Count += old.Count;
            item.Played |= old.Played;
            _queue[_queue.IndexOf(old)] = item;
            Retire(old);
        }
        else
        {
            if (_queue.Count >= 128)
            {
                var dropped = _queue[0];
                _queue.RemoveAt(0);
                Retire(dropped);
            }
            _queue.Add(item);
        }
        if (!_timer.IsRunning) _timer.Start();
        Pump();
    }

    private void Defer(Item item)
    {
        if (!item.Deferred) { item.Deferred = true; item.Report(true); }
        if (!item.Played && item.Mention && Settings.FullscreenMentions && Settings.MentionSound && Settings.Volume > 0)
        {
            item.Played = true;
            if (TakeToneSlot()) _ = PlayAsync("message", false);
        }
    }

    private bool TakeToneSlot()
    {
        if (Environment.TickCount64 < _nextTone) return false;
        _nextTone = Environment.TickCount64 + 1450;
        return true;
    }

    internal void Pump()
    {
        if (_disposed) return;
        // 取消等待、同步启动失败或回执回调都可能在当前栈里再次请求调度。
        if (_pumping) { _pumpAgain = true; return; }
        _pumping = true;
        try
        {
            do
            {
                _pumpAgain = false;
                PumpOnce();
            } while (_pumpAgain && !_disposed);
        }
        finally { _pumping = false; }
    }

    private void PumpOnce()
    {
        bool blocked = Blocked;
        DropQueued(item => !Allowed(item));
        if (blocked)
        {
            // 回执可以同步重置账号、合并或移除队列项。
            foreach (var pending in _queue.Where(item => !item.Deferred).ToArray())
                if (_queue.Contains(pending)) Defer(pending);
            if (_disposed) return;
        }
        if (_active is { } current)
        {
            if (!current.Closing && (!Allowed(current) || blocked))
            {
                Dismiss(current);
                if (blocked && Allowed(current) && current.Id != "scout.progress" &&
                    !(current.Visible && current.OnVisible != null))
                {
                    _queue.Insert(0, current);
                    Defer(current);
                }
            }
            return;
        }
        if (_queue.Count == 0) { _timer.Stop(); return; }
        if (blocked) return;
        _active = _queue[0];
        _queue.RemoveAt(0);
        var item = _active;
        item.Closing = item.Visible = false;
        if (item.Mention && item.Count > 1)
            item.Title = string.Format(_text.Get("noticeManyTitle"), item.Count);
        if (item.Mention && Settings.PrivateMentions) item.Detail = _text.Get("noticeHidden");
        _ = RunAsync(item);
    }

    private static string Executable()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "LauncherVI.InfoHost.exe");
        return File.Exists(exe) ? exe : Path.Combine(AppContext.BaseDirectory, "info-host", "LauncherVI.InfoHost.exe");
    }

#if NOTICE_DISMISS_TESTS
    private Process Host() => HostFactory();
#else
    private static Process Host() => new() { StartInfo = new ProcessStartInfo(Executable())
    {
        WorkingDirectory = Path.GetDirectoryName(Executable())!, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true
    }};
#endif

    private async Task RunAsync(Item item)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        item.Run = run;
        Process? process = null;
        try
        {
            var appearance = _style();
            if (_disposed || item.Closing) return;
            item.Host = process = Host();
            if (item.CloudBackup is { } backup)
            {
                await RunCloudBackupAsync(item, process, appearance, backup, run.Token);
                return;
            }
            if (item.Scout != null)
            {
                await RunScoutAsync(item, process, appearance, run.Token);
                return;
            }
            string sound = !item.Played && Settings.Volume > 0 && (item.Mention ? Settings.MentionSound : Settings.MessageSound)
                && TakeToneSlot() ? "message" : "none";
            await RunPipeAsync(process, item, appearance, sound, false, run.Token);
        }
        catch (Exception ex)
        {
            if (process is not null)
            {
                if (item.OnClosed != null || item.Scout != null) await StopTrackedHostAsync(process);
                else Kill(process);
            }
            if (!_disposed && !item.Closing && !run.IsCancellationRequested)
                Trace.TraceWarning("InfoHost: " + ex.GetType().Name);
        }
        finally
        {
            process?.Dispose();
            if (!TryDispatch(() =>
            {
                // 全屏延迟会复用同一个 Item。旧任务只能释放它自己的这一轮。
                if (_active != item || item.Run != run) return;
                item.Run = null;
                item.Host = null;
                _active = null;
                Retire(item);
                Pump();
            }))
            {
                item.OnClosed?.Invoke();
                item.Scout?.CloseNotice();
            }
        }
    }

    private async Task RunPipeAsync(Process process, Item item, NoticeAppearance a, string sound, bool soundOnly,
        CancellationToken cancellation)
    {
        string session = "DafeiyuGo.Info." + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(session, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        foreach (string arg in new[] { session, Environment.ProcessId.ToString(), "--theme=" + a.Theme,
            "--material=" + a.Material, "--window-style=" + a.WindowStyle, "--accent=" + a.Accent })
            process.StartInfo.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(ConnectTimeoutMs);
        void OnExit(object? sender, EventArgs args)
        {
            // 进程退出事件可能已在线程池排队，晚于退订和释放。
            try { timeout.Cancel(); } catch (ObjectDisposedException) { }
        }
        cancellation.ThrowIfCancellationRequested();
        process.EnableRaisingEvents = true;
        process.Exited += OnExit;
        try
        {
            process.Start();
            await pipe.WaitForConnectionAsync(timeout.Token);
        }
        finally { process.Exited -= OnExit; }
        cancellation.ThrowIfCancellationRequested();
        if (!soundOnly && (item.Closing || Blocked || !Allowed(item) || _queue.Contains(item)))
        {
            if (!item.Closing && Blocked && Allowed(item) && !_queue.Contains(item)) { _queue.Insert(0, item); Defer(item); }
            if (item.OnClosed != null) await StopTrackedHostAsync(process);
            else Kill(process);
            return;
        }
        var payload = new { Command = "Notice", item.Title, item.Detail, NoticeId = Guid.NewGuid().ToString("N"),
            TwoLinePreview = item.Id == AiReplyId,
            Sound = sound, Volume = Settings.Volume, SoundOnly = soundOnly, PlainText = true, Muted = sound == "none",
            a.Theme, a.Material, a.WindowStyle, a.Accent, a.ReduceMotion };
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"), timeout.Token);
        if (soundOnly)
        {
            await process.WaitForExitAsync(cancellation);
            return;
        }
        // 重定向 stdout 可能由同步管道支撑，取消底层 ReadLine 并不保证立即完成。
        string? reply = await process.StandardOutput.ReadLineAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
        cancellation.ThrowIfCancellationRequested();
        if (reply != "visible") throw new InvalidDataException("InfoHost did not confirm visibility.");
        if (!item.Closing && !_queue.Contains(item))
        {
            item.Visible = item.Played = true;
            item.Report(false);
            if (item.OnVisible != null) Dispatch(item.OnVisible);
        }
        await process.WaitForExitAsync(cancellation);
    }

    internal void Preview(string sound)
    {
        if (_disposed) return;
#if !DEBUG
        if (sound != "message") return;
#endif
        if (_preview != null)
        {
            Kill(_preview);
            if (_playing == sound) { _playing = null; return; }
        }
        _ = PlayAsync(sound, true);
    }

    private async Task PlayAsync(string sound, bool preview)
    {
        using Process process = Host();
        if (preview) { _preview = process; _playing = sound; }
        try { await RunPipeAsync(process, new("test.sound", "Launcher VI", ""), _style(), sound, true, _shutdown.Token); }
        catch (Exception) { Kill(process); }
        finally { if (_preview == process) { _preview = null; _playing = null; } }
    }

    // The sampler can report before the save scan knows whether anything changed.
    // Keep its latest state on the run itself until the exit observer releases it.
    internal void ReleaseScout(StarScoutReportHost? scout)
    {
        if (scout == null) return;
        if (!TryDispatch(() =>
        {
            if (!scout.WaitForBackup) return;
            scout.WaitForBackup = false;
            if (scout.Percent > 0 || scout.Done) ScoutChanged(scout);
        })) scout.CloseNotice();
    }

    private static string ScoutId(StarScoutReportHost scout) =>
        !scout.Done ? "scout.progress" : scout.Success ? "scout.success" : "scout.failure";

    internal void ScoutChanged(StarScoutReportHost scout)
    {
        // StarScoutReportHost and ReleaseScout marshal the entire state change to this dispatcher.
        scout.FirstUpdate.TrySetResult();
        if (scout.Canceled)
        {
            RemoveNotices(i => i.Scout == scout);
            CloseIfIdle(scout);
            return;
        }
        if (scout.WaitForBackup) return;
        string id = ScoutId(scout);
        if (_active?.Scout == scout && !_active.Closing && !_queue.Contains(_active) && !Blocked && _active.Host is { } host)
        {
            _active.Id = id;
            if (!Settings.Allows(id)) { Dismiss(_active); return; }
            SendScout(host, scout);
            if (scout.Done) _active.Played = true;
            return;
        }
        // Transfer the pending snapshot without closing the run between frames.
        _queue.RemoveAll(i => i.Scout == scout);
        if (!scout.Done && Blocked) return;
        Add(new(id, "", "") { Scout = scout });
    }

    private async Task RunCloudBackupAsync(Item item, Process host, NoticeAppearance style, CloudBackupNotice backup,
        CancellationToken cancellation)
    {
        var result = backup.Result.Task;
        // Packing can fail before the ZIP size is known. In that case show only the result.
        await Task.WhenAny(backup.Ready.Task, result).WaitAsync(cancellation);
        if (item.Closing || _disposed || !Allowed(item) || (result.IsCompleted && await result is null)) return;
        var initial = Volatile.Read(ref backup.Latest);
        string detail = initial == null ? "" : UploadDetail(0, initial.Total);
        bool resultOnly = result.IsCompleted && (initial == null || backup.Scout == null);
        ConfigureProgressHost(host, style with { Accent = "#F4CB7D" }, "--cloud-save-backup", item.Title, detail, resultOnly);
        cancellation.ThrowIfCancellationRequested();
        host.Start();
        item.Visible = true;
        Task exited = host.WaitForExitAsync(cancellation);
        // Sample only the latest byte count. A slow host must not queue a frame per chunk.
        UploadProgress? shown = null;
        while (!resultOnly && !exited.IsCompleted)
        {
            var progress = Volatile.Read(ref backup.Latest);
            if (progress is { Total: > 0 } && progress != shown)
            {
                shown = progress;
                string update = JsonSerializer.Serialize(new
                {
                    title = item.Title, text = UploadDetail(progress.Sent, progress.Total),
                    percent = (int)(100L * progress.Sent / progress.Total), done = false
                });
                await host.StandardInput.WriteLineAsync(update.AsMemory(), cancellation);
                await host.StandardInput.FlushAsync(cancellation);
            }
            if (result.IsCompleted) break;
            await Task.WhenAny(result, exited, Task.Delay(200, cancellation));
            cancellation.ThrowIfCancellationRequested();
        }
        if (exited.IsCompleted)
        {
            await exited;
            return;
        }
        bool? ok = await result;
        if (ok == true && !resultOnly && backup.Scout is { } next && Settings.Allows("scout.progress"))
        {
            // A very fast upload can beat the sampler's first dispatcher callback.
            await Task.WhenAny(next.FirstUpdate.Task, exited);
            cancellation.ThrowIfCancellationRequested();
            if (exited.IsCompleted) return;
            if (!item.Closing && !_disposed && Allowed(item) && !Blocked &&
                next.Percent > 0 && !next.Canceled && Settings.Allows("scout.progress") && Settings.Allows(ScoutId(next)))
            {
                // Reuse this process and remove only this run's queued snapshot.
                _queue.RemoveAll(i => i.Scout == next);
                next.WaitForBackup = false;
                item.CloudBackup = null;
                item.Scout = next;
                item.Id = ScoutId(next);
                SendScout(host, next, switchToScout: true);
                if (next.Done)
                {
                    SendScout(host, next, item.Played);
                    item.Played = true;
                }
                await exited;
                return;
            }
        }
        if (ok is null || item.Closing || _disposed || !Allowed(item))
        {
            await StopTrackedHostAsync(host);
            return;
        }
        // Both manual and exit backups send exactly one slot per request.
        string text = ok.Value ? string.Format(_text.Get("savesCloudUploadCount"), 1, 1) : _text.Get("savesCloudUploadFailed");
        string frame = JsonSerializer.Serialize(new { title = item.Title, text, done = true, ok });
        await host.StandardInput.WriteLineAsync(frame.AsMemory(), cancellation);
        await host.StandardInput.FlushAsync(cancellation);
        await exited.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
    }

    private static void ConfigureProgressHost(Process p, NoticeAppearance a, string mode,
        string title, string detail, bool resultOnly)
    {
        var args = p.StartInfo.ArgumentList;
        args.Add(mode);
        args.Add("--theme=" + a.Theme);
        args.Add("--material=" + a.Material);
        args.Add("--window-style=" + a.WindowStyle);
        args.Add("--accent=" + a.Accent);
        args.Add("--title=" + title);
        args.Add("--detail=" + detail);
        if (a.ReduceMotion) args.Add("--reduce-motion");
        if (resultOnly) args.Add("--result-only");
        p.StartInfo.RedirectStandardInput = true;
        p.StartInfo.StandardInputEncoding = new UTF8Encoding(false);
    }

    private async Task RunScoutAsync(Item item, Process p, NoticeAppearance a, CancellationToken cancellation)
    {
        ConfigureProgressHost(p, a, "--star-scout-report", _text.Get("noticeScoutTitle"),
            _text.Get("noticeScoutCollect"), item.Scout!.Done);
        cancellation.ThrowIfCancellationRequested();
        p.Start();
        item.Visible = true;
        SendScout(p, item.Scout, item.Played);
        if (item.Scout.Done) item.Played = true;
        await p.WaitForExitAsync(cancellation);
    }

    private void SendScout(Process p, StarScoutReportHost s, bool played = false, bool switchToScout = false)
    {
        bool done = s.Done && !switchToScout;
        string title = _text.Get(!done ? "noticeScoutTitle" : s.Success ? "noticeScoutSent" : "noticeScoutLost");
        string text = _text.Get(done ? s.Success ? "noticeScoutThanks" : "noticeScoutWeak"
            : s.Percent < 58 ? "noticeScoutCollect" : s.Percent < 85 ? "noticeScoutRead" : "noticeScoutUpload");
        try
        {
            p.StandardInput.WriteLine(JsonSerializer.Serialize(new { title, text, percent = s.Percent, done, ok = done && s.Success,
                switchToScout, sound = done && s.Success && !played && Settings.ScoutSound ? "scout" : "none", volume = Settings.Volume }));
            p.StandardInput.Flush();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
    }

    private static async Task StopTrackedHostAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill();
            await process.WaitForExitAsync();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void Dismiss(Item item)
    {
        if (item.Closing) return;
        item.Closing = true;
        try
        {
            if (!item.Visible)
            {
                item.Run?.Cancel();
                return;
            }
            item.Run?.CancelAfter(DismissGraceMs);
            if (item.Host is not { } process) return;
            if (process.HasExited) return;
            uint id = (uint)process.Id;
            EnumWindows((hwnd, _) => {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == id) PostMessageW(hwnd, RegisterWindowMessageW("LauncherVI.InfoHost.Dismiss.v1"), 0, 0);
                return true;
            }, 0);
        }
        catch (InvalidOperationException) { }
    }

    private delegate bool Callback(nint hwnd, nint param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _queue.Clear();
        _shutdown.Cancel();
        if (_active?.Host is { } p) Kill(p);
        _active = null;
        if (_preview != null) Kill(_preview);
        _stopped.TrySetResult();
        _shutdown.Dispose();
    }
}
