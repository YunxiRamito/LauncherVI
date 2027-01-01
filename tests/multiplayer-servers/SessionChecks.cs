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
            var selection = new LaunchSelection(repo, "");
            var lifetime = new ModuleLifetime();
            var network = new WindowNetwork();
            var ports = new LauncherPortOperation();
            var setup = new MultiplayerSetup(new(() => settings), new(), ports, new(), network, () => selection, () => false);
            string status = "approved";
            int connects = 0, submitted = 0, notices = 0, handoffs = 0, prompts = 0;
            int generation = 0;
            bool busy = false, changeDuringConnect = false;
            MultiplayerEnvironmentResult? changedComponents = null;
            MultiplayerLogin Login()
            {
                int captured = generation;
                return new(() => generation == captured ? "fixture" : null);
            }

            static byte[] Json(object obj) => JsonSerializer.SerializeToUtf8Bytes(obj, MultiplayerListing.Json);
            LauncherData.Respond = request =>
            {
                switch (request.RequestUri!.Segments.Last())
                {
                    case "servers": return Json(new { schemaVersion = 1, servers = new[] { listing } });
                    case "access": return Json(new { serverId = listing.Id, status });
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
                () => busy, () => "en", () => { }, _ => { }, _ => notices++, () => { },
                _ => throw new InvalidOperationException("Unexpected sign in"),
                (_, _, apply, _, _) => Task.FromResult(apply),
                (_, _, _) => { generation++; return Task.FromResult<string[]?>(["answer"]); },
                (_, _) => throw new InvalidOperationException("Unexpected trust prompt"),
                (_, local, _) =>
                {
                    check(local, "Ursa installation must use local build 214");
                    prompts++;
                    selection = new(repo, "v2");
                    return Task.FromResult<MultiplayerSource?>(new("unused.zip"));
                },
                request => { handoffs++; launch = request; return Task.CompletedTask; }));
            Task Join() => page.RunAsync("join", page.JoinAsync, () => { });
            page.Enter();
            await lifetime.Latest;
            check(page.Labels().Action == "join", "initial inspection completed");

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = page.RunAsync("hold", _ => gate.Task, () => { });
            await Join();
            check(page.Working && handoffs == 0, "cannot reenter a pending operation");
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
                int before = connects;
                changedComponents = changed;
                check(await launch.ResolveAsync(exe, () => true, default) == null && connects == before + 1,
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
            check(prompts == 1 && !ports.IsBusy && !page.Working && handoffs == 2,
                "changing ports inside package selection cannot install");
            page.Leave();
            await Join();
            check(handoffs == 2, "closed page refuses requests");
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }
}
