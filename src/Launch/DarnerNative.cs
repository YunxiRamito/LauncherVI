using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

// Darner's outer process prepares the installation, then watches only the first
// seconds of play. Neither its window nor its exit is evidence of a game session.
internal sealed class DarnerNative
{
    private readonly string _entry;
    private readonly string _game;
    private readonly bool _dualMode;
    private readonly Func<Dictionary<int, int>?> _parents;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private volatile bool _classic;
    private volatile bool _renewing;
    private readonly TaskCompletionSource _spawned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal string Directory { get; }
    internal int? ParentPid { get; private set; }
    internal bool ReplacingWrapper { get; private set; }

    private DarnerNative(string entry, bool dualMode, Func<Dictionary<int, int>?> parents)
    {
        _entry = Path.GetFullPath(entry);
        Directory = Path.GetDirectoryName(_entry)!;
        _game = Path.Combine(Directory, "native", "darner.exe");
        _dualMode = dualMode;
        _parents = parents;
    }

    internal static DarnerNative? Create(string repo, string version, LaunchPlan plan,
        Func<Dictionary<int, int>?> parents)
    {
        if (!repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(plan.Exe) ||
            !Path.GetFileName(plan.Exe).Equals("darner.exe", StringComparison.OrdinalIgnoreCase) ||
            plan.Args is not ["run", ..] || !plan.Args.Contains("--execute") ||
            !LauncherVersionNames.TryParse(version, out var release) || release.Date < new DateTime(2026, 12, 24))
            return null;
        bool dual = release.Date == new DateTime(2026, 12, 24);
        // Until build 4 only a bare double click could enter Native. The launcher's
        // run command always used Classic, with no fallback message to observe.
        if (dual)
        {
            if (release.Ordinal < 4 || plan.Args.Count != 3 ||
                (plan.Args[1] == "--execute" ? plan.Args[2] : plan.Args[1]).StartsWith('-') ||
                string.Equals(plan.Env.GetValueOrDefault("DARNER_ENGINE")?.Trim(), "classic", StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return new(plan.Exe, dual, parents);
    }

    // Output only accelerates the probe. Never use a printed path to open a file
    // or attach to a process without independently proving its identity.
    internal void ObserveText(string line)
    {
        if (!line.StartsWith("native ", StringComparison.Ordinal)) return;
        var message = line.AsSpan(7).Trim();
        if (_dualMode && message.StartsWith("not used: ") && message.EndsWith("the game starts the classic way"))
            _classic = true;
        else if (message.SequenceEqual("the new darner.exe begins in this one's place"))
            _renewing = true;
        else if (message.Equals(_game, StringComparison.OrdinalIgnoreCase))
            _spawned.TrySetResult();
    }

    internal bool Matches(string? path, int parent, int expectedParent, long created, long start, long? end,
        bool replacement = false) =>
        parent == expectedParent && parent > 0 && start > 0 && created >= start && !(created > end) &&
        string.Equals(path, replacement ? _entry : _game, StringComparison.OrdinalIgnoreCase);

    // The wrapper may already be gone at the next poll. Its original process handle
    // pins the parent and supplies both endpoints of the child's allowed birth time.
    private Process? Find(Process wrapper, long start, bool replacement)
    {
        var parents = _parents();
        if (parents is null) return null;
        foreach (var (pid, parent) in parents)
        {
            if (parent != wrapper.Id || pid == parent) continue;
            Process? child = null;
            try
            {
                child = Process.GetProcessById(pid);
                // Pin this exact process before inspecting its timestamps and image.
                _ = child.SafeHandle;
                long created = child.StartTime.ToUniversalTime().Ticks;
                if (child.HasExited || !Matches(child.MainModule?.FileName, parent, wrapper.Id,
                    created, start, wrapper.HasExited ? wrapper.ExitTime.ToUniversalTime().Ticks : null, replacement))
                    continue;
                // Revalidate the relation after opening the handle (PID reuse).
                if (_parents()?.GetValueOrDefault(pid) != wrapper.Id || child.HasExited) continue;
                var owned = child;
                child = null;
                return owned;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or Win32Exception)
            {
                // A short-lived compiler or updater may be gone already.
            }
            finally { child?.Dispose(); }
        }
        return null;
    }

    internal Task<Process?> ObserveAsync(Process wrapper, CancellationToken token, TimeSpan? timeout = null) =>
        Task.Run<Process?>(async () =>
        {
            ReplacingWrapper = false;
            long start = wrapper.StartTime.ToUniversalTime().Ticks;
            while (_elapsed.Elapsed < (timeout ?? TimeSpan.FromMinutes(30)))
            {
                token.ThrowIfCancellationRequested();
                if (_classic) return wrapper;
                bool exited = wrapper.HasExited;
                if (Find(wrapper, start, false) is { } game)
                {
                    ParentPid = wrapper.Id;
                    return game;
                }
                if (exited)
                {
                    // stdout can arrive just after exit. Only an explicit self-update
                    // may transfer preparation to a second copy of the outer image.
                    if (!_renewing && !_classic) await Task.Delay(150, token).ConfigureAwait(false);
                    if (_classic) return wrapper;
                    if (_renewing && Find(wrapper, start, true) is { } renewed)
                    {
                        _renewing = false;
                        ReplacingWrapper = true;
                        return renewed;
                    }
                    return null;
                }
                if (_spawned.Task.IsCompleted)
                    await Task.Delay(200, token).ConfigureAwait(false);
                else
                    await Task.WhenAny(_spawned.Task, Task.Delay(1000, token)).ConfigureAwait(false);
            }
            return null;
        }, token);
}
