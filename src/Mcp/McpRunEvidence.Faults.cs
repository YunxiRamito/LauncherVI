using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

internal static partial class McpRunEvidence
{
    // Keep the process identity local and ephemeral. The launcher supplies a deferred
    // LauncherNativeFault query. Remembering an exit never queries the Windows log.
    internal readonly record struct NativeReading(string Status, string? Module = null, string? Offset = null);
    private sealed record ExitProbe(string Repo, string? Build, DateTimeOffset Ended, int Code, int ProcessId,
        Func<CancellationToken, Task<NativeReading>> Find);
    private static readonly Queue<ExitProbe> Probes = new();

    internal static void RememberNative(string repo, string? version, DateTimeOffset ended, int exitCode,
        Func<CancellationToken, Task<NativeReading>> query, int processId = 0)
    {
        lock (Probes)
        {
            if (Probes.Count >= 8) Probes.Dequeue();
            Probes.Enqueue(new(repo, version, ended, exitCode, processId, query));
        }
    }

    private sealed record Fault(string Source, uint Code, string Module, ulong OffsetValue, bool ProcessMatched)
    {
        internal string Offset => $"0x{OffsetValue:X}";
        internal JsonObject ToJson() => new()
        {
            ["source"] = Source, ["code"] = $"0x{Code:X8}", ["module"] = Module, ["offset"] = Offset,
            ["kind"] = Source == "port_log" ? "first_chance" : "unhandled",
            ["processMatched"] = ProcessMatched,
        };

        internal static Fault? Create(string source, uint code, string module, string offset, bool processMatched)
        {
            if (module.Length is < 5 or > 80 || McpGameRunDiagnostics.Sensitive(module) ||
                !Regex.IsMatch(module, @"\A[a-z0-9][a-z0-9_-]*(?:\.[a-z0-9_-]+)*(?:\.dll|\.exe|-image)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ||
                offset.Length is < 3 or > 18 || !offset.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(offset.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed))
                return null;
            return new(source, code, module.ToLowerInvariant(), parsed, processMatched);
        }
    }

    private static Fault? FaultFor(PersonalRunHistory history, PersonalRun run, string directory,
        CancellationToken cancellation, out string state, out string nativeStatus)
    {
        state = nativeStatus = "not_checked";
        cancellation.ThrowIfCancellationRequested();
        if (run.Forced || run.ExitCode is 0 or unchecked((int)0xC000013A)) return null;
        if (run.Build is null || run.Build.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        { state = "insufficient_evidence"; return null; }
        ExitProbe? probe;
        lock (Probes)
            probe = Probes.LastOrDefault(p => p.Ended == run.Ended && p.Code == run.ExitCode &&
                p.Build == run.Build && run.SameRepo(p.Repo));

        uint code = unchecked((uint)run.ExitCode);
        if (probe is not null)
        {
            try
            {
                var native = probe.Find(cancellation).WaitAsync(TimeSpan.FromSeconds(1.2), cancellation).GetAwaiter().GetResult();
                if (native is { Status: "confirmed", Module: { } module, Offset: { } offset } &&
                    Fault.Create("windows_application_error", code, module, offset, true) is { } exact)
                {
                    state = nativeStatus = "confirmed";
                    return exact;
                }
                nativeStatus = native.Status is "denied" or "timeout" or "unavailable" or "not_checked" or "not_found"
                    ? native.Status : "failed";
            }
            catch (Exception e) when (ReadFailure(e) || e is TimeoutException)
            { nativeStatus = e is TimeoutException ? "timeout" : FailureCode(e) == "access_denied" ? "denied" : "failed"; }
            state = nativeStatus switch
            {
                "unavailable" or "timeout" => "insufficient_evidence",
                "denied" or "failed" => nativeStatus,
                _ => "not_checked"
            };
        }

        if (run.Seconds is not { } duration) return null;
        long end = run.Ended.ToUnixTimeSeconds();
        // PersonalRun.Seconds drops fractions. Limit appended records to the end of
        // this run and discard ambiguous overlaps, even if their exit codes agree.
        long start = end - duration - 1;
        long earliest = Math.Max(start, end - 15);
        bool overlaps = history.Runs.Any(other => other.Id != run.Id &&
            other.Ended.ToUnixTimeSeconds() >= earliest &&
            other.Ended.ToUnixTimeSeconds() - (other.Seconds ?? 0) - 1 <= end);
        if (overlaps && probe is not { ProcessId: > 0 })
        { state = "insufficient_evidence"; return null; }

        try
        {
            using var root = OpenRoot(directory);
            int remaining = 8;
            bool partial = false;
            var found = new HashSet<Fault>();
            void Titles(Node parent)
            {
                var (names, truncated) = Enumerate(parent, 256, cancellation);
                partial |= truncated;
                foreach (string title in names.Where(s => s.Length == 8 && s.All(Uri.IsHexDigit)))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (--remaining < 0) { partial = true; return; }
                    using var dir = Open(parent, title, directoryOnly: true, missingOk: true);
                    if (dir is null) continue;
                    using var log = Open(dir, "crashes.log", read: true, missingOk: true);
                    if (log is null) continue;
                    string tail = ReadTail(log, 128 * 1024, cancellation);
                    partial |= log.Length > 128 * 1024;
                    ParseLog(tail, earliest, end, probe?.ProcessId ?? 0, code, found, cancellation);
                }
            }

            Titles(root.Directory);
            using var data = Open(root.Directory, "data", directoryOnly: true, missingOk: true);
            if (data is not null) Titles(data);
            if (found.Count == 1)
            {
                var candidate = found.Single();
                // Historical records deliberately do not persist the PID. Matching
                // time and code alone is a lead and must not confirm the module.
                state = candidate.ProcessMatched ? "confirmed" : "insufficient_evidence";
                return candidate;
            }
            if (found.Count > 1 || overlaps)
            { state = "insufficient_evidence"; return null; }

            // A first-chance exception can be handled. It is never a confirmed crash
            // location. Only a new, per-run log with the expected port prefix qualifies.
            using var logs = Open(root.Directory, "logs", directoryOnly: true, missingOk: true);
            if (logs is not null)
            {
                var (names, truncated) = Enumerate(logs, 256, cancellation);
                partial |= truncated;
                string prefix = run.Repo[(run.Repo.LastIndexOf('/') + 1)..] + "-play-";
                long endFileTime = run.Ended.UtcTicks - DateTime.FromFileTimeUtc(0).Ticks;
                long startFileTime = endFileTime - (duration + 1L) * TimeSpan.TicksPerSecond;
                int files = 0;
                foreach (string name in names.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    s.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && McpLocalPath.SafeName(s)))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++files > 64) { partial = true; break; }
                    using var log = Open(logs, name, read: true, missingOk: true);
                    if (log is null || log.Created < startFileTime ||
                        log.LastWritten < log.Created || log.LastWritten > endFileTime)
                        continue;
                    if (--remaining < 0) { partial = true; break; }
                    ParseLog(ReadTail(log, 128 * 1024, cancellation), start, end, 0, code, found, cancellation, port: true);
                    partial |= log.Length > 128 * 1024;
                }
            }
            if (found.Count > 0 || partial)
            {
                state = "insufficient_evidence";
                return found.Count == 1 && !partial ? found.Single() : null;
            }
            if (state == "not_checked") state = "not_found";
        }
        catch (Exception e) when (ReadFailure(e))
        { state = FailureCode(e) == "access_denied" ? "denied" : "failed"; }
        return null;
    }

    private static readonly Regex Header = new(
        @"\Aunix time ([0-9]{1,12}),\s*process ([0-9]{1,10})\s*\z", RegexOptions.CultureInvariant);
    private static readonly Regex ExceptionLine = new(
        @"\b(unhandled|first-chance) exception 0x([0-9a-f]{1,8}) at ([A-Za-z0-9_.-]{1,80})\+(0x[0-9a-f]{1,16})(?:\s|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static void ParseLog(string text, long start, long end, int processId, uint code,
        HashSet<Fault> found, CancellationToken cancellation, bool port = false)
    {
        bool eligible = port;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!port && line.StartsWith("unix time", StringComparison.Ordinal))
            {
                var header = Header.Match(line);
                eligible = header.Success && long.TryParse(header.Groups[1].Value, out long stamp) &&
                    stamp >= start && stamp <= end && int.TryParse(header.Groups[2].Value, out int pid) &&
                    pid > 0 && (processId <= 0 || processId == pid);
                continue;
            }
            if (!eligible || line.Length > 1024) continue;
            var match = ExceptionLine.Match(line);
            if (match.Success && match.Groups[1].Value.Equals(port ? "first-chance" : "unhandled", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(match.Groups[2].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var observed) &&
                observed == code && Fault.Create(port ? "port_log" : "game_crashes_log", code,
                    match.Groups[3].Value, match.Groups[4].Value, !port && processId > 0) is { } fault) found.Add(fault);
        }
    }
}
