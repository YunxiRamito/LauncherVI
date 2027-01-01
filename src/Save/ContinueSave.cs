using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class ContinueSave
{
    private sealed record ContinueSaveContext(string Repo, string GameDir, int Profile, string Configured,
        string Active, string Pending)
    {
        internal static ContinueSaveContext Capture(LauncherSettings settings, string repo) => new(
            repo, settings.GameDir, settings.Saves.Profile, settings.Saves.Dir,
            LauncherSaves.ActiveSlotFor(settings, repo), LauncherSaves.PendingSlotSourceFor(settings, repo));
    }

    private ContinueSaveContext? _context;
    private int _generation;
    internal IReadOnlyList<LauncherSaves.SlotChoice> Options { get; private set; } = [];

    internal async Task RefreshAsync(WindowSettings access, Func<string?> selected, Func<int, string> label,
        Action clear, Action changed, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        int generation = ++_generation;
        bool Superseded() => token.IsCancellationRequested || generation != _generation;
        var context = selected() is { Length: > 0 } repo ? ContinueSaveContext.Capture(access.Current, repo) : null;
        if (Superseded()) return;
        if (context is null || context != _context)
        {
            Options = [];
            _context = context;
            clear();
        }
        if (context is null || Superseded()) return;
        string name = label(context.Profile);
        if (Superseded()) return;
        var slots = await Task.Run(() => ScanContinueSaveSlots(context, name), token);
        if (Superseded() || selected() != context.Repo ||
            ContinueSaveContext.Capture(access.Current, context.Repo) != context || Superseded()) return;
        Options = slots;
        changed();
    }

    internal enum Selection { Ready, Stale, Failed }
    internal Selection Select(WindowSettings access, string repo, LauncherSaves.SlotChoice option)
    {
        var settings = access.Current;
        if (_context != ContinueSaveContext.Capture(settings, repo) ||
            !Options.Contains(option) || !LauncherSaves.IsCurrentChoice(option)) return Selection.Stale;
        return option.IsActive || LauncherSaves.TryMarkActiveSlot(settings, repo, option.RootDir, option.Slot.Id,
            () => access.PersistSaveSelection(settings, false)) ? Selection.Ready : Selection.Failed;
    }

    private static List<LauncherSaves.SlotChoice> ScanContinueSaveSlots(ContinueSaveContext context, string label)
    {
        try
        {
            var snapshot = new LauncherSettings
            {
                GameDir = context.GameDir, Ui = { SelectedRepo = context.Repo },
                Saves = { Profile = context.Profile, Dir = context.Configured },
            };
            // Other locations are recovery sources on the saves page. Never nominate one for Continue.
            return LauncherSaves.ReadSlotChoices(snapshot, context.Repo, label, context.Active, context.Pending,
                    discover: static () => [])
                .Slots.Where(s => !s.Ambiguous && s.Slot.SlotNumber is >= 0 and <= LauncherSaves.ManualSlotCount)
                .OrderByDescending(s => s.IsActive).ThenByDescending(s => s.Slot.Modified).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

}
