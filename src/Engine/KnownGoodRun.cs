using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI.Engine;

// Store only replayable graphics choices and a display-only Mod inventory. Never
// serialize a LaunchPlan, paths, command lines, user-defined --set or save slots.
internal sealed record KnownGoodRun(string Repo, string Version, string Profile,
    Dictionary<string, string> Graphics, KnownGoodRun.Mod[]? Mods, DateTimeOffset Started, int Seconds)
{
    internal sealed record Mod(string Id, string Name, string Version, bool Enabled);

    internal static bool Qualifies(bool sawWindow, int? exitCode, double? seconds, bool forced, bool safeMode) =>
        sawWindow && exitCode == 0 && seconds is >= 120 and < int.MaxValue && !forced && !safeMode;

    internal static bool ValidText(string? value, int limit) =>
        value is not null && value.Length <= limit && !value.Any(char.IsControl);

    private bool IsValid(string repo) =>
        string.Equals(Repo, repo, StringComparison.OrdinalIgnoreCase) && ValidText(Repo, 256) &&
        ValidText(Version, 128) && ValidText(Profile, 128) && Started != default &&
        Started <= DateTimeOffset.UtcNow.AddMinutes(5) && Seconds >= 120 &&
        Graphics is { Count: <= 64 } && Graphics.All(p => ValidText(p.Key, 64) && ValidText(p.Value, 80)) &&
        (Mods is null || (Mods.Length <= 512 && Mods.All(m => m is not null && ValidText(m.Id, 160)
            && ValidText(m.Name, 128) && ValidText(m.Version, 120))));

    private static string Key(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        name.ToUpperInvariant())));

    private static string FileFor(string root, string repo) =>
        Path.Combine(root, "launch-recovery", Key(repo) + ".json");

    internal static async Task<bool> ProbeAsync(Func<bool> exists, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        bool SafeProbe()
        {
            try { return exists(); }
            catch (Exception) { return false; }
        }
        try
        {
            return await Task.Run(SafeProbe, token).WaitAsync(TimeSpan.FromMilliseconds(300), token)
                .ConfigureAwait(false) && !token.IsCancellationRequested;
        }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    internal static bool Exists(string root, string repo) => File.Exists(FileFor(root, repo));

    internal static KnownGoodRun? Read(string root, string repo)
    {
        string path = FileFor(root, repo);
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is 0 or > 1048576) return null;
        try
        {
            var run = JsonSerializer.Deserialize<KnownGoodRun>(file);
            return run?.IsValid(repo) == true ? run : null;
        }
        catch (JsonException) { return null; }
    }

    // A previous game's delayed exit must not replace a newer known-good launch.
    internal void Save(string root)
    {
        if (!IsValid(Repo)) return;
        string path = FileFor(root, Repo);
        using var gate = new Mutex(false, "LauncherVI.Recovery." + Key(Path.GetFullPath(path)));
        try { if (!gate.WaitOne(TimeSpan.FromSeconds(2))) return; }
        catch (AbandonedMutexException) { /* Acquired after an interrupted writer. */ }
        try
        {
            if (Read(root, Repo) is { } previous && previous.Started >= Started) return;
            LauncherPaths.WriteAllTextAtomic(path, JsonSerializer.Serialize(this));
        }
        finally { gate.ReleaseMutex(); }
    }

    internal IEnumerable<(Mod? Before, Mod? After)> ModChanges(KnownGoodRun current)
    {
        if (Mods is null || current.Mods is null) yield break;
        var before = Mods.DistinctBy(m => m.Id).ToDictionary(m => m.Id);
        var after = current.Mods.DistinctBy(m => m.Id).ToDictionary(m => m.Id);
        foreach (string id in before.Keys.Union(after.Keys).Order(StringComparer.OrdinalIgnoreCase))
        {
            var old = before.GetValueOrDefault(id);
            var next = after.GetValueOrDefault(id);
            if (old?.Enabled != next?.Enabled || old?.Version != next?.Version)
                yield return (old, next);
        }
    }
}
