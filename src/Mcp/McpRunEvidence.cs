using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

// All tool arguments select recorded runs, never files. Keep the same match across
// crash evidence, comparisons, directory checks and settings verification.
internal static partial class McpRunEvidence
{
    private sealed record Filter(string? Repo, string? Build, Guid? Id, DateTimeOffset? Ended, long Precision);

    internal static bool TryResolve(JsonObject args, CancellationToken cancellation,
        [NotNullWhen(true)] out PersonalRun? run, out string reason)
    {
        cancellation.ThrowIfCancellationRequested();
        run = null;
        reason = "invalid_arguments";
        if (Parse(args) is not { } filter) return false;
        try
        {
            var history = ReadHistory(LauncherPaths.DataDir, cancellation);
            return Resolve(history, filter, out run, out reason);
        }
        catch (Exception error) when (ReadFailure(error))
        {
            reason = FailureCode(error);
            return false;
        }
    }

    internal static JsonObject Inspect(string name, JsonObject args, CancellationToken cancellation) =>
        InspectAt(name, args, null, cancellation);

    // Tests inject an isolated root here. No model argument ever resolves to it.
    internal static JsonObject InspectAt(string name, JsonObject args, string? root, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (name is not ("get_crash_evidence" or "compare_game_runs" or "get_recent_changes") ||
            Parse(args) is not { } filter) return Unavailable("invalid_arguments");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            root ??= LauncherPaths.DataDir;
            return InspectSnapshot(name, filter, ReadHistory(root, budget.Token), root, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return Unavailable("timeout"); }
        catch (Exception error) when (ReadFailure(error)) { return Unavailable(FailureCode(error)); }
    }

    internal static JsonObject Recent(CancellationToken cancellation) => RecentAt(null, cancellation);

    internal static JsonObject RecentAt(string? root, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            root ??= LauncherPaths.DataDir;
            var history = ReadHistory(root, budget.Token);
            string state = history.Runs.Length == 0 ? "not_checked" : "insufficient_evidence";
            string nativeStatus = "not_checked";
            var fault = Resolve(history, new(null, null, null, null, 1), out var latest, out _)
                ? FaultFor(history, latest, root, budget.Token, out state, out nativeStatus) : null;
            budget.Token.ThrowIfCancellationRequested();
            string? summary = fault is null || state != "confirmed" ? null : $"{fault.Module}+{fault.Offset}";
            var response = McpGameRunDiagnostics.Build(history, summary, DateTimeOffset.UtcNow,
                fault?.Source ?? "none-for-this-run");
            response["faultStatus"] = state;
            response["nativeStatus"] = nativeStatus;
            response["fault"] = fault?.ToJson();
            return response;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return Unavailable("timeout"); }
        catch (Exception error) when (ReadFailure(error)) { return Unavailable(FailureCode(error)); }
    }

    private static JsonObject InspectSnapshot(string name, Filter filter, PersonalRunHistory history,
        string root, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Resolve(history, filter, out var run, out string reason)) return Unavailable(reason);
        var result = new JsonObject
        {
            ["ok"] = true, ["available"] = true, ["status"] = "confirmed",
            ["run"] = McpGameRunDiagnostics.ProjectRun(run),
            ["match"] = filter.Id.HasValue ? "run_id" : filter.Ended.HasValue ? "exit_time" : "latest_matching",
        };
        switch (name)
        {
            case "get_crash_evidence":
                var fault = FaultFor(history, run, root, cancellation, out string state, out string nativeStatus);
                result["faultStatus"] = state;
                result["nativeStatus"] = nativeStatus;
                result["fault"] = fault?.ToJson();
                result["hint"] = "A process result alone does not prove a displayed frame or plugin use. Without processMatched a location is only a time/code lead. Even a confirmed module does not establish the cause.";
                break;
            case "compare_game_runs":
                Compare(history, run, result);
                break;
            case "get_recent_changes":
                Changes(history, run, root, result, cancellation);
                break;
            default: return Unavailable("invalid_arguments");
        }
        cancellation.ThrowIfCancellationRequested();
        return result;
    }

    private static Filter? Parse(JsonObject args)
    {
        if (args.Count > 4 || args.Any(x => x.Key is not ("repo" or "version" or "occurredAt" or "runId") ||
            x.Value is not JsonValue value || !value.TryGetValue<string>(out var s) || s is not { Length: > 0 and <= 160 }))
            return null;
        string? repo = args["repo"]?.GetValue<string>();
        string? build = args["version"]?.GetValue<string>();
        if (repo is not null && (McpGameRunDiagnostics.Label(repo, repository: true) is null ||
            repo.Split('/').Any(part => part == ".")) ||
            build is not null && McpGameRunDiagnostics.Label(build) is null) return null;
        Guid? id = null;
        if (args["runId"]?.GetValue<string>() is { } rawId)
        {
            if (!Guid.TryParseExact(rawId, "N", out var parsed) && !Guid.TryParseExact(rawId, "D", out parsed) ||
                parsed == Guid.Empty) return null;
            id = parsed;
        }
        DateTimeOffset? ended = null;
        long precision = 1;
        if (args["occurredAt"]?.GetValue<string>() is { } stamp)
        {
            if (!Timestamp(stamp, out var dt, out precision)) return null;
            ended = dt;
        }
        return new(repo, build, id, ended, precision);
    }

    private static bool Timestamp(string? text, out DateTimeOffset when, out long precision)
    {
        when = default;
        precision = TimeSpan.TicksPerSecond;
        if (text is not { Length: >= 20 and <= 33 }) return false;
        var match = Regex.Match(text,
            @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.([0-9]{1,7}))?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
            RegexOptions.CultureInvariant);
        if (!match.Success || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
            return false;
        for (int i = 0; i < match.Groups[1].Length; i++) precision /= 10;
        return true;
    }

    private static bool Resolve(PersonalRunHistory history, Filter filter,
        [NotNullWhen(true)] out PersonalRun? run, out string reason)
    {
        run = null;
        reason = "no_matching_run";
        // A second-precision user timestamp may cover multiple quick retries.
        // Never use the closest other run or the currently selected installation.
        var matches = history.Runs.Where(r =>
            (filter.Repo is null || r.SameRepo(filter.Repo)) &&
            (filter.Build is null || r.Build == filter.Build) &&
            (!filter.Id.HasValue || r.Id == filter.Id) &&
            (!filter.Ended.HasValue || r.Ended.UtcTicks / filter.Precision == filter.Ended.Value.UtcTicks / filter.Precision))
            .OrderByDescending(r => r.Ended).Take(2).ToArray();
        if (matches.Length == 0) return false;
        if (matches.Length > 1 && (filter.Ended.HasValue || filter.Id.HasValue || matches[0].Ended == matches[1].Ended))
        { reason = "ambiguous_run"; return false; }
        if (McpGameRunDiagnostics.Label(matches[0].Repo, repository: true) is null ||
            matches[0].Build is { } build && McpGameRunDiagnostics.Label(build) is null)
        { reason = "invalid_run_label"; return false; }
        run = matches[0];
        reason = "";
        return true;
    }

    private static JsonObject Unavailable(string reason)
    {
        string status = reason switch
        {
            "no_matching_run" => "not_found",
            "ambiguous_run" or "invalid_run_label" => "insufficient_evidence",
            "access_denied" => "denied",
            _ => "failed"
        };
        bool ok = status is "not_found" or "insufficient_evidence";
        var result = new JsonObject { ["ok"] = ok, ["available"] = false, ["status"] = status, ["reason"] = reason };
        if (!ok) result["error"] = reason;
        return result;
    }

    private static bool ReadFailure(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or McpFileFault or JsonException or RegexMatchTimeoutException;

    private static string FailureCode(Exception e) => e is UnauthorizedAccessException or McpFileFault { Code: "access_denied" }
        ? "access_denied" : "run_history_unavailable";

    private static Chain OpenRoot(string directory)
    {
        var path = McpLocalPath.Parse(directory.TrimEnd('\\'));
        if (path.Parts.Length < 2 || McpLauncherFilePolicy.IsBroadRoot(path) || McpLauncherFilePolicy.ProtectedPaths().Blocks(path))
            throw new McpFileFault("access_denied", "Data directory is unavailable.");
        return new Chain(path, path.Parts.Length);
    }

    internal static PersonalRunHistory ReadHistory(string directory, CancellationToken cancellation)
    {
        using var root = OpenRoot(directory);
        using var file = Open(root.Directory, "run-history.json", read: true, missingOk: true);
        if (file is null) return PersonalRunHistory.Empty;
        using var stream = new FileStream(file.Handle, FileAccess.Read);
        var history = PersonalRunHistory.ReadSnapshot(stream);
        cancellation.ThrowIfCancellationRequested();
        if (history.Runs.Any(r => r.Ended == default) ||
            history.Runs.DistinctBy(r => r.Id).Count() != history.Runs.Length)
            throw new InvalidDataException("Unreliable run identity");
        return history;
    }

    private static string ReadTail(Node file, int limit, CancellationToken cancellation)
    {
        int count = (int)Math.Min(limit, file.Length);
        byte[] data = new byte[count];
        for (int at = 0; at < count;)
        {
            cancellation.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(file.Handle, data.AsSpan(at), file.Length - count + at);
            if (read == 0) throw new IOException("File changed during read.");
            at += read;
        }
        string text = Encoding.UTF8.GetString(data);
        if (file.Length <= count) return text.TrimStart('\uFEFF');
        int newline = text.IndexOf('\n');
        return newline < 0 ? string.Empty : text[(newline + 1)..];
    }
}
