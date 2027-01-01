using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

internal sealed class LauncherCcSignInUnavailableException : Exception;

internal static class SignInFlowChecks
{
    internal static async Task RunAsync()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS sign-in " + name);
        }

        foreach (var phase in new[] { "load", "avatar", "close", "remember", "remember-replaced", "remember-relogin", "success" })
        {
            using var lifetime = new CancellationTokenSource();
            var session = new Snapshot(42, "test", null);
            var profile = new LauncherAccount("test", "", "", []) { Uid = 42 };
            var loaded = new TaskCompletionSource<RestoredAccount?>();
            var avatar = new TaskCompletionSource();
            int reads = 0, commits = 0, remembered = 0;
            var flow = new SignInFlow(() => session, () => default, () => false,
                (_, _, _) => throw new LauncherAuthorizationDeniedException(), _ => throw new Exception(),
                _ => throw new Exception(), (_, _) => { reads++; return loaded.Task; });
            Task Restore() => flow.RestoreAsync(lifetime.Token, () => true, () => { }, _ => remembered++,
                async (_, _, token) => { await avatar.Task; token.ThrowIfCancellationRequested(); commits++; });
            var active = Restore();
            await Restore();
            Check(reads == 1 && flow.Restoring, phase + " one restore");
            if (phase.StartsWith("remember")) session = new Snapshot(0, null, null);
            var result = new RestoredAccount(profile, session);
            if (phase == "remember-replaced") session = new Snapshot(0, null, null);
            if (phase == "remember-relogin") session = new Snapshot(42, "next", null);
            if (phase == "avatar") loaded.SetResult(result);
            if (phase == "close") lifetime.Cancel();
            if (phase is "load" or "avatar")
                await flow.RunAsync(new("en", "", "", ""), lifetime.Token, _ => true, () => { }, () => { },
                    (_, _, _) => throw new Exception(), _ => { }, _ => throw new Exception());
            loaded.TrySetResult(result);
            avatar.SetResult();
            await active;
            Check(!flow.Restoring && commits == (phase == "success" ? 1 : 0) &&
                remembered == (phase == "remember" ? 1 : 0), phase + " restore completion");
        }

        foreach (var mode in new[] { "late", "cancel", "network", "replaced", "denied", "close" })
        {
            using var network = new CancellationTokenSource();
            using var lifetime = new CancellationTokenSource();
            var exchange = new TaskCompletionSource<(LauncherAccount, Snapshot)>();
            var browser = new TaskCompletionSource<bool>();
            var applied = new TaskCompletionSource();
            var login = new Snapshot(1, "test", null);
            var account = new LauncherAccount("test", "", "", []) { Uid = 1 };
            int starts = 0, pages = 0, revokes = 0, opens = 0, commits = 0;
            Action? pending = null;
            SignInFailure? error = null;
            var flow = new SignInFlow(() => login, () => network.Token, () => false,
                (_, _, publish) => { starts++; publish(new Uri("https://test.invalid")); return exchange.Task; },
                _ => { opens++; return browser.Task; },
                expected => { if (login.SameLogin(expected)) revokes++; return Task.CompletedTask; }, (_, _) => throw new Exception());
            Task Run() => flow.RunAsync(new("en", "", "", ""), lifetime.Token,
                work => { pending = work; return true; }, () => { }, () => pages++,
                (_, _, _) => { commits++; return applied.Task; }, failure => error = failure, work => _ = work());
            var first = Run();
            await Run();
            pending!();
            var open = flow.OpenAsync();
            Check(starts == 1 && pages == 1 && await flow.OpenAsync() == null && opens == 1, mode + " single attempt");
            if (mode is "cancel" or "replaced") await flow.CancelAsync();
            if (mode == "network") network.Cancel();
            if (mode == "close") lifetime.Cancel();
            if (mode == "denied") exchange.SetException(new LauncherAuthorizationDeniedException());
            else
            {
                var signed = login;
                if (mode == "replaced") login = new Snapshot(1, "new", null);
                exchange.SetResult((account, signed));
            }
            browser.SetResult(false);
            Check(await open == null, mode + " stale browser");
            applied.SetResult();
            await first;
            pending!();
            Check(!flow.Busy && pages == 1 && commits == (mode == "late" ? 1 : 0) &&
                revokes == (mode == "cancel" ? 1 : 0) && (error != null) == (mode == "denied"), mode + " cleanup");
            if (mode == "denied")
            {
                await Run();
                Check(starts == 2 && !flow.Busy, "retry after refusal");
            }
        }
    }
}
