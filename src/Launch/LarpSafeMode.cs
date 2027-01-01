using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using LauncherVI.Engine;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI;

// Larp v1.4-rc.3, apps/larp/src/safe_mode.rs and crates/larp-core/src/config.rs.
// The game executable after "run" owns the marker, not the port executable.
internal static class LarpSafeMode
{
    internal static bool IsBanner(string line)
    {
        const string source = "larp::safe_mode:";
        int prefix = line.LastIndexOf(source, StringComparison.Ordinal);
        return (prefix < 0 ? line : line[(prefix + source.Length)..]).Trim() is
            "SAFE MODE: crash-recovery overrides for this run only" or
            "SAFE MODE (strict): crash-recovery overrides for this run only";
    }

    internal enum Choice { Automatic, Safe, NormalOnce, Cancel }

    internal delegate Task<Choice> Prompt(Func<bool> current, CancellationToken token);

    internal static async Task<Choice> ChooseAsync(LaunchPlan plan, Func<bool> current, Prompt prompt,
        CancellationToken token, Func<LaunchPlan, bool>? inspect = null)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) return Choice.Cancel;
        bool matches = await Task.Run(() => (inspect ?? HasMatchingMarker)(plan), token).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (!current()) return Choice.Cancel;
        if (!matches) return Choice.Automatic;
        var choice = await prompt(current, token);
        token.ThrowIfCancellationRequested();
        return current() ? choice : Choice.Cancel;
    }

    // Never mutate the plan used for retries. Keep automatic crash recovery's usual
    // budgets: an explicit LARP_SAFE_MODE=1 would additionally reduce those budgets.
    internal static Dictionary<string, string> EnvironmentFor(LaunchPlan plan, Choice choice)
    {
        if (choice == Choice.Cancel) throw new OperationCanceledException();
        if (choice == Choice.Automatic || ExplicitlySafe(plan)) return plan.Env;
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in plan.Env) environment[pair.Key] = pair.Value;
        environment["LARP_SAFE_MODE"] = choice == Choice.NormalOnce ? "0" : "";
        return environment;
    }

    private static string? Value(LaunchPlan plan, string name)
    {
        // Match ProcessStartInfo.Environment on Windows, including a per-launch override
        // of an inherited value. Never enumerate the rest of the parent environment.
        foreach (var pair in plan.Env.Reverse())
            if (name.Equals(pair.Key, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return Environment.GetEnvironmentVariable(name);
    }

    internal static bool ExplicitlySafe(LaunchPlan plan) =>
        plan.Args.TakeWhile(arg => arg != "--").Any(arg => arg is "--safe" or "--safe-strict") ||
        Enabled(Value(plan, "LARP_SAFE_MODE")) || Enabled(Value(plan, "LARP_SAFE_STRICT"));

    private static bool Enabled(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "on" or "true" or "yes";

    internal static bool HasMatchingMarker(LaunchPlan plan)
    {
        if (!string.Equals(Path.GetFileName(plan.Exe), "larp.exe", StringComparison.OrdinalIgnoreCase) ||
            ExplicitlySafe(plan)) return false;
        var args = plan.Args.TakeWhile(arg => arg != "--").ToList();
        int run = args.IndexOf("run");
        if (run < 0 || !args.Contains("--execute")) return false;
        string? exe = args.Skip(run + 1).FirstOrDefault(arg =>
            !arg.StartsWith('-') && arg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (exe is null) return false;

        try
        {
            string root = Path.GetFullPath(plan.Workdir);
            string cache = Unquote(Value(plan, "LARP_CACHE_DIR"));
            if (cache.Length == 0)
            {
                string game = Unquote(Value(plan, "LARP_GAME_DIR"));
                string? local = Value(plan, "LOCALAPPDATA");
                cache = Path.Combine(!string.IsNullOrEmpty(local) && Path.IsPathFullyQualified(local)
                    ? local : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "larp", "cache");
                if (game.Length > 0 && Directory.Exists(Path.GetFullPath(game, root)))
                {
                    var dir = new DirectoryInfo(Path.GetFullPath(game, root));
                    var resolved = dir.ResolveLinkTarget(true) ?? dir;
                    if (Path.GetDirectoryName(resolved.FullName) is not null)
                        cache = Path.TrimEndingDirectorySeparator(resolved.FullName) + ".larp-cache";
                }
            }
            string marker = Path.Combine(Path.GetFullPath(cache, root), "safe-mode.marker");
            if (!File.Exists(marker)) return false;
            using var source = File.OpenRead(marker);
            if (source.Length is not (> 0 and <= 131072)) return false;
            var bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            using var gameFile = File.OpenHandle(Path.GetFullPath(exe, root), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var path = new StringBuilder(32768);
            uint count = GetFinalPathNameByHandleW(gameFile, path, (uint)path.Capacity, 0);
            if (count == 0 || count >= path.Capacity) return false;
            return Matches(new UTF8Encoding(false, true).GetString(bytes), path.ToString(),
                RandomAccess.GetLength(gameFile), File.GetLastWriteTimeUtc(gameFile));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // Leave all files untouched. The port remains authoritative when inspection fails.
            return false;
        }
    }

    private static string Unquote(string? value) => value?.Trim().Trim('"').Trim() ?? "";

    internal static bool Matches(string text, string canonicalPath, long bytes, DateTime modifiedUtc)
    {
        using var reader = new StringReader(text);
        if (reader.ReadLine() != "larp-safe-mode-marker=1") return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            int split = line.IndexOf('=');
            if (split <= 0 || !fields.TryAdd(line[..split], line[(split + 1)..])) return false;
        }
        if (fields.Count != 3 || !fields.TryGetValue("path", out var path) ||
            !fields.TryGetValue("size", out var size) || !fields.TryGetValue("modified", out var modified) ||
            path != canonicalPath || !ulong.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length != (ulong)bytes) return false;
        long ticks = modifiedUtc.Ticks - DateTime.UnixEpoch.Ticks;
        return ticks < 0 ? modified == "none"
            : UInt128.TryParse(modified, NumberStyles.None, CultureInfo.InvariantCulture, out var ns)
                && ns == (UInt128)ticks * 100;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
