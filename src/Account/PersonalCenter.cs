using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LauncherVI;

internal sealed class PersonalCenter(PreferenceAccess access,
    Func<PreferenceSession, string, CancellationToken, Task<Uri>> resolve, Func<Uri, Task<bool>> open)
{
    internal enum Result { Ignored, Opened, Failed }
    private (PreferenceScope Scope, CancellationTokenSource Request)? _pending;

    internal async Task<Result> OpenAsync(string language, Func<long?> displayed, CancellationToken parent)
    {
        var login = access.Session();
        var status = access.Routing();
        var scope = access.Capture(login, status);
        if (parent.IsCancellationRequested || scope.Network.IsCancellationRequested || status.AccountsDisabled ||
            status.ManualOffline || displayed() != login.Uid || _pending?.Scope == scope) return Result.Ignored;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(parent, scope.Network);
        _pending = (scope, request);
        bool Current()
        {
            var live = access.Status();
            return !request.IsCancellationRequested && _pending?.Request == request && displayed() == login.Uid &&
                !live.AccountsDisabled && !live.ManualOffline && access.Capture(access.Session(), live) == scope;
        }

        try
        {
            var target = await resolve(new(login, scope, access), language, request.Token);
            if (!Current()) return Result.Ignored;
            bool opened = await open(target);
            return !Current() ? Result.Ignored : opened ? Result.Opened : Result.Failed;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException
            or COMException or OperationCanceledException)
        {
            return Current() ? Result.Failed : Result.Ignored;
        }
        finally
        {
            if (_pending?.Request == request) _pending = null;
        }
    }
}
