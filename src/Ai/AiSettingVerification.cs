using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// Only the last confirmed edit in this local account scope. No paths, arguments or raw settings.
internal static class AiSettingVerification
{
    internal sealed record Receipt(string Scope, Guid ConversationId, string Repo, string Version, string Profile,
        string Kind, string Key, string Before, string After, DateTimeOffset SavedAt);

    // The path is fixed by the drawer, never supplied by tool arguments. An old receipt must
    // stop being eligible before the new write, even if readback or subsequent encryption fails.
    internal sealed class ReceiptStore(string path, string scope)
    {
        private static readonly object Gate = new();
        private string Invalid => path + ".invalid";

        internal void Invalidate()
        {
            lock (Gate)
            {
                try { Remove(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A reader can prevent replacement on Windows. A zero-length marker
                    // still lets the confirmed edit proceed without reviving the old result.
                    if (!File.Exists(Invalid))
                        using (new FileStream(Invalid, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                }
            }
        }

        private void Remove()
        {
            try
            {
                File.Delete(path);
                File.Delete(Invalid);
            }
            catch (DirectoryNotFoundException) { }
        }

        internal void Save(Receipt receipt, Action<string, string> atomicWrite)
        {
            lock (Gate)
            {
                if (receipt.Scope != scope || receipt.ConversationId == Guid.Empty) throw new InvalidDataException();
                string encrypted = LauncherAiSecretStore.ProtectToBase64(JsonSerializer.Serialize(receipt));
                if (encrypted.Length is 0 or > 16384) throw new InvalidDataException();
                atomicWrite(path, encrypted);
                File.Delete(Invalid);
            }
        }

        internal Receipt? Read(Guid conversationId)
        {
            lock (Gate)
            {
                if (File.Exists(Invalid)) return null;
                var row = Load();
                return Current(row) && row!.ConversationId == conversationId ? row : null;
            }
        }

        private bool Current(Receipt? row) => row != null && row.Scope == scope &&
            row.ConversationId != Guid.Empty && row.SavedAt <= DateTimeOffset.UtcNow &&
            row.SavedAt >= DateTimeOffset.UtcNow.AddDays(-7);

        // Called on scope activation and explicit conversation deletion, never by a read-only tool.
        internal void Clean(Guid? deleted = null)
        {
            lock (Gate)
            {
                var row = File.Exists(Invalid) ? null : Load();
                if (!Current(row) || row!.ConversationId == deleted) Remove();
            }
        }

        private Receipt? Load()
        {
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length is <= 0 or > 16384) return null;
                byte[] bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                string json = LauncherAiSecretStore.UnprotectFromBase64(System.Text.Encoding.UTF8.GetString(bytes));
                return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<Receipt>(json);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            { return null; }
        }
    }

    internal sealed record Run(Guid Id, string Repo, string? Version, DateTimeOffset Ended,
        int? Seconds, int ExitCode, bool Forced, bool BeforeWindow, string? Resolution);

    internal static void Advertise(JsonArray tools)
    {
        foreach (var name in new[] { "inspect_effective_settings", "verify_setting_effect" })
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = (name == "inspect_effective_settings"
                    ? "Read supported launch profile values for the selected installed build. Stored/default values are not runtime observations."
                    : "Check the most recent confirmed game option edit (same conversation, last 7 days) against disk and completed same-build runs. A normal exit does not prove a fix.") +
                    " Optional repo/version must match selection. runId or occurredAt identifies a baseline crash or a specific retest.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["repo"] = Text(160), ["version"] = Text(160),
                        ["runId"] = Text(36), ["occurredAt"] = Text(48)
                    }
                }
            });
        static JsonObject Text(int limit) => new() { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = limit };
    }

    internal static bool ValidArgs(JsonObject args) => args.All(pair =>
        pair.Key is "repo" or "version" or "runId" or "occurredAt" &&
        pair.Value is JsonValue value && value.TryGetValue<string>(out var s) &&
        !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl) &&
        s.Length <= (pair.Key switch { "runId" => 36, "occurredAt" => 48, _ => 160 }));

    internal static bool ReadBackMatches(string expected, string? readBack) =>
        readBack != null && string.Equals(expected, readBack, StringComparison.OrdinalIgnoreCase);

    // Only window/output dimensions are an observation. Upscaler and frame generation labels
    // in personal reports may have been inferred from launch arguments.
    private static string? Dimensions(string? value)
    {
        if (value is not { Length: >= 5 and <= 11 }) return null;
        var parts = value.ToLowerInvariant().Split('x');
        return parts.Length == 2 && parts.All(p => p.Length is >= 2 and <= 5 && p.All(char.IsAsciiDigit)
            && p[0] != '0') ? string.Join("x", parts) : null;
    }

    private static object? Evidence(Run? run) => run == null ? null : new
    {
        runId = run.Id.ToString("N"), endedAt = run.Ended, seconds = run.Seconds,
        exitCode = $"0x{run.ExitCode:X8}", forced = run.Forced, beforeWindow = run.BeforeWindow,
        observedResolution = Dimensions(run.Resolution)
    };

    internal static object Compare(Receipt change, string? readBack, IEnumerable<Run> history,
        Guid? selected, DateTimeOffset now, bool historyAvailable = true)
    {
        var runs = history.Where(r => r.Ended <= now && r.Repo.Equals(change.Repo, StringComparison.OrdinalIgnoreCase)
            && r.Version == change.Version).OrderByDescending(r => r.Ended).ToArray();
        var baseline = runs.FirstOrDefault(r => r.Ended < change.SavedAt);
        // Seconds is truncated, so leave one second of uncertainty around the start time.
        bool AfterSave(Run r) => r.Seconds is >= 0 && (r.Ended - change.SavedAt).TotalSeconds > r.Seconds.Value + 1d;
        var retest = runs.FirstOrDefault(AfterSave);
        string? unavailable = historyAvailable ? null : "run_history_unavailable";
        if (historyAvailable && selected.HasValue)
        {
            var match = runs.FirstOrDefault(r => r.Id == selected.Value);
            if (match == null) unavailable = "run_not_matched";
            else if (match.Ended < change.SavedAt) baseline = match;
            else if (AfterSave(match)) retest = match;
            else unavailable = "run_start_unconfirmed";
            if (unavailable != null) baseline = retest = null;
        }
        bool matches = ReadBackMatches(change.After, readBack);
        string? expected = change.Kind == "graphics" && change.Key is "resolution" or "output"
            ? Dimensions(change.After) : null;
        string? observed = expected == null ? null : Dimensions(retest?.Resolution);
        string runtimeEffect = !matches ? (readBack == null ? "readback_unavailable" : "setting_changed") :
            observed == null ? "unconfirmed" : observed == expected ? "output_matches" : "output_differs";
        string faultVerification = unavailable ?? (retest == null ? "no_confirmed_retest" :
            retest.Forced ? "forced_stop" : retest.BeforeWindow ? "exited_before_window" :
            retest.ExitCode == 0 ? "normal_exit_only" :
            baseline is { Forced: false } && baseline.ExitCode == retest.ExitCode ? "same_exit_code" : "error_exit");
        return new
        {
            status = "checked", saved = true, savedAt = change.SavedAt, repo = change.Repo, version = change.Version,
            key = change.Key, before = change.Before, after = change.After, readBack, matchesSavedValue = matches, observed, runtimeEffect,
            baseline = Evidence(baseline), retest = Evidence(retest), faultVerification, fixConfirmed = false
        };
    }
}
