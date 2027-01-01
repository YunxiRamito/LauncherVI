using LauncherVI.Engine;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace LauncherVI;

// Requests are started on the window dispatcher. A newer explicit edit supersedes an older GET.
internal sealed class AccountPreferences(PreferenceAccess access)
{
    internal bool AccountsDisabled => access.Routing().AccountsDisabled;
    internal enum Failure { Interrupted, Load, Save }

    private PreferenceScope? _scope;
    private PreferenceRequests _requests = new();
    private Action? _interrupt;

    internal async Task RequestAsync(LauncherAccountPreferenceSelection? selection, bool background, bool force,
        bool open, Func<bool> visible, Action starting, Action<LauncherPreferenceSaveResponse> saved,
        Action<LauncherAccountPreferencesResponse> apply, Action<Failure> failed, Func<string, Task> rejected,
        Action refresh, CancellationToken token)
    {
        var session = access.Session();
        var route = access.Routing();
        var scope = access.Capture(session, route);
        var requestSession = new PreferenceSession(session, scope, access);
        bool OwnsCard() => visible() && session.SameLogin(access.Session());
        bool Available() => !token.IsCancellationRequested && requestSession.Current && visible();
        var failure = selection is null ? Failure.Load : Failure.Save;
        if (!Available())
        {
            if (!background && OwnsCard())
                failed(route.ManualOffline && !token.IsCancellationRequested ? failure : Failure.Interrupted);
            return;
        }

        // Keep a token renewal in the same scope. A new login or route must never wait
        // for a previous GET, inherit its TTL, or release a later foreground operation.
        if (_scope != scope)
        {
            _scope = scope;
            _requests = new();
            var interrupt = _interrupt;
            _interrupt = null;
            interrupt?.Invoke();
            if (_scope != scope || !Available()) return;
        }
        var request = _requests.Begin(background, force, open);
        if (request is null) return;
        bool Current() => _requests.Current(request) && Available();
        bool applied = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Network);
            if (!background)
            {
                _interrupt = () => { if (OwnsCard()) failed(Failure.Interrupted); };
                starting();
            }
            if (!Current()) return;
            if (selection is not null)
            {
                var result = await access.Save(requestSession, selection.Color, selection.RankTags, linked.Token);
                if (!Current()) return;
                _requests.Invalidate();
                failure = Failure.Load;
                saved(result);
                if (!Current()) return;
            }
            var response = await access.Read(requestSession, linked.Token);
            if (!Current()) return;
            apply(response);
            applied = true;
            if (Current()) _requests.MarkFetched();
        }
        catch (HttpRequestException error) when (background && error.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (Current() && session.Token is { } value && ReferenceEquals(session, access.Session()))
                await rejected(value);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            JsonException or SocketException or OperationCanceledException or LauncherAuthorizationUnavailableException)
        {
            if (error is not OperationCanceledException && Current())
                LauncherLog.Write("account", $"账号偏好请求失败：{error.GetType().Name}");
        }
        finally
        {
            if (_requests.Current(request))
            {
                bool queued = _requests.End(request);
                _interrupt = null;
                if (!background && !applied && OwnsCard()) failed(Available() ? failure : Failure.Interrupted);
                if (queued && Available()) refresh();
            }
        }
    }
}
