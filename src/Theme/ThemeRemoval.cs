using System.IO;

namespace LauncherVI;

internal static class ThemeRemoval
{
    internal enum Status { Finished, Busy, Missing, Stale }

    internal static async Task<(Status State, int Removed)> RunAsync(
        IReadOnlyList<string> ids, IReadOnlyList<LauncherThemePack> installed,
        IReadOnlyList<LauncherThemePackIncompatibility> incompatible,
        Func<string, LauncherThemePackIncompatibility?, LauncherThemePack?, CancellationToken, Task<bool>> uninstall,
        Func<bool> current, Func<string, bool> busy, Action<string> forget,
        Action<Exception> failed, CancellationToken token)
    {
        int removed = 0;
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (token.IsCancellationRequested || !current()) return (Status.Stale, removed);
            var blocked = incompatible.FirstOrDefault(p => p.Id == id);
            var pack = installed.FirstOrDefault(p => p.Id == id);
            if (blocked is null && pack is null)
            {
                if (ids.Count == 1) return (Status.Missing, 0);
                continue;
            }
            if (busy(id))
            {
                if (ids.Count == 1) return (Status.Busy, 0);
                continue;
            }
            try
            {
                if (!await uninstall(id, blocked, pack, token)) continue;
                if (token.IsCancellationRequested || !current()) return (Status.Stale, removed);
                removed++;
                forget(id);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return (Status.Stale, removed); }
            catch (Exception error) when (error is LauncherThemePackStoreException or IOException or InvalidDataException
                or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                failed(error);
            }
        }
        return (Status.Finished, removed);
    }
}
