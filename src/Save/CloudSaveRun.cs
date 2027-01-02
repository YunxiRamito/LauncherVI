using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>One launched game, after save preparation and before the process starts.</summary>
internal sealed class CloudSaveRun
{
    // A matching destination is not a baseline. If the scan fails we can still
    // identify the launch for a warning, but must never infer what changed.
    internal sealed record Binding(WorkshopSaveScope Scope, string Selected, string? Installed)
    {
        internal bool Matches(LauncherSettings settings) => settings.Ui.SelectedVersion == Selected &&
            settings.FindInstalled(Scope.Repo)?.Version == Installed && Scope.Matches(settings);
    }

    internal Binding Destination { get; }
    internal WorkshopSaveScope Scope => Destination.Scope;
    internal SaveSlot? Latest { get; private init; }
    internal string? LatestHash { get; private set; }
    private readonly string? _player;
    private readonly HashSet<string> _before = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Change> _nativeSlots = [];
    private CloudSaveRun(Binding destination, string? player) => (Destination, _player) = (destination, player);

    internal bool Matches(LauncherSettings settings) => Destination.Matches(settings);
    internal Change? NativeSlot(int number) => _nativeSlots.GetValueOrDefault(number);

    internal bool SameNativeTarget(CloudSaveRun other, int number) =>
        StringComparer.OrdinalIgnoreCase.Equals(_player, other._player) &&
        (NativeSlot(number)?.Matches(other.NativeSlot(number)) ?? other.NativeSlot(number) is null);

    internal static CloudSaveRun? Capture(LauncherSettings settings, string repo, LaunchPlan plan, CancellationToken ct) =>
        Capture(settings, repo, plan, ct, out _);

    internal static CloudSaveRun? Capture(LauncherSettings settings, string repo, LaunchPlan plan, CancellationToken ct,
        out Binding? unavailable)
    {
        unavailable = null;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repo) || repo != settings.Ui.SelectedRepo) return null;
        try
        {
            var scope = WorkshopSaveScope.Capture(settings);
            bool native = LauncherSaves.IsCnf(repo);
            string runtime = native ? LauncherSaves.CnfSavesDir :
                LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
            // Catalog templates use "{dataDir}/data" on Windows. Compare separators
            // consistently without resolving relative paths or changing the launch plan.
            static string ForComparison(string path) => Path.TrimEndingDirectorySeparator(path)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            string runtimePath = ForComparison(runtime);
            if (scope.Repo != repo || string.IsNullOrEmpty(runtime) ||
                native != StringComparer.OrdinalIgnoreCase.Equals(runtimePath, ForComparison(LauncherSaves.CnfSavesDir)) ||
                !StringComparer.OrdinalIgnoreCase.Equals(ForComparison(scope.Root), runtimePath)) return null;
            unavailable = new(scope, settings.Ui.SelectedVersion, settings.FindInstalled(repo)?.Version);
            if (LauncherSaves.CloudRunSlots(runtime, ct) is not { } baseline) return null;
            var run = new CloudSaveRun(unavailable, baseline.Player)
            {
                Latest = baseline.Slots.OrderByDescending(s => s.Modified).ThenBy(s => s.SlotNumber).FirstOrDefault(),
            };
            foreach (var slot in baseline.Slots)
            {
                if (slot.Size > LauncherSaves.CloudPackageLimit)
                {
                    if (native) return null; // Never treat an unscanned native destination as empty.
                    continue;
                }
                string hash = Progress(slot, ct);
                run._before.Add(hash);
                if (native && (slot.SlotNumber is not int number || !run._nativeSlots.TryAdd(number, new(slot, hash))))
                    return null;
                if (slot == run.Latest) run.LatestHash = hash;
            }
            if (!run.Matches(settings)) return null;
            unavailable = null;
            return run;
        }
        catch (Exception error) when (ScanFailed(error)) { return null; }
    }

    internal sealed record Change(SaveSlot Slot, string Hash)
    {
        internal bool Matches(Change? other) => other != null && Hash == other.Hash &&
            StringComparer.OrdinalIgnoreCase.Equals(Slot.Dir, other.Slot.Dir) &&
            Slot.Version == other.Slot.Version && Slot.Modified == other.Slot.Modified;

        // The packer validates slot metadata. Bind the actual payload as well,
        // including replacements with the same size, version and timestamp.
        internal byte[] Pack(SaveAccess access, LauncherSettings owner, WorkshopSaveScope scope, CancellationToken ct)
        {
            var bytes = LauncherSaves.PackCloudSave(access, owner, scope, Slot, ct, automatic: true);
            ct.ThrowIfCancellationRequested();
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            using var data = archive.GetEntry(LauncherSaves.CloudDataEntry(Slot))?.Open()
                ?? throw new InvalidDataException("Missing save payload.");
            if (Convert.ToHexString(SHA256.HashData(data)) != Hash) throw new WorkshopSaveChangedException();
            return bytes;
        }
    }

    // A failed transfer can rescan the same launch baseline. Only successful
    // completion consumes the request. An unsafe or incomplete scan is never a skip.
    internal Change? LatestChange(LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Matches(settings) || LauncherSaves.CloudRunSlots(Scope.Root, ct) is not { } after ||
            (_player is not null && !StringComparer.OrdinalIgnoreCase.Equals(_player, after.Player)))
            throw new WorkshopSaveChangedException();
        foreach (var slot in after.Slots.OrderByDescending(s => s.Modified).ThenBy(s => s.SlotNumber))
        {
            if (slot.Size > LauncherSaves.CloudPackageLimit) throw new InvalidDataException("Save too large.");
            string hash = Progress(slot, ct);
            if (!_before.Contains(hash)) return new(slot, hash);
        }
        return null;
    }

    // Compare progress itself, not filesystem times, slot numbers or version counters.
    // A touched file or a copy of pre-launch progress must not consume another backup.
    internal static string Progress(SaveSlot slot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(LauncherSaves.CloudDataPath(slot));
        if (input.Length != slot.Size) throw new InvalidDataException("Save changed during scan.");
        var hash = SHA256.HashData(input);
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash);
    }

    private static bool ScanFailed(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException;
}
