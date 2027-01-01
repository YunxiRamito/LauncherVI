namespace LauncherVI;

internal static class MultiplayerIdentity
{
    internal static MultiplayerLogin Capture(WindowAccount identity, PreferenceAccess access)
    {
        var account = access.Session();
        var scope = access.Capture(account, access.Routing());
        var bearer = identity.ForDownload();
        return new(() =>
        {
            var route = access.Status();
            return !scope.Network.IsCancellationRequested && !route.ManualOffline && !route.AccountsDisabled &&
                scope == access.Capture(access.Session(), route) ? bearer() : null;
        });
    }
}
