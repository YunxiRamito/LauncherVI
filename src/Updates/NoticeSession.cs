using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI.Updates;

// Owned by the window dispatcher. Timer, dialog and launch callers share the same reads.
internal sealed class NoticeSession(string installed, TimeProvider clock)
{
    internal LauncherNotices Feed { get; private set; } = new(null, null);
    private DateTimeOffset _refreshAt, _verifyAt;
    private Task<bool>? _read;
    private Task? _check;
    private bool _ticking;

    internal async Task TickAsync(bool offline, bool playing, bool hidden, bool showing,
        Func<string, bool> acknowledged, Func<bool, Task> check, Action present, CancellationToken token)
    {
        if (_ticking || token.IsCancellationRequested) return;
        bool refresh = RefreshDue(offline);
        if (playing || (!refresh && (hidden || (Feed.RequiredUpdate is null &&
            (Feed.Announcement is null || showing || acknowledged(Feed.Announcement.Id)))))) return;

        _ticking = true;
        try
        {
            await check(refresh);
            if (!token.IsCancellationRequested) present();
        }
        finally { _ticking = false; }
    }

    internal LauncherNotice? Current(LauncherNotice? notice) =>
        notice?.AppliesTo(installed, clock.GetUtcNow()) == true ? notice : null;

    internal bool Blocking(string? verified, bool rollback) =>
        Feed.RequiresUpdate(installed, verified, rollback, clock.GetUtcNow());

    internal bool RefreshDue(bool offline)
    {
        if (offline) _refreshAt = DateTimeOffset.MinValue;
        return !offline && clock.GetUtcNow() >= _refreshAt;
    }

    internal Task<bool> ReadAsync(Func<CancellationToken, Task<LauncherNotices>> fetch, Func<bool> online,
        Action<bool, bool> changed, Action<Exception> failed, CancellationToken token)
    {
        if (_read is { IsCompleted: false } pending) return pending;
        // Publish before invoking callbacks, including synchronous dispatcher reentry.
        var source = new TaskCompletionSource<Task<bool>>();
        var shared = _read = source.Task.Unwrap();
        source.SetResult(ReadCoreAsync(fetch, online, changed, failed, token));
        return shared;
    }

    private async Task<bool> ReadCoreAsync(Func<CancellationToken, Task<LauncherNotices>> fetch,
        Func<bool> online, Action<bool, bool> changed, Action<Exception> failed, CancellationToken token)
    {
        if (token.IsCancellationRequested || !online()) return false;
        _refreshAt = clock.GetUtcNow().AddMinutes(2);
        LauncherNotices next;
        try { next = await fetch(token); }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException
            or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (!token.IsCancellationRequested) failed(error);
            return false;
        }
        if (token.IsCancellationRequested || !online()) return false;
        bool requiredChanged = Feed.RequiredUpdate?.Id != next.RequiredUpdate?.Id;
        bool announcementChanged = Feed.Announcement?.Id != next.Announcement?.Id;
        if (requiredChanged) _verifyAt = DateTimeOffset.MinValue;
        Feed = next;
        _refreshAt = clock.GetUtcNow().AddMinutes(Current(next.RequiredUpdate) is null ? 10 : 1);
        changed(requiredChanged, announcementChanged);
        return true;
    }

    internal readonly record struct Verification(bool Allowed, bool Downloading, bool Automatic, bool Busy);

    internal Task CheckAsync(bool refresh, Func<Task<bool>> read, Func<Verification> state,
        Action stopDownload, Func<Task> verify, CancellationToken token)
    {
        if (_check is { IsCompleted: false } pending) return pending;
        var source = new TaskCompletionSource<Task>();
        var shared = _check = source.Task.Unwrap();
        source.SetResult(CheckCoreAsync(refresh, read, state, stopDownload, verify, token));
        return shared;
    }

    private async Task CheckCoreAsync(bool refresh, Func<Task<bool>> read, Func<Verification> state,
        Action stopDownload, Func<Task> verify, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        if (refresh) await read();
        if (clock.GetUtcNow() < _verifyAt) return;
        bool Eligible() => !token.IsCancellationRequested && Current(Feed.RequiredUpdate) != null && state().Allowed;
        if (!Eligible()) return;
        if (state().Downloading) stopDownload();
        for (int i = 0; i < 40 && Eligible(); i++)
        {
            var status = state();
            if (!status.Automatic && !status.Downloading) break;
            await Task.Delay(50, token);
        }
        if (!Eligible() || state() is { Busy: true } or { Automatic: true } or { Downloading: true }) return;
        _verifyAt = clock.GetUtcNow().AddMinutes(2);
        await verify();
    }
}
