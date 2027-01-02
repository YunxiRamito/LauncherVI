using CliResult = LauncherVI.UrsaActivatorCli.CliProcessResult;
using Outcome = LauncherVI.UrsaActivation.Outcome;
using Status = LauncherVI.WorkshopActivationClient.Status;

namespace LauncherVI;

// All helpers, licenses and provider replies are synthetic. The runner records
// actions only, so failures cannot echo process arguments or credentials.
internal static class UrsaActivationChecks
{
    private const string Silent = "c5b7420e8ee2b76748980462caf74eeb80aed33c384aa4d3db7867aa77f32f2a";
    private const string Legacy = "a85237b9fef4e47fe8d7997fdd80e1529322e0bcf7a79b441032abb74ca7e96e";
    private const string Token = "URSATOK-ABCDEFGHIJKLMNOP";
    private static readonly CliResult Active = new(0,
        """{"mode":"status","ok":true,"activated":true,"game_dir_activated":true}""", "");
    private static readonly CliResult Inactive = new(6,
        """{"mode":"status","ok":true,"activated":false,"game_dir_activated":false,"cache_activated":false}""", "");

    private static void CheckTriggers(string temp)
    {
        var item = new WorkshopItem("community.ursa", "mod", "mod-pack", "0.6.1", "", "Ursa",
            new Dictionary<string, string>(), new Dictionary<string, string>(), [], [], [], [], null, null, null,
            0, 0, false, "", "") { Pack = new("ursa-v1", [], "ursa") };
        WorkshopInstalledRecord Installation(string version, string layout = "ursa-v1") => new()
        {
            Id = item.Id, Kind = item.Kind, PackLayout = layout, InstalledPath = temp,
            PackComponents = [new("core", version, new string('b', 64), false, [], "", [], Required: true)],
        };
        var single = Installation("0.6.1");
        var multiplayer = Installation("0.9", "ursa-v2");
        var online = item with { Pack = new("ursa-v2", [], "ursa") };
        if (!UrsaActivation.ShouldActivate(item, single, null, null) ||
            !UrsaActivation.ShouldActivate(item, single, Installation("0.6.0"), null) ||
            !UrsaActivation.ShouldActivate(item, single, single, ["core"]) ||
            UrsaActivation.ShouldActivate(item, single, single, null) ||
            UrsaActivation.ShouldActivate(item, single, single, ["car"]) ||
            UrsaActivation.ShouldActivate(online, multiplayer, null, null))
            throw new InvalidOperationException("Unexpected automatic activation trigger");
    }

    internal static async Task RunAsync(string temp)
    {
        CheckTriggers(temp);
        const string complete = "status code issue activate status";
        await Check("legacy", "", Outcome.Unsupported, digest: Legacy);
        await Check("unknown", "", Outcome.Unsupported, digest: new string('e', 64));
        await Check("offline", "status", Outcome.Activated, first: Active, loggedIn: false);
        await Check("cache-restored", "status status", Outcome.Activated, first: Active, restore: true);
        await Check("first-install", complete, Outcome.Activated);
        await Check("log-unavailable", complete, Outcome.Activated, brokenLog: true);
        await Check("recovered", complete, Outcome.Activated, provider: Status.Recovered);
        await Check("unconfirmed", complete, final: Inactive);
        await Check("missing-account", "status", Outcome.IssueFailed, loggedIn: false, issueError: Status.SignIn);
        await Check("limit", "status code issue", Outcome.IssueFailed, provider: Status.DeviceLimit, issueError: Status.DeviceLimit);
        await Check("timeout", "status code issue", Outcome.IssueFailed, provider: Status.Failed, issueError: Status.Failed);
        await Check("cached-after-write-failure", complete + " status", Outcome.Activated, cacheOnly: true, restore: true);
        await Check("write-failure", complete, Outcome.WriteFailed, cacheOnly: true, final: Inactive);
        await Check("invalid-json", "status", first: new(6, "invalid", ""));
        await Check("wrong-command", "status", first: new(6, """{"mode":"activate","ok":true,"activated":false}""", ""));
        await Check("unknown-state", "status", first: new(6, """{"ok":false}""", ""));
        await Check("status-error", "status", first: new(6, """{"ok":false,"activated":false,"error_code":42}""", ""));
        await Check("missing-license", "status", Outcome.WriteFailed,
            first: new(0, """{"ok":true,"activated":true}""", ""));
        var cached = new CliResult(6, """{"ok":true,"activated":false,"cache_activated":true}""", "");
        await Check("cached", "status status", Outcome.WriteFailed, first: cached, final: cached);
        await Check("invalid-code", "status code", invalidCode: true);
        await Check("stale-license", "status code", Outcome.Changed, changeAt: "code");
        await Check("stale-page", "status code issue", Outcome.Changed, changeAt: "issue");
        await Check("sign-out", "status code", Outcome.IssueFailed, signOutAt: "code", issueError: Status.SignIn);
        await Check("switch-account", "status code issue", Outcome.IssueFailed, signOutAt: "issue", issueError: Status.SignIn);
        await Check("cancelled", "status code issue", cancel: true);
        Console.WriteLine("PASS  Ursa silent activation, cache recovery, account and replay guards");

        async Task Check(string name, string expectedSteps, Outcome? expected = null, string digest = Silent,
            CliResult? first = null, CliResult? final = null, bool loggedIn = true, bool restore = false,
            Status provider = Status.Issued, Status? issueError = null, bool cacheOnly = false,
            bool invalidCode = false, string? changeAt = null, string? signOutAt = null, bool cancel = false,
            bool brokenLog = false)
        {
            string directory = Path.Combine(temp, name);
            string license = Path.Combine(directory, "ursa_data", "4s", "ursa_seat.lic");
            Directory.CreateDirectory(Path.GetDirectoryName(license)!);
            if (first == Active && !restore) File.WriteAllBytes(license, [1]);
            const string helper = UrsaLicenseSession.UrsaActivatorName;
            File.WriteAllBytes(Path.Combine(directory, helper), [0]);
            var record = new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "community.ursa", SourceType = "workshop", PackLayout = "ursa-v1",
                InstalledPath = directory, PackTargetPrefix = "", InstallId = Guid.NewGuid().ToString("N"),
                Sha256 = new string('a', 64), Files = [helper], FileHashes = new() { [helper] = digest },
                PackComponents = [new("core", "0.6.1", new string('b', 64), false, [helper], "", [], Required: true)],
            };
            var licenses = new UrsaLicenseSession();
            var steps = new List<string>();
            var diagnostics = new List<string>();
            var trace = new UrsaActivation.Trace(UrsaActivation.Origin.Manual, message =>
            {
                if (brokenLog) throw new IOException("Log unavailable");
                diagnostics.Add(message);
            });
            bool current = true;
            using var cancellation = new CancellationTokenSource();
            Task<CliResult> Run(string file, IEnumerable<string> args, TimeSpan timeout, string? root, CancellationToken token)
            {
                var arguments = args.ToArray();
                if (root != directory || !arguments.Contains("--json") || !arguments.Contains("--silent"))
                    throw new InvalidOperationException("Unexpected silent activation target or output mode");
                switch (arguments[0])
                {
                    case "--status":
                        var status = steps.Count == 0 ? first ?? Inactive : final ?? Active;
                        if (arguments.Contains("--sync-cache") != (steps.Count == 0 || cacheOnly && steps[^1] == "activate"))
                            throw new InvalidOperationException("Unexpected cache write during status check");
                        if (status == Active && restore && !File.Exists(license))
                            File.WriteAllBytes(license, [1]);
                        steps.Add("status");
                        return Task.FromResult(status);
                    case "--print-rescue-code":
                        steps.Add("code");
                        if (signOutAt == "code") loggedIn = false;
                        if (changeAt == "code") File.WriteAllBytes(license, [2]);
                        return Task.FromResult(new CliResult(0, invalidCode
                            ? """{"ok":true,"rescue_code":"invalid"}"""
                            : """{"ok":true,"rescue_code":"URSA-TEST-ABCD"}""", ""));
                    case "--activate":
                        steps.Add("activate");
                        if (!arguments.Contains(Token))
                            throw new InvalidOperationException("Expected silent token activation");
                        if (cacheOnly)
                            return Task.FromResult(new CliResult(5,
                                """{"ok":false,"error_code":"ERR_PERMISSION_DENIED","cache_saved":true}""", ""));
                        File.WriteAllBytes(license, [3]);
                        return Task.FromResult(new CliResult(0, """{"ok":true,"activated":true}""", ""));
                    default:
                        throw new InvalidOperationException("Unexpected Ursa command");
                }
            }
            Task<WorkshopActivationClient.Result> Issue(string code, CancellationToken token)
            {
                steps.Add("issue");
                if (code != "URSA-TEST-ABCD") throw new InvalidOperationException("Unexpected device code");
                if (signOutAt == "issue") loggedIn = false;
                if (changeAt == "issue") current = false;
                if (cancel) cancellation.Cancel();
                return Task.FromResult(new WorkshopActivationClient.Result(provider,
                    provider is Status.Issued or Status.Recovered ? Token : null));
            }

            bool success = false;
            try
            {
                var result = await UrsaActivation.RunVerifiedAsync(record, licenses, () => current, () => loggedIn,
                    Issue, cancellation.Token, Run, trace);
                success = result.State == Outcome.Activated;
                if (cancel || (expected.HasValue ? result.State != expected : success) ||
                    issueError.HasValue && result.IssueStatus != issueError)
                    throw new InvalidOperationException($"Unexpected Ursa outcome for {name}: {result.State}");
            }
            catch (OperationCanceledException) when (cancel && cancellation.IsCancellationRequested) { }
            if (diagnostics.Any(line => line.Contains(Token) || line.Contains("URSA-TEST-ABCD") ||
                    line.Contains(directory) || line.Contains(helper) || line.Contains("ERR_PERMISSION_DENIED") ||
                    !line.StartsWith("Ursa activation source=Manual stage=", StringComparison.Ordinal)) ||
                name == "first-install" && !diagnostics.Select(line => line.Split(' ')[3]).SequenceEqual(
                    ["stage=Status", "stage=DeviceCode", "stage=Issue", "stage=Activate", "stage=Verify"]) ||
                name == "limit" && !diagnostics.Any(line => line.EndsWith("issue=DeviceLimit", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Unexpected Ursa diagnostics for {name}");
            if (string.Join(" ", steps) != expectedSteps ||
                (licenses.PackLicenseLabel(record, "en") == "Activated") != success)
                throw new InvalidOperationException($"Unexpected Ursa sequence or cached result for {name}: {string.Join(" ", steps)}");
        }
    }
}
