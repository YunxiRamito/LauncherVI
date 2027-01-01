using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class SessionChecks
{
    internal static async Task RunAsync(MultiplayerListing listing, Action<bool, string> check)
    {
        string scratch = Directory.CreateTempSubdirectory("multiplayer-page-").FullName;
        try
        {
            LauncherPaths.DataDir = scratch;
            var repo = listing.Repos[0];
            string exe = Path.Combine(scratch, "fixture.exe");
            var installed = new InstalledPort(repo, "v1", scratch, exe);
            var settings = new LauncherSettings { Port = installed };
            var selection = new LaunchSelection("TrustNo1/Darner", "unrelated");
            var lifetime = new ModuleLifetime();
            var network = new WindowNetwork();
            var ports = new LauncherPortOperation();
            var setup = new MultiplayerSetup(new(() => settings), new(), ports, new(), network, () => selection, () => false);
            string status = "approved";
            int connects = 0, submitted = 0, notices = 0, handoffs = 0, prompts = 0;
            MultiplayerListing[] directory = [listing];
            int generation = 0, accessRequests = 0, signIns = 0;
            bool authenticated = true;
            bool busy = false, changeDuringConnect = false, changeDuringSave = false;
            MultiplayerEnvironmentResult? changedComponents = null;
            MultiplayerLogin Login()
            {
                int captured = generation;
                return new(() => authenticated && generation == captured ? "fixture" : null);
            }

            static byte[] Json(object obj) => JsonSerializer.SerializeToUtf8Bytes(obj, MultiplayerListing.Json);
            LauncherData.Respond = request =>
            {
                switch (request.RequestUri!.Segments.Last())
                {
                    case "servers": return Json(new { schemaVersion = 1, servers = directory });
                    case "access":
                        accessRequests++;
                        return Json(new { serverId = request.RequestUri!.Segments[^2].TrimEnd('/'), status });
                    case "apply": submitted++; throw new InvalidOperationException("stale account submitted answers");
                    case "connect":
                        connects++;
                        if (changeDuringConnect) generation++;
                        if (changedComponents is not null) MultiplayerEnvironment.Observed = changedComponents;
                        return Json(new { id = listing.Id, address = "fixture.invalid:4455", protocol = 11,
                            builds = new[] { 214 }, ticket = "ephemeral", expiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds() });
                    default: throw new InvalidOperationException("Unknown request");
                }
            };

            MultiplayerLaunch? launch = null;
            var page = new MultiplayerSession(lifetime, network, Login, setup, new(
                () => busy, () => "en", () => { }, _ => { }, _ => notices++, () => { if (changeDuringSave) generation++; },
                _ => { signIns++; authenticated = true; return Task.CompletedTask; },
                (_, _, apply, _, _) => Task.FromResult(apply),
                (_, _, _) => { generation++; return Task.FromResult<string[]?>(["answer"]); },
                (_, _) => throw new InvalidOperationException("Unexpected trust prompt"),
                (_, local, _) =>
                {
                    check(local, "Ursa installation must use local build 214");
                    prompts++;
                    settings.Port = installed with { BuildCommit = "replaced-during-install" };
                    return Task.FromResult<MultiplayerSource?>(new("unused.zip"));
                },
                request => { handoffs++; launch = request; return Task.CompletedTask; }));
            Task Join() => page.RunAsync("join", page.JoinAsync, () => { });
            page.Enter();
            await lifetime.Latest;
            check(page.Labels().Action == "join" && page.ClientRepository == repo && page.PrimaryLabel == "join" &&
                page.PrimaryEnabled, "The server repo overrides the single-player selection");

            async Task ShowAsync(MultiplayerListing item)
            {
                directory = [item];
                await page.RefreshAsync(page.PageToken);
            }
            authenticated = false;
            foreach (var (state, label) in new[] { ("offline", "serverOffline"), ("maintenance", "maintenance"),
                ("paused", "maintenance"), ("scheduled", "maintenance"), ("full", "join") })
            {
                await ShowAsync(listing with { State = state });
                check(page.PrimaryLabel == label && !page.PrimaryEnabled && page.Labels().Status == state,
                    "Non-joinable state takes precedence over sign-in: " + state);
            }
            await ShowAsync(listing with { Access = "public" });
            await page.SignInAsync(page.PageToken);
            check(page.PrimaryLabel == "join" && page.PrimaryEnabled && signIns == 0, "Public servers never require sign-in");
            await ShowAsync(listing with { Access = "login" });
            check(page.PrimaryLabel == "signIn" && page.PrimaryEnabled, "Account-only server requires sign-in");
            await ShowAsync(listing);
            check(page.PrimaryLabel == "signIn" && page.PrimaryEnabled, "Whitelist server requires sign-in");
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.SixMMissing);
            await page.RunAsync("signIn", page.SignInAsync, () => { });
            check(signIns == 1 && page.PrimaryLabel == "game" && page.Labels().Action == "install" &&
                handoffs == 0 && prompts == 0 && accessRequests == 0, "Sign-in rechecks the client without auto-joining");
            foreach (var (issue, action, label) in new[]
            {
                (MultiplayerEnvironmentIssue.BuildMismatch, "switch", "switch"),
                (MultiplayerEnvironmentIssue.UrsaMissing, "workshop", "game"),
                (MultiplayerEnvironmentIssue.UrsaInvalid, "workshop", "switch"),
                (MultiplayerEnvironmentIssue.LegacyConflict, "workshop", "switch"),
                (MultiplayerEnvironmentIssue.SixMInvalid, "retry", "switch")
            })
            {
                MultiplayerEnvironment.Observed = new(issue);
                await ShowAsync(listing);
                check(page.PrimaryLabel == label && page.Labels().Action == action && page.PrimaryEnabled,
                    "Use the correct repair path for " + issue);
                var repair = page.CaptureClientAction();
                check(action == "workshop"
                    ? repair?.Repo == repo && repair.Target == LaunchTarget.From(installed) && repair.Current()
                    : repair is null, "Only workshop repairs may capture an installed target: " + issue);
            }
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.None, 214);
            const string tequila = "recompdev/tequila";
            await ShowAsync(listing with { Repos = ["fork/unknown", tequila, repo] });
            check(page.ClientRepository == repo && page.PrimaryLabel == "join", "Use an installed supported alternative");
            await ShowAsync(listing with { Repos = ["fork/unknown", tequila, "TrustNo1/Darner"] });
            check(page.PrimaryLabel == "game" && page.Labels().Action == "game" && page.ClientRepository == tequila &&
                page.ClientCurrent(tequila) && !page.ClientCurrent(repo), "Download the first supported repo in server order");
            var download = page.CaptureClientAction() ?? throw new InvalidOperationException("Missing download intent");
            check(download.Repo == tequila && download.Target is null && download.Current(), "Capture the missing repository");
            settings.Port = installed with { Repo = tequila };
            check(!page.ClientCurrent(tequila) && page.CaptureClientAction() is null, "A stale probe cannot start another download");
            busy = true;
            await page.RunAsync("deploy", _ =>
            {
                check(page.Working && download.Current(), "Registration and busy flags do not invalidate accepted deployment");
                return Task.CompletedTask;
            }, () => { });
            busy = false;
            settings.Port = installed;
            generation++;
            check(!download.Current(), "A replacement login cancels a restricted download");
            await ShowAsync(listing with { Access = "public", Repos = [tequila] });
            var open = page.CaptureClientAction()!;
            generation++;
            check(open.Current(), "Public downloads do not depend on account state");
            using var replacement = new CancellationTokenSource();
            network.NetworkToken = replacement.Token;
            check(!open.Current(), "A route change cancels a download");
            var earlier = page.CaptureClientAction()!;
            await ShowAsync(listing with { Access = "public", Repos = [tequila] });
            check(!earlier.Current(), "A fresh listing with the same server ID invalidates the old intent");
            var leaving = page.CaptureClientAction()!;
            page.Leave();
            check(!leaving.Current() && page.CaptureClientAction() is null, "Leaving the page cancels client actions");
            page.Enter();
            await lifetime.Latest;
            await ShowAsync(listing with { Repos = ["fork/unknown"] });
            check(page.ClientRepository is null && !page.PrimaryEnabled, "Untrusted repos cannot fall back to a local port");
            await ShowAsync(listing);
            check(!page.ClientCurrent(tequila), "An earlier server cannot start a download");

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = page.RunAsync("hold", _ => gate.Task, () => { });
            await Join();
            check(page.Working && !page.PrimaryEnabled && handoffs == 0, "cannot reenter a pending operation");
            gate.SetResult();
            await first;
            busy = true;
            await Join();
            busy = false;
            check(handoffs == 0 && notices == 1 && !page.Working, "running game blocks handoff");
            status = "none";
            await Join();
            check(submitted == 0 && handoffs == 0 && notices == 2, "changed login cannot submit or join");
            status = "approved";
            await Join();
            selection = new("recompdev/tequila", "different");
            check(handoffs == 1 && connects == 0 && launch!.Matches(repo, "", installed), "join defers endpoint resolution");
            page.Leave();
            check(!launch!.Matches(repo, "v2", installed) && !launch.Matches(repo, "", installed with { BuildCommit = "new" }),
                "same directory with a different deployment is stale");
            check(await launch.ResolveAsync(exe + ".other", () => true, default) == null && connects == 0,
                "never resolve for another executable");
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.None, 215);
            check(await launch.ResolveAsync(exe, () => true, default) == null && connects == 0,
                "a changed local build aborts before contacting the server");
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.None, 214);
            check(await launch.ResolveAsync(exe, () => true, default) is { Address: "fixture.invalid:4455" } && connects == 1,
                "accepted handoff survives page navigation");
            await launch.RecordAsync();
            var history = File.ReadAllText(Path.Combine(scratch, "multiplayer-servers.json"));
            check(history.Contains("@ursa") && !history.Contains("fixture.invalid") && !history.Contains("ephemeral"),
                "history stores only the directory key");
            foreach (var changed in new[] { new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.SixMMissing),
                new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.None, 215) })
            {
                int connectsBeforeChange = connects;
                changedComponents = changed;
                check(await launch.ResolveAsync(exe, () => true, default) == null && connects == connectsBeforeChange + 1,
                    "components removed or replaced while connecting invalidate the handoff");
                MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.None, 214);
            }
            changedComponents = null;
            changeDuringConnect = true;
            check(await launch.ResolveAsync(exe, () => true, default) == null && !launch.Matches(repo, "", installed),
                "a late authorization change invalidates handoff");
            changeDuringConnect = false;

            page.Enter();
            await lifetime.Latest;
            await Join();
            using var route = new CancellationTokenSource();
            network.NetworkToken = route.Token;
            check(!launch!.Matches(repo, "", installed), "route replacement invalidates an accepted join");
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.SixMMissing);
            await page.RefreshAsync(page.PageToken);
            await Join();
            check(prompts == 1 && !ports.IsBusy && !page.Working && handoffs == 2 && !File.Exists(Path.Combine(scratch, ".launcher-sixm.lock")),
                "replacing the deployment inside package selection cannot install");
            settings.Port = installed;
            page.Leave();
            await Join();
            check(handoffs == 2 && !page.PrimaryEnabled && !page.ClientCurrent(repo), "closed page refuses requests");

            selection = new(repo, "");
            MultiplayerEnvironment.Observed = new(MultiplayerEnvironmentIssue.None, 214);
            directory = [listing, listing with { Id = "community", RequiredPacks = [] }];
            page.Enter();
            await lifetime.Latest;
            var community = page.Snapshot.Servers.Single(s => !s.IsOfficial);
            check(await page.SelectAsync(community, page.PageToken) && page.Selected(community.Key),
                "explicit explorer selection persists before joining");
            var historyPath = Path.Combine(scratch, "multiplayer-servers.json");
            string selected = File.ReadAllText(historyPath);
            var official = page.Snapshot.Servers.Single(s => s.IsOfficial);
            int before = accessRequests;
            await page.ShowAccessAsync(official, page.PageToken);
            check(accessRequests == before + 1 && page.Selected(community.Key) && handoffs == 2 && submitted == 0,
                "opening another row's application cannot change the selection or authorize a join");
            await page.RefreshAsync(page.PageToken);
            await page.ShowAccessAsync(official, page.PageToken);
            check(accessRequests == before + 1 && !await page.SelectAsync(official, page.PageToken),
                "a stale row with the same key cannot request access or replace the current selection");

            page.SelectView(official: true);
            await lifetime.Latest;
            check(page.Target.IsOfficial && page.Snapshot.Current.Key == community.Key &&
                File.ReadAllText(historyPath) == selected, "opening the official view preserves the saved explorer row");
            await page.ShowAccessAsync(page.Snapshot.Current, page.PageToken);
            check(accessRequests == before + 1, "the official view cannot apply for an unrelated explorer row");
            int previousNotices = notices;
            LauncherPaths.DataDir = Path.Combine(scratch, "missing");
            try { await Join(); }
            finally { LauncherPaths.DataDir = scratch; }
            check(notices == previousNotices + 1 && handoffs == 2 && page.Snapshot.Current.Key == community.Key &&
                accessRequests == before + 1 && File.ReadAllText(historyPath) == selected,
                "failed persistence blocks the official handoff and access request");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            MultiplayerEnvironment.OnInspect = (ursa, _) =>
            {
                if (!ursa) return new(MultiplayerEnvironmentIssue.None, 214);
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                return new(MultiplayerEnvironmentIssue.SixMInvalid);
            };
            page.Recheck();
            var staleInspection = lifetime.Latest;
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
                page.SelectView(official: false);
                await lifetime.Latest;
            }
            finally
            {
                release.Set();
                await staleInspection;
                MultiplayerEnvironment.OnInspect = null;
            }
            check(page.Selected(community.Key) && page.Result?.IsReady == true,
                "late results from the official view cannot overwrite an explorer recheck");
            page.SelectView(official: true);
            await lifetime.Latest;
            changeDuringSave = true;
            await Join();
            changeDuringSave = false;
            check(page.Selected("@ursa") && handoffs == 2 && accessRequests == before + 1,
                "a saved choice cannot auto-join under a replacement login");
            directory = [directory[1]];
            await page.RefreshAsync(page.PageToken);
            await Join();
            check(page.Target == MultiplayerServer.Empty && page.Labels().Status == "notListed" && handoffs == 2,
                "an absent official server cannot fall back to the first directory row");

            var ready = new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.None, 214);
            var extra = new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.ExtraMods, 214);
            MultiplayerEnvironment.Observed = extra;
            MultiplayerEnvironment.OnInspect = (ursa, fairPlay) => ursa && fairPlay ? MultiplayerEnvironment.Observed : ready;
            try
            {
                directory = [listing];
                await page.RefreshAsync(page.PageToken);
                check(page.Labels().Action == "join", "Ursa does not opt in implicitly");
                directory = [listing with { UrsaFairPlay = JsonSerializer.SerializeToElement(true) },
                    listing with { Id = "community", RequiredPacks = [] }];
                page.SelectView(official: false);
                await lifetime.Latest;
                await page.RefreshAsync(page.PageToken);
                check(await page.SelectAsync(page.Snapshot.Servers.Single(s => !s.IsOfficial), page.PageToken),
                    "select a community server before opening the official page");
                string savedSelection = File.ReadAllText(historyPath);
                page.SelectView(official: true);
                await lifetime.Latest;
                check(page.Labels() == ("retry", "fairPlay"), "extra mods have their own retry action");
                check(page.PrimaryLabel == "join" && page.PrimaryEnabled, "extra mods need a recheck, not a download");
                int priorConnections = connects, priorPrompts = prompts, priorHandoffs = handoffs, priorAccess = accessRequests;
                foreach (var issue in new[] { MultiplayerEnvironmentIssue.ExtraMods,
                    MultiplayerEnvironmentIssue.SixMInvalid, MultiplayerEnvironmentIssue.Inaccessible })
                {
                    MultiplayerEnvironment.Observed = new(issue, 214);
                    page.Recheck();
                    await lifetime.Latest;
                    check(page.Labels().Action == "retry", $"{issue} offers retry instead of join");
                    MultiplayerEnvironment.Observed = ready;
                    await Join();
                    check(page.Labels().Action == "join" && page.Snapshot.Selected == community.Key &&
                        File.ReadAllText(historyPath) == savedSelection && accessRequests == priorAccess &&
                        handoffs == priorHandoffs && connects == priorConnections,
                        $"{issue} retry must not select, request access or launch after cleanup");
                }
                MultiplayerEnvironment.Observed = extra;
                check(await page.SelectAsync(page.Target, page.PageToken) && page.Selected("@ursa"),
                    "also exercise retry with the official server already selected");
                await Join();
                check(page.Labels() == ("retry", "fairPlay") && prompts == priorPrompts && accessRequests == priorAccess &&
                    handoffs == priorHandoffs && connects == priorConnections, "retry cannot install or join with extra mods");
                MultiplayerEnvironment.Observed = ready;
                await Join();
                check(page.Labels().Action == "join" && handoffs == priorHandoffs && connects == priorConnections,
                    "a clean recheck must not join on the same click");
                await Join();
                check(handoffs == priorHandoffs + 1 && connects == priorConnections, "explicit join after clean recheck");
                MultiplayerEnvironment.Observed = extra;
                check(await launch!.ResolveAsync(exe, () => true, default) is null && connects == priorConnections,
                    "extra mods before connection block the request");
                MultiplayerEnvironment.Observed = ready;
                changedComponents = extra;
                check(await launch.ResolveAsync(exe, () => true, default) is null && connects == priorConnections + 1,
                    "extra mods added during connection block the handoff");
                MultiplayerEnvironment.Observed = ready;
                changedComponents = null;
                check(await launch.ResolveAsync(exe, () => true, default) is not null && connects == priorConnections + 2,
                    "clean checks before and after connection allow the handoff");
            }
            finally
            {
                MultiplayerEnvironment.OnInspect = null;
                MultiplayerEnvironment.Observed = ready;
            }
            page.Leave();
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }
}
