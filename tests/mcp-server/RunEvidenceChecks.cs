using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Mcp;

internal static class RunEvidenceChecks
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    internal static void Run()
    {
        const string Crash = "get_crash_evidence", Compare = "compare_game_runs", Changes = "get_recent_changes";
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        string root = Directory.CreateTempSubdirectory("launcher-run-evidence-").FullName;
        string file = Path.Combine(root, "run-history.json");
        DateTimeOffset now = new(2026, 12, 22, 4, 5, 6, 235, TimeSpan.Zero);
        const int Code = unchecked((int)0xC0000005);
        var run = new PersonalRun(Guid.NewGuid(), "owner/Darner", "1.0.0-deluxe", now, 54, Code, false, false,
            new(41, null, 20, 6, 7, 2, 42, 36, "1920x1080", "fsr", null, 45));
        var reference = run with { Id = Guid.NewGuid(), Ended = now.AddMinutes(-12), ExitCode = 0,
            Seconds = 223, Metrics = run.Metrics! with { Fps = null, Presented = 90, Upscaler = "dlss" } };
        var previous = reference with { Id = Guid.NewGuid(), Ended = now.AddMinutes(-3), Build = "1.0.0" };
        var later = run with { Id = Guid.NewGuid(), Ended = now.AddMinutes(20), ExitCode = 0 };
        var history = PersonalRunHistory.Empty.Append(reference).Append(previous).Append(later).Append(run)
            .Append(reference with { Id = Guid.NewGuid(), Ended = now.AddMinutes(-7), Forced = true })
            .Append(reference with { Id = Guid.NewGuid(), Ended = now.AddMinutes(-6), BeforeWindow = true });
        var target = new JsonObject { ["repo"] = run.Repo, ["version"] = run.Build,
            ["occurredAt"] = now.ToOffset(TimeSpan.FromHours(8)).ToString("O", CultureInfo.InvariantCulture) };
        JsonObject Read(string name, JsonObject? args = null) => McpRunEvidence.InspectAt(name, args ?? target, root, default);
        void Store(PersonalRunHistory value) => File.WriteAllText(file, JsonSerializer.Serialize(value));
        try
        {
            Check((string?)Read(Crash)["status"] == "not_found" && !File.Exists(file), "No history is not a normal exit or a write");
            foreach (var args in new JsonObject[]
            {
                new() { ["path"] = root }, new() { ["repo"] = "../wrong" }, new() { ["version"] = "g:/secret" },
                new() { ["runId"] = "0" }, new() { ["repo"] = 7 }, new() { ["version"] = null },
                new() { ["occurredAt"] = "2026-12-22T04:05:06" }, new() { ["occurredAt"] = "yesterday" }
            })
                Check((string?)Read(Crash, args)["error"] == "invalid_arguments", "Unsafe selectors must not read a different run");
            Store(history);
            string initial = File.ReadAllText(file);
            var result = Read(Crash);
            Check((string?)result["run"]?["runId"] == run.Id.ToString("N") &&
                (string?)result["run"]?["phase"] == "exited_with_error" && (string?)result["faultStatus"] == "not_found",
                "Use exact time, repository and version despite a later successful run");
            Check((string?)Read(Crash, new())["run"]?["runId"] == later.Id.ToString("N"), "Explicitly unfiltered reads use newest exit");
            var byId = new JsonObject { ["runId"] = run.Id.ToString("D") };
            Check((string?)Read(Crash, byId)["run"]?["exitCodeHex"] == "0xC0000005", "Run identity and unsigned exit code");
            byId["version"] = "1.0.0";
            Check((bool?)Read(Crash, byId)["available"] == false, "Conflicting selectors do not fall back to another version");

            var comparison = Read(Compare);
            Check((string?)comparison["reference"]?["runId"] == reference.Id.ToString("N"),
                "Reference ignores newer runs, other builds, forced stops and exits before a window");
            var fields = comparison["differences"]!.AsArray().Select(d => (string?)d?["field"]).ToArray();
            Check(fields.Contains("upscaler") && fields.Contains("exitCodeHex") && !fields.Contains("fps") && !fields.Contains("presentedFps"),
                "Compare only measured pairs, never inferred frame rates");
            Check((string?)Read(Compare, new() { ["runId"] = reference.Id.ToString("N") })["status"] == "insufficient_evidence",
                "No same-build history remains unknown");

            string title = Directory.CreateDirectory(Path.Combine(root, "12345678")).FullName;
            string crash = Path.Combine(title, "crashes.log");
            string Block(long stamp, string location, string code = "0xc0000005", int pid = 8177) =>
                $"unix time {stamp}, process {pid}\nlarp: unhandled exception {code} at {location}\n";
            long end = now.ToUnixTimeSeconds();
            File.WriteAllText(crash, Block(end - 150, "stale.dll+0x111") + Block(end, "larp-image.dll+0xA0F") +
                Block(end + 1, "future.dll+0x222"));
            var fault = Read(Crash)["fault"];
            Check((string?)fault?["module"] == "larp-image.dll" && (string?)fault?["offset"] == "0xA0F" &&
                !fault!.ToJsonString().Contains("8177", StringComparison.Ordinal), "Only matching timestamp and module, no process ID");
            Check((bool?)fault?["processMatched"] == false && (string?)Read(Crash)["faultStatus"] == "insufficient_evidence",
                "Time and code alone cannot confirm an historical fault belongs to this process");
            File.WriteAllText(crash, Block(end, "wrong.dll+0x1", "0x80000003") + Block(end, @"G:\user\private.dll+0x2") +
                Block(end, "ghp_PRIVATE.dll+0x3") + Block(end, "secret.dll+0x4") + Block(end + 1, "other.dll+0x5"));
            Check(Read(Crash)["fault"] is null, "Reject code mismatch, paths, credentials and later exceptions");
            File.WriteAllText(crash, Block(end, "a.dll+0x1") + Block(end, "b.dll+0x2", pid: 321));
            Check((string?)Read(Crash)["faultStatus"] == "insufficient_evidence", "Conflicting modules are not assigned to this run");
            int callbacks = 0;
            McpRunEvidence.RememberNative(run.Repo, run.Build, now, Code, _ =>
            {
                callbacks++;
                return Task.FromResult(new McpRunEvidence.NativeReading("not_found"));
            }, 8177);
            Check(callbacks == 0 && (string?)Read(Crash)["fault"]?["module"] == "a.dll" && callbacks == 1 &&
                (string?)Read(Crash)["faultStatus"] == "confirmed",
                "Deferred lookup and process correlation disambiguate simultaneous logs");
            McpRunEvidence.RememberNative(run.Repo, run.Build, now, Code,
                _ => Task.FromResult(new McpRunEvidence.NativeReading("confirmed", "ntdll.dll", "0xCFA")), 8177);
            Check((string?)Read(Crash)["fault"]?["source"] == "windows_application_error" &&
                Read(Crash, new())["fault"] is null, "A matched system event cannot attach to a later run");
            var recent = McpRunEvidence.RecentAt(root, default);
            Check(recent["latestRun"]?["evidence"] is null && recent["fault"] is null &&
                (string?)recent["nativeStatus"] == "not_checked" &&
                (string?)recent["latestRun"]?["runId"] == later.Id.ToString("N"), "Recent diagnostics do not borrow an earlier fault");
            File.WriteAllText(crash, "");
            foreach (string status in new[] { "unavailable", "denied", "failed", "timeout", "not_found" })
            {
                McpRunEvidence.RememberNative(run.Repo, run.Build, now, Code,
                    _ => Task.FromResult(new McpRunEvidence.NativeReading(status)), 8177);
                var sample = Read(Crash);
                Check((string?)sample["nativeStatus"] == status && ((string?)sample["faultStatus"] == "not_found") == (status == "not_found"),
                    $"Event query state {status} is distinct from a complete empty query");
            }

            string logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
            var local = now.AddMinutes(-2).LocalDateTime;
            string Line(DateTime when, string content) => when.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + " [INFO ] [workshop] " + content + "\r\n";
            string logPath = Path.Combine(logs, "launcher.log");
            File.WriteAllText(logPath, Line(local, $"Enabled mod private_name in {run.Repo}") +
                Line(local, $"Deployed mod private_name (v1, layout=root, proxy=True, 3 files) -> {run.Repo} ({root})") +
                Line(local, "Enabled mod test in another/repo") + Line(local.AddMinutes(5), $"Disabled mod test in {run.Repo} (2 dlls)"));
            var builds = new[] { new { repo = run.Repo, version = run.Build, directory = root, fileName = "private_app.exe",
                buildId = "private_build", installedAt = now.AddMinutes(-4) } };
            File.WriteAllText(Path.Combine(root, "launcher-builds.json"), JsonSerializer.Serialize(builds));
            using (var writer = File.Open(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                var timeline = Read(Changes);
                var changes = timeline["changes"]!.AsArray();
                Check((bool?)timeline["partial"] == true, "A short session log does not prove coverage of earlier changes");
                var kinds = changes.Select(c => (string?)c?["kind"]).ToArray();
                Check(kinds.Contains("build_registered") && kinds.Contains("observed_build_difference") && kinds.Contains("upscaler_label"),
                    "Deployment, build differences and recorded settings are distinguished");
                Check(kinds.Count(k => k == "mod_enabled") == 1 && kinds.Contains("mod_deployed") && !kinds.Contains("mod_disabled"),
                    "Workshop event window and repository filter respect active log writer");
                Check(!changes.ToJsonString().Contains("private_", StringComparison.Ordinal) &&
                    !changes.ToJsonString().Contains("launcher-run-evidence", StringComparison.Ordinal), "No IDs or local paths in changes");
            }
            Check(File.ReadAllText(file) == initial, "Read-only tools leave personal reports unchanged");
            var port = run with { Id = Guid.NewGuid(), Ended = now.AddHours(3) };
            Store(history.Append(port));
            string portLog = Path.Combine(logs, "darner-play-test.log");
            File.WriteAllText(portLog, "Darner: first-chance exception 0xc0000005 at darner-image-abcd.dll+0x7b619c (read 0x0)\n");
            File.SetCreationTimeUtc(portLog, port.Ended.AddSeconds(-44).UtcDateTime);
            File.SetLastWriteTimeUtc(portLog, port.Ended.AddSeconds(-3).UtcDateTime);
            var lead = McpRunEvidence.RecentAt(root, default);
            Check((string?)lead["fault"]?["kind"] == "first_chance" && (string?)lead["faultStatus"] == "insufficient_evidence" &&
                lead["latestRun"]?["evidence"] is null, "First-chance exception is not a confirmed crash point");
            File.SetLastWriteTimeUtc(portLog, port.Ended.AddSeconds(1).UtcDateTime);
            Check(Read(Crash, new())["fault"] is null, "Never read a port log written after the target exit");
            File.SetCreationTimeUtc(portLog, port.Ended.AddHours(-1).UtcDateTime);
            File.SetLastWriteTimeUtc(portLog, port.Ended.AddSeconds(-3).UtcDateTime);
            Check(Read(Crash, new())["fault"] is null, "A touched old port log cannot be used as a per-run record");
            Check(McpGameRunDiagnostics.Build(history, @"G:\private\secret.dll+0xDEAD", now)["latestRun"]?["evidence"] is null,
                "Raw paths are rejected at the output boundary");
            Store(history.Append(run with { Id = Guid.NewGuid(), Ended = now.AddMilliseconds(2) }));
            var coarse = new JsonObject { ["occurredAt"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) };
            Check((string?)Read(Crash, coarse)["reason"] == "ambiguous_run" && Read(Crash)["run"] is not null,
                "A second-resolution timestamp cannot pick a rapid retry while precise timestamps can");
            Store(history.Append(run with { Id = Guid.NewGuid(), Ended = now.AddHours(1), Metrics = run.Metrics! with { Upscaler = "token_private" } }));
            Check(!Read(Crash, new()).ToJsonString().Contains("token_private", StringComparison.Ordinal),
                "Corrupt untrusted metric labels are discarded");
            File.WriteAllText(file, """{"invalid":true}""");
            Check((string?)Read(Crash)["status"] == "failed", "Corrupt history cannot be presented as no crashes");
            Store(history with { Runs = [run, run with { Ended = now.AddSeconds(3) }] });
            Check((string?)Read(Crash)["status"] == "failed", "Duplicate local run IDs cannot identify a process");
            Store(history);
            string alias = Path.Combine(root, "private-history.json");
            Check(CreateHardLinkW(alias, file, IntPtr.Zero), "Prepare NTFS hard-link fixture");
            Check((string?)Read(Crash)["status"] == "failed" && File.ReadAllText(alias) == initial,
                "Reject redirected history without altering the other link");
            File.Delete(alias);
            try
            {
                McpRunEvidence.InspectAt(Crash, target, root, new CancellationToken(true));
                throw new InvalidOperationException("Cancellation ignored");
            }
            catch (OperationCanceledException) { checks++; }
            Console.WriteLine($"Run evidence checks passed ({checks}).");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
