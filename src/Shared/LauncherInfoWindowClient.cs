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
internal sealed class LauncherInfoWindowClient : IDisposable, IDanmakuNotifications
{
    internal static LauncherInfoWindowClient? Current { get; private set; }
    internal const string AiReplyId = "ai.reply";
    private static NotificationSettings Settings => LauncherRuntime.Settings.Notifications;
    private readonly List<Item> _queue = [];
    private readonly CancellationTokenSource _shutdown = new();
    private DispatcherQueue _dispatcher = null!;
    private DispatcherQueueTimer _timer = null!;
    private LauncherText _text = null!;
    private Func<NoticeAppearance> _style = null!;
    private Func<long> _uid = null!;
    private Item? _active;
    private Process? _preview;
    private string? _playing;
    private long _nextTone;
    private bool _disposed;
    private bool _pumping, _pumpAgain;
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
        Current = this;
    }

    internal void Dispatch(Action action)
    {
        if (_disposed) return;
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => { if (!_disposed) action(); });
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
        item.Mention || item.Id.StartsWith("account.") || item.Id == AiReplyId));

    private void RemoveNotices(Predicate<Item> match)
    {
        _queue.RemoveAll(match);
        if (_active is { } item && match(item)) Dismiss(item);
    }

    // Called on the launcher dispatcher. A completed check supersedes any unseen snapshot,
    // including an InfoHost that is still waiting for its pipe connection.
    internal bool ClearPendingSnapshot(string id)
    {
        bool removed = _queue.RemoveAll(item => item.Id == id && item.OnVisible != null) > 0;
        if (_active is { Closing: false, Visible: false, OnVisible: not null } active && active.Id == id)
        {
            Dismiss(active);
            removed = true;
        }
        return removed;
    }

    internal void Enqueue(string id, string title, string detail) => Enqueue(id, title, detail, null);

    internal void Enqueue(string id, string title, string detail, Action? onVisible)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || detail is null || detail.Length > 4096) return;
        Dispatch(() =>
        {
            if (onVisible != null)
                ClearPendingSnapshot(id);
            Add(new(id, title, detail) { OnVisible = onVisible });
        });
    }

    private static bool Allowed(Item item) => Settings.Allows(item.Id,
        !item.Id.StartsWith("plugin:") || PluginNotifications.DefaultFor(item.Id));

    private void Add(Item item)
    {
        if (!Allowed(item)) return;
        bool blocked = Blocked;
        if (_active is { Closing: false } current && !item.Mention && item.Scout == null &&
            current.Id == item.Id && current.Title == item.Title && current.Detail == item.Detail &&
            (item.OnVisible != null || item.Time - current.Time < 3500)) return;
        var old = _queue.LastOrDefault(x => (x.Id == item.Id || (blocked && item.Scout != null && x.Scout != null))
            && (blocked || (item.Time - x.Time < 3500 && (item.Mention ? x.Sender == item.Sender :
                 item.Title == x.Title && item.Detail == x.Detail))));
        if (old != null)
        {
            item.Receipts.AddRange(old.Receipts);
            item.Count += old.Count;
            item.Played |= old.Played;
            _queue[_queue.IndexOf(old)] = item;
        }
        else
        {
            if (_queue.Count >= 128) _queue.RemoveAt(0);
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
        _queue.RemoveAll(item => !Allowed(item));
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
            if (process is not null) Kill(process);
            if (!_disposed && !item.Closing && !run.IsCancellationRequested)
                Trace.TraceWarning("InfoHost: " + ex.GetType().Name);
        }
        finally
        {
            process?.Dispose();
            Dispatch(() =>
            {
                // 全屏延迟会复用同一个 Item。旧任务只能释放它自己的这一轮。
                if (_active != item || item.Run != run) return;
                item.Run = null;
                item.Host = null;
                _active = null;
                Pump();
            });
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
            Kill(process);
            if (!item.Closing && Blocked && Allowed(item) && !_queue.Contains(item)) { _queue.Insert(0, item); Defer(item); }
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

    internal void ScoutChanged(StarScoutReportHost scout)
    {
        Dispatch(() =>
        {
            if (scout.Done && scout.Canceled)
            {
                _queue.RemoveAll(i => i.Scout == scout);
                if (_active?.Scout == scout) Dismiss(_active);
                return;
            }
            string id = !scout.Done ? "scout.progress" : scout.Success ? "scout.success" : "scout.failure";
            if (_active?.Scout == scout && !_queue.Contains(_active) && !Blocked && _active.Host is { } host)
            {
                _active.Id = id;
                if (!Settings.Allows(id)) { Dismiss(_active); return; }
                SendScout(host, scout);
                if (scout.Done) _active.Played = true;
                return;
            }
            _queue.RemoveAll(i => i.Scout == scout);
            if (!scout.Done && Blocked) return;
            Add(new(id, "", "") { Scout = scout });
        });
    }

    private async Task RunScoutAsync(Item item, Process p, NoticeAppearance a, CancellationToken cancellation)
    {
        var args = p.StartInfo.ArgumentList;
        args.Add("--star-scout-report");
        args.Add("--theme=" + a.Theme);
        args.Add("--material=" + a.Material);
        args.Add("--window-style=" + a.WindowStyle);
        args.Add("--accent=" + a.Accent);
        args.Add("--title=" + _text.Get("noticeScoutTitle"));
        args.Add("--detail=" + _text.Get("noticeScoutCollect"));
        if (a.ReduceMotion) args.Add("--reduce-motion");
        if (item.Scout!.Done) args.Add("--result-only");
        p.StartInfo.RedirectStandardInput = true;
        p.StartInfo.StandardInputEncoding = new UTF8Encoding(false);
        cancellation.ThrowIfCancellationRequested();
        p.Start();
        item.Visible = true;
        SendScout(p, item.Scout, item.Played);
        if (item.Scout.Done) item.Played = true;
        await p.WaitForExitAsync(cancellation);
    }

    private void SendScout(Process p, StarScoutReportHost s, bool played = false)
    {
        string title = _text.Get(!s.Done ? "noticeScoutTitle" : s.Success ? "noticeScoutSent" : "noticeScoutLost");
        string text = _text.Get(s.Done ? s.Success ? "noticeScoutThanks" : "noticeScoutWeak"
            : s.Percent < 58 ? "noticeScoutCollect" : s.Percent < 85 ? "noticeScoutRead" : "noticeScoutUpload");
        try
        {
            p.StandardInput.WriteLine(JsonSerializer.Serialize(new { title, text, percent = s.Percent, done = s.Done, ok = s.Success,
                sound = s.Done && s.Success && !played && Settings.ScoutSound ? "scout" : "none", volume = Settings.Volume }));
            p.StandardInput.Flush();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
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
        if (Current == this) Current = null;
        _timer?.Stop();
        _queue.Clear();
        _shutdown.Cancel();
        if (_active?.Host is { } p) Kill(p);
        _active = null;
        if (_preview != null) Kill(_preview);
        _shutdown.Dispose();
    }
}
