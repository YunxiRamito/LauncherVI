using System.IO;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>One launched game, after save preparation and before the process starts.</summary>
internal sealed class CloudSaveRun
{
    internal WorkshopSaveScope Scope { get; }
    internal SaveSlot? Latest { get; private init; }
    internal string? LatestHash { get; private set; }
    private readonly string? _player;
    private readonly HashSet<string> _before = new(StringComparer.Ordinal);
    private int _finished;

    private CloudSaveRun(WorkshopSaveScope scope, string? player) => (Scope, _player) = (scope, player);

    internal static CloudSaveRun? Capture(LauncherSettings settings, string repo, LaunchPlan plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repo) || repo != settings.Ui.SelectedRepo) return null;
        try
        {
            var scope = WorkshopSaveScope.Capture(settings);
            string runtime = LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(scope.Root), runtime) ||
                LauncherSaves.CloudRunSlots(runtime, ct) is not { } baseline) return null;
            var run = new CloudSaveRun(scope, baseline.Player)
            {
                Latest = baseline.Slots.OrderByDescending(s => s.Modified).ThenBy(s => s.SlotNumber).FirstOrDefault(),
            };
            foreach (var slot in baseline.Slots)
            {
                if (slot.Size > LauncherSaves.CloudPackageLimit) continue;
                string hash = Progress(slot, ct);
                run._before.Add(hash);
                if (slot == run.Latest) run.LatestHash = hash;
            }
            return scope.Matches(settings) ? run : null;
        }
        catch (Exception error) when (ScanFailed(error)) { return null; }
    }

    internal SaveSlot? LatestChange(LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _finished, 1) != 0) return null;
        try
        {
            if (!Scope.Matches(settings) || LauncherSaves.CloudRunSlots(Scope.Root, ct) is not { } after ||
                (_player is not null && !StringComparer.OrdinalIgnoreCase.Equals(_player, after.Player))) return null;
            foreach (var slot in after.Slots.OrderByDescending(s => s.Modified).ThenBy(s => s.SlotNumber))
            {
                if (slot.Size > LauncherSaves.CloudPackageLimit || _before.Contains(Progress(slot, ct))) continue;
                return Scope.Matches(settings) ? slot : null;
            }
        }
        catch (Exception error) when (ScanFailed(error)) { }
        return null;
    }

    // Compare progress itself, not filesystem times, slot numbers or version counters.
    // A touched file or a copy of pre-launch progress must not consume another backup.
    internal static string Progress(SaveSlot slot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(Path.Combine(slot.Dir, slot.Version, "0"));
        if (input.Length != slot.Size) throw new InvalidDataException("Save changed during scan.");
        var hash = SHA256.HashData(input);
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash);
    }

    private static bool ScanFailed(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException;
}
