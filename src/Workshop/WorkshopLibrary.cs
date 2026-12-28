using System.IO;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>Device-only catalog keys. No search terms, file paths, account information or artwork.</summary>
internal sealed record WorkshopLibrary(HashSet<string> Favorites, List<string> Recent, int Version = 1)
{
    private const int HistoryLimit = 50;
    private const int SizeLimit = 256 * 1024;
    internal static WorkshopLibrary Empty => new([], []);

    internal static WorkshopLibrary Read(string file)
    {
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > SizeLimit) throw new InvalidDataException();
            var state = JsonSerializer.Deserialize<WorkshopLibrary>(input);
            if (state is not { Version: 1, Favorites: not null, Recent: not null } ||
                state.Recent.Count > HistoryLimit ||
                state.Favorites.Concat(state.Recent).Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException();
            return state;
        }
        catch (FileNotFoundException) { return Empty; }
        catch (DirectoryNotFoundException) { return Empty; }
    }

    internal enum Change { Visit, Add, Remove, ClearRecent }

    // Re-read while holding the writer lease. A second launcher may have changed another favorite.
    internal static WorkshopLibrary Update(string file, Change change, string key)
    {
        using var gate = new Mutex(false, @"Local\LauncherVI.WorkshopLibrary.v1");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException();
        }
        catch (AbandonedMutexException) { }
        try
        {
            var state = Read(file);
            if (change != Change.ClearRecent) ArgumentException.ThrowIfNullOrWhiteSpace(key);
            switch (change)
            {
                case Change.Visit:
                    if (state.Recent.FirstOrDefault() == key) return state;
                    state.Recent.Remove(key);
                    state.Recent.Insert(0, key);
                    if (state.Recent.Count > HistoryLimit) state.Recent.RemoveAt(HistoryLimit);
                    break;
                case Change.Add: state.Favorites.Add(key); break;
                case Change.Remove: state.Favorites.Remove(key); break;
                case Change.ClearRecent: state.Recent.Clear(); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
            var json = JsonSerializer.Serialize(state);
            if (Encoding.UTF8.GetByteCount(json) > SizeLimit) throw new InvalidDataException();
            LauncherPaths.WriteAllTextAtomic(file, json);
            return state;
        }
        finally { gate.ReleaseMutex(); }
    }
}
