namespace LauncherVI;

// Run after the account and its view state have been committed.
internal static class AccountTransition
{
    internal static void Publish(ModuleManager modules, long? previous, long? current, bool signedOut,
        Action clearNetwork, Action resetNotices, Action appearance, Action display, Action notify)
    {
        if (signedOut) modules.Connection.TryRun("account.network", clearNetwork);
        if (previous != current) modules.Core.TryRun("account.notices", resetNotices);
        modules.Theme.TryRun("account.appearance", appearance);
        Refresh(modules, display, notify);
    }

    internal static void Refresh(ModuleManager modules, Action display, Action notify)
    {
        modules.Account.TryRun("account.render", display);
        modules.Account.TryRun("account.notify", notify);
    }
}
