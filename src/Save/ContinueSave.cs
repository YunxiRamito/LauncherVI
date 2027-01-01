using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class ContinueSave
{
    private sealed record Context(LauncherSettings Owner, string Repo, string GameDir, string? PortDir, string? Version,
        string? Executable, string? DeployedAt, string? Commit,
        int Profile, string Configured, string Active, string Pending)
    {
        internal static Context Capture(LauncherSettings settings, string repo)
        {
            var installed = settings.FindInstalled(repo);
            return new(settings, repo, settings.GameDir, installed?.PortDir, installed?.Version,
                installed?.Exe, installed?.DeployedAt, installed?.BuildCommit,
                settings.Saves.Profile, settings.Saves.Dir, LauncherSaves.ActiveSlotFor(settings, repo),
                LauncherSaves.PendingSlotSourceFor(settings, repo));
        }
    }

    private Context? _context;
    private int _generation;

    // The completed plan can point at a trial or recovery directory. A later
    // install at the same path must use its own preview, even at the same version.
    internal static Func<bool>? CaptureExitTarget(WindowSettings access, string repo,
        string? runVersion, string? portDirectory)
    {
        var expected = Context.Capture(access.Current, repo);
        if (string.IsNullOrWhiteSpace(portDirectory) || expected.PortDir != portDirectory ||
            expected.Version != runVersion) return null;
        return () => !access.Game.IsRunning && Context.Capture(access.Current, repo) == expected;
    }

    internal IReadOnlyList<LauncherSaves.SlotChoice> Options { get; private set; } = [];
    internal bool HasPending => _context is { Pending.Length: > 0 };
    internal bool RouteAvailable { get; private set; }
    // A pending source from the manager may not be in the runtime folder. Never label
    // a same-numbered local slot as selected or silently substitute the latest write.
    internal LauncherSaves.SlotChoice? Featured => HasPending
        ? Options.FirstOrDefault(x => x.IsActive) : Options.FirstOrDefault();

    internal async Task RefreshAsync(WindowSettings access, Func<string?> selected, Func<int, string> label,
        Action clear, Action changed, CancellationToken token, Func<string?> resolveRuntime)
    {
        if (token.IsCancellationRequested) return;
        int generation = ++_generation;
        bool Superseded() => token.IsCancellationRequested || generation != _generation;
        var context = selected() is { Length: > 0 } repo ? Context.Capture(access.Current, repo) : null;
        if (Superseded()) return;
        if (context is null || context != _context)
        {
            Options = [];
            RouteAvailable = false;
            _context = context;
            clear();
        }
        if (context is null || Superseded()) return;
        string name = label(context.Profile);
        if (Superseded()) return;
        var slots = await Task.Run(() => Scan(context, name, resolveRuntime), token);
        if (Superseded() || selected() != context.Repo ||
            Context.Capture(access.Current, context.Repo) != context || Superseded()) return;
        RouteAvailable = slots is not null;
        Options = slots ?? [];
        changed();
    }

    internal enum Selection { Ready, Stale, Failed }
    internal Selection Select(WindowSettings access, string repo, LauncherSaves.SlotChoice option)
    {
        var settings = access.Current;
        if (_context != Context.Capture(settings, repo) ||
            !Options.Contains(option) || !LauncherSaves.IsCurrentChoice(option)) return Selection.Stale;
        if (HasPending && option.IsActive) return Selection.Ready;
        // An old ActiveSlots entry is not a pending activation. Explicit reselection
        // must queue a fresh request even if the same slot was prepared last time.
        return LauncherSaves.TryMarkActiveSlot(settings, repo, option.RootDir, option.Slot.Id,
            () => access.PersistSaveSelection(settings, false)) ? Selection.Ready : Selection.Failed;
    }

    private static List<LauncherSaves.SlotChoice>? Scan(Context context, string label, Func<string?> resolveRuntime)
    {
        // CNF's native saves can be inspected in the manager, but launch-time
        // slot activation is not supported by its standalone runtime.
        if (LauncherSaves.IsCnf(context.Repo)) return null;
        try
        {
            string? directory = resolveRuntime();
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return null;
            // Use the plan's destination, never a recovery source or a different profile.
            var snapshot = new LauncherSettings { Saves = { Dir = directory } };
            return LauncherSaves.ReadSlotChoices(snapshot, context.Repo, label,
                    context.Pending.Length == 0 ? "" : context.Active, context.Pending, discover: static () => [])
                .Slots.Where(s => !s.Ambiguous && s.Slot.SlotNumber is >= 0 and <= LauncherSaves.ManualSlotCount)
                .OrderByDescending(s => s.IsActive).ThenByDescending(s => s.Slot.Modified)
                .ThenBy(s => s.Slot.SlotNumber).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return null;
        }
    }
}
