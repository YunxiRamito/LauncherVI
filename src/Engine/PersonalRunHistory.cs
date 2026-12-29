using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI.Engine;

// No command lines, paths, account IDs, device identifiers or log text belong in this file.
internal sealed record PersonalMetrics(double? Fps, double? Presented, double? Low,
    double? Vram, double? Memory, double? Stutter, double? Early, double? Late,
    string? Resolution, string? Upscaler, string? FrameGeneration, int? SamplingSeconds);

internal sealed record PersonalRun(Guid Id, string Repo, string? Build, DateTimeOffset Ended,
    int? Seconds, int ExitCode, bool Forced, bool BeforeWindow, PersonalMetrics? Metrics)
{
    internal bool Normal => ExitCode == 0 && !Forced && !BeforeWindow;
    internal bool SameRepo(string repo) => string.Equals(Repo, repo, StringComparison.OrdinalIgnoreCase);
}

internal sealed record ReportBookmark(string Repo, string? Build);

internal sealed record PersonalRunHistory(int Schema, PersonalRun[] Runs, ReportBookmark[] Bookmarks)
{
    internal const int Limit = 48;
    internal const int FavoriteLimit = 24;
    internal static readonly PersonalRunHistory Empty = new(1, [], []);

    internal PersonalRunHistory Append(PersonalRun run) =>
        this with { Runs = Runs.Where(x => x.Id != run.Id).Prepend(run)
            .OrderByDescending(x => x.Ended).Take(Limit).ToArray() };

    // Metrics can arrive after the user clears the history. Never resurrect a removed record.
    internal PersonalRunHistory WithMetrics(Guid id, PersonalMetrics metrics) =>
        this with { Runs = Runs.Select(x => x.Id == id ? x with { Metrics = metrics } : x).ToArray() };

    internal PersonalRunHistory SetBookmark(ReportBookmark item, bool wanted)
    {
        var rest = Bookmarks.Where(x => x != item);
        if (wanted && !Bookmarks.Contains(item) && Bookmarks.Length >= FavoriteLimit)
            throw new InvalidOperationException("Bookmark limit");
        return this with { Bookmarks = (wanted ? rest.Prepend(item) : rest).ToArray() };
    }

    internal double? LastMeasuredFps(string repo, string? build = null) => Runs.FirstOrDefault(x =>
        x.Normal && x.Seconds >= 30 && x.SameRepo(repo) && (build is null || x.Build == build) &&
        x.Metrics?.Fps is > 0 && x.Metrics.Presented is null)?.Metrics?.Fps;

    internal static bool ValidLabel(string? text) => text is { Length: > 0 and <= 160 }
        && !text.Any(char.IsControl) && !text.Contains('\\') && !text.Contains(':');

    private static void Validate(PersonalRunHistory? history)
    {
        if (history is not { Schema: 1, Runs.Length: <= Limit, Bookmarks.Length: <= FavoriteLimit } ||
            history.Runs.Any(x => x is null || x.Id == Guid.Empty || !ValidLabel(x.Repo) ||
                x.Build is not null && !ValidLabel(x.Build) || x.Seconds < 0) ||
            history.Bookmarks.Any(x => x is null || !ValidLabel(x.Repo) || x.Build is not null && !ValidLabel(x.Build)))
            throw new InvalidDataException("Invalid personal report history");
    }

    // A read-only diagnostic can pin an existing file handle without reopening a path.
    // Keep size and schema checks identical to the personal reports page.
    internal static PersonalRunHistory ReadSnapshot(Stream input)
    {
        if (input.Length > 1_048_576) throw new InvalidDataException("Unexpected report file size");
        var history = JsonSerializer.Deserialize<PersonalRunHistory>(input) ?? throw new InvalidDataException();
        Validate(history);
        return history;
    }

    // All filesystem work is invoked off the UI thread. Serialize read-modify-write across
    // instances so a game exiting in one window cannot overwrite another window's bookmarks.
    internal static PersonalRunHistory ReadOrUpdate(string file, Func<PersonalRunHistory, PersonalRunHistory>? edit)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToUpperInvariant())));
        using var gate = new Mutex(false, @"Global\LauncherVI.Reports." + key);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("Report history busy");
        }
        catch (AbandonedMutexException) { }
        try
        {
            PersonalRunHistory current;
            try
            {
                using var input = File.OpenRead(file);
                current = ReadSnapshot(input);
            }
            catch (FileNotFoundException) { current = Empty; }
            catch (DirectoryNotFoundException) { current = Empty; }
            if (edit is null) return current;
            var updated = edit(current);
            Validate(updated);
            if (updated != current) LauncherPaths.WriteAllTextAtomic(file, JsonSerializer.Serialize(updated));
            return updated;
        }
        finally { gate.ReleaseMutex(); }
    }
}
