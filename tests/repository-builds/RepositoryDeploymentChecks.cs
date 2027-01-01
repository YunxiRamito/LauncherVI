using System.Net;
using System.Security.Cryptography;
using LauncherVI.Engine;

internal static class RepositoryDeploymentChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string repo = "test/publish_one";
        const string version = "v1";
        var settings = LauncherRuntime.Settings;
        var coordinator = LauncherRuntime.UpdateCoordinator;
        string root = settings.EffectivePortsDir;
        string file = Path.Combine(settings.RepoDirFor(repo, version, "default"), "run.exe");
        string[] Stages() => Directory.GetDirectories(root, ".launchervi-stage-*");
        byte[] original = "first"u8.ToArray(), replacement = "other"u8.ToArray();
        int requests = 0;
        byte[] payload = original;
        using var client = new HttpClient(new FixtureHttpHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(payload) });
        }));
        var downloader = new RepositoryDownloader(client, "http://127.0.0.1:1");
        RepositoryCatalog Catalog(string name = repo) => RepositoryCatalog.Parse($$"""
            [{"repo":"{{name}}","versions":[{"name":"v1","builds":[
              {"id":"default","executable":{"assetId":"test-run","fileName":"run.exe",
                "sizeBytes":{{payload.Length}},"sha256":"{{Convert.ToHexString(SHA256.HashData(payload))}}",
                "entryPoint":"run.exe"} }
            ]}]}]
            """);
        Task<RepositoryInstallResult> Install(Func<Task<IDisposable>>? acquire = null,
            CancellationToken token = default, Action<InstalledBuild>? commit = null) =>
            LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, Catalog(), settings, downloader, repo, version, null, null,
                token, acquireWriteLock: acquire, commitSettings: commit).WaitAsync(TimeSpan.FromSeconds(10));
        Task<IDisposable> Lock() => coordinator.AcquireRepoWriteLockAsync(repo, CancellationToken.None);

        using (var held = await Lock())
        using (var cancel = new CancellationTokenSource())
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Install(() =>
            {
                waiting.SetResult();
                return coordinator.AcquireRepoWriteLockAsync(" TEST/PUBLISH_ONE ", cancel.Token);
            }, cancel.Token);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(requests == 1 && !File.Exists(file) && !File.Exists(file + ".part")
                && Stages().Length == 1 && !first.IsCompleted, "download completes privately before repo lock");
            using var independent = await coordinator.AcquireRepoWriteLockAsync("test/different", cancel.Token)
                .WaitAsync(TimeSpan.FromSeconds(2));
            const string second = "test/second";
            var trace = new RepositoryDownloadTrace(version);
            var parallel = await LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, Catalog(second), settings, downloader,
                second, version, null, null, cancel.Token, trace,
                migrate: (_, _, _, _) => throw new InvalidOperationException("fixture migration failure"))
                .WaitAsync(TimeSpan.FromSeconds(5));
            check(parallel.Ok && parallel.Migration?.Warnings.Contains("fixture migration failure") == true,
                "failed optional migration preserves deployment and reports the warning");
            check(parallel.Ok && trace.Source == "cache" && requests == 1 && !File.Exists(file)
                && File.Exists(Path.Combine(parallel.Build!.Directory, "run.exe")) && Stages().Length == 1,
                "same asset in another repository uses cache and commits while the first waits");
            cancel.Cancel();
            try { await first; check(false, "waiting installation must cancel"); }
            catch (OperationCanceledException) { check(!File.Exists(file) && Stages().Length == 0,
                "cancel while queued removes only private files"); }
        }

        var moved = await Install(() =>
        {
            LauncherRuntime.Settings = new LauncherSettings { EffectivePortsDir = root + "-new" };
            return Lock();
        });
        LauncherRuntime.Settings = settings;
        check(moved.Failure == RepositoryInstallFailure.Publication && !File.Exists(file)
            && !Directory.Exists(root + "-new"), "changed deploy root rejected under lease");

        var tampered = await Install(() =>
        {
            File.WriteAllBytes(Path.Combine(Stages().Single(), "run.exe"), replacement);
            return Lock();
        });
        check(tampered.Failure == RepositoryInstallFailure.Publication && !File.Exists(file)
            && Stages().Length == 0, "revalidate cached candidate after waiting");

        using (var cancelled = new CancellationTokenSource())
        {
            try
            {
                await Install(async () =>
                {
                    var lease = await Lock();
                    cancelled.Cancel();
                    return lease;
                }, cancelled.Token);
                check(false, "cancel at lock acquisition must abort");
            }
            catch (OperationCanceledException) { check(!File.Exists(file), "last pre-publication cancel is honored"); }
        }

        using (var late = new CancellationTokenSource())
        {
            Task<IDisposable>? probe = null;
            var partial = await Install(token: late.Token, commit: entry =>
            {
                late.Cancel();
                probe = Lock();
                check(!probe.IsCompleted && File.Exists(file) && LauncherInstalledBuilds.IsVersionInstalled(repo, version),
                    "registration runs under write lock after publication");
                throw new IOException("simulated settings rejection");
            });
            using var released = await probe!.WaitAsync(TimeSpan.FromSeconds(5));
            check(partial is { Ok: false, Failure: RepositoryInstallFailure.Settings, Build: not null,
                Stage: RepositoryInstallStage.BuildRegistered } && File.ReadAllBytes(file).SequenceEqual(original),
                "settings failure preserves registered file even after late cancellation");
        }

        int beforeRetry = requests;
        int saves = 0;
        string index = LauncherInstalledBuilds.StoreFile, contracts = LauncherRepositoryContractCache.StoreFile;
        using (var locked = File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var retry = await Install(commit: _ => saves++);
            check(retry.Ok && retry.Stage == RepositoryInstallStage.SettingsRegistered && saves == 1
                && requests == beforeRetry && Stages().Length == 0, "settings retry needs no transfer or index write");
        }
        string oldIndex = File.ReadAllText(index), oldContract = File.ReadAllText(contracts);
        payload = replacement;
        using (var locked = File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var rejected = await Install();
            check(rejected is { Failure: RepositoryInstallFailure.Registration, Stage: RepositoryInstallStage.RolledBack }
                && File.ReadAllText(index) == oldIndex && File.ReadAllText(contracts) == oldContract
                && File.ReadAllBytes(file).SequenceEqual(original) && Stages().Length == 0,
                "index rejection restores prior bytes and contract");
        }

        byte[] edited = "edits"u8.ToArray();
        File.WriteAllBytes(file, edited);
        var conflict = await Install();
        check(conflict.Failure == RepositoryInstallFailure.Publication && File.ReadAllBytes(file).SequenceEqual(edited)
            && File.ReadAllText(index) == oldIndex, "preserve user-edited executable");
        File.WriteAllBytes(file, original);
        var updated = await Install();
        check(updated.Ok && File.ReadAllBytes(file).SequenceEqual(replacement)
            && File.ReadAllText(contracts) != oldContract && Stages().Length == 0, "replace owned file and retire backup");

        // Emulate process termination at each durable boundary by closing the handle
        // without calling Complete. The next installation gets only the disk state.
        string folder = Path.GetDirectoryName(file)!;
        string marker = Path.Combine(folder, LauncherInstalledBuilds.PendingInstall);
        InstalledBuild Target(byte[] data) => new()
        {
            Repo = repo, Version = version, BuildId = "default", Directory = folder, FileName = "run.exe",
            Sha256 = Convert.ToHexString(SHA256.HashData(data)), SizeBytes = data.Length, InstalledAt = "fixture"
        };
        void Interrupt(InstalledBuild target, InstalledBuild? prior)
        {
            using var intent = RepositoryInstallIntent.Begin(root, target, prior, null, resume: false);
        }
        var committed = updated.Build!;
        InstalledBuild? Current() => LauncherInstalledBuilds.FindCurrent(repo, version,
            Path.Combine(folder, ".") + Path.DirectorySeparatorChar, "RUN.exe");
        check(Current()?.Sha256 == committed.Sha256, "current build resolves equivalent paths and executable case");
        check(LauncherInstalledBuilds.FindCurrent(repo, version, folder, "other.exe") is null &&
            LauncherInstalledBuilds.FindCurrent(repo, version, "relative", "run.exe") is null,
            "wrong executable and relative installation cannot own an interrupted choice");
        var other = Target(replacement);
        other.BuildId = "newest";
        other.InstalledAt = "9999-01-01T00:00:00Z";
        other.Version = "v2";
        try
        {
            LauncherInstalledBuilds.Record(other);
            check(Current() is null, "a newer version at the same location shadows the old registration");
            other.Version = version;
            LauncherInstalledBuilds.Record(other);
            check(Current()?.BuildId == other.BuildId, "latest build owns the reused directory");
            other.SizeBytes++;
            LauncherInstalledBuilds.Record(other);
            check(Current() is null, "do not fall back to an old registration when the new file size changed");
            other.Directory = Path.Combine(folder, "separate");
            LauncherInstalledBuilds.Record(other);
            LauncherInstalledBuilds.Forget(repo, "v2", other.BuildId);
            check(Current()?.BuildId == committed.BuildId, "a newer registration elsewhere does not take ownership");
        }
        finally
        {
            LauncherInstalledBuilds.Forget(repo, "v2", other.BuildId);
            LauncherInstalledBuilds.Forget(repo, version, other.BuildId);
        }
        Interrupt(committed, null);
        check(Current() is null && LauncherInstalledBuilds.Find(repo, version, "default") == null &&
            await LauncherRepositoryInstall.FindVerifiedLocalAsync(Catalog(), settings, repo, version, default) == null,
            "pending publication cannot be selected for launch");
        int beforeRepair = requests;
        var finalized = await Install();
        check(finalized.Ok && requests == beforeRepair && !File.Exists(marker) &&
            finalized.Build!.InstalledAt == committed.InstalledAt, "retry after committed index only finalizes intent");

        payload = original;
        Interrupt(Target(payload), committed);
        File.WriteAllBytes(file, original);
        var repaired = await Install();
        check(repaired.Ok && !File.Exists(marker) && requests == beforeRepair &&
            LauncherInstalledBuilds.Find(repo, version, "default")?.Sha256 == repaired.Build!.Sha256,
            "interruption after rename repairs index and contract without downloading");
        payload = replacement;
        Interrupt(Target(payload), repaired.Build);
        File.WriteAllBytes(file, edited);
        var changed = await Install();
        check(!changed.Ok && changed.Stage == RepositoryInstallStage.RecoveryRequired &&
            File.Exists(marker) && File.ReadAllBytes(file).SequenceEqual(edited), "never replace edits on retry");
        File.WriteAllBytes(file, original);
        payload = original;
        var wrong = await Install();
        check(!wrong.Ok && File.Exists(marker) && File.ReadAllBytes(file).SequenceEqual(original),
            "a different catalog digest cannot settle an old intent");
        payload = replacement;
        var resumedEarly = await Install();
        check(resumedEarly.Ok && !File.Exists(marker) && File.ReadAllBytes(file).SequenceEqual(replacement),
            "retry before original rename publishes verified bytes");
        File.WriteAllText(marker, "{");
        var corrupt = await Install();
        check(!corrupt.Ok && corrupt.Stage == RepositoryInstallStage.RecoveryRequired &&
            File.ReadAllText(marker) == "{" && File.ReadAllBytes(file).SequenceEqual(replacement),
            "preserve malformed intent for inspection");
        File.Delete(marker);

        File.Delete(index);
        File.WriteAllBytes(file, edited);
        var foreign = await Install();
        check(!foreign.Ok && File.ReadAllBytes(file).SequenceEqual(edited) && !File.Exists(index),
            "existing unregistered file cannot be replaced");
        File.Delete(file);
        File.Delete(contracts);
        Directory.CreateDirectory(contracts);
        var rejectedFirst = await Install();
        check(rejectedFirst.Stage == RepositoryInstallStage.RolledBack && !File.Exists(file)
            && !File.Exists(index) && Stages().Length == 0, "new install rolls back on contract rejection");
        Directory.Delete(contracts);
        int beforeRecovery = requests;
        var recovered = await Install();
        check(recovered.Ok && requests == beforeRecovery && File.ReadAllBytes(file).SequenceEqual(payload),
            "retry after failed registration reuses only a verified cached package");

        payload = "resume fixture"u8.ToArray();
        int segments = 0;
        using var rangeClient = new HttpClient(new FixtureHttpHandler((request, _) =>
        {
            if (++segments == 1)
            {
                var shortBody = new ByteArrayContent(payload[..4]);
                shortBody.Headers.ContentLength = payload.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = shortBody });
            }
            check(request.Headers.Range?.Ranges.Single().From == 4, "retry requests only remaining bytes");
            var rest = new ByteArrayContent(payload[4..]);
            rest.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(4, payload.Length - 1, payload.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = rest });
        }));
        downloader = new RepositoryDownloader(rangeClient, "http://127.0.0.1:1");
        var interrupted = await Install();
        check(interrupted.Failure == RepositoryInstallFailure.Network && Stages().Length == 0
            && File.ReadAllBytes(file).SequenceEqual(replacement) && !File.Exists(file + ".part"),
            "interruption keeps resumable bytes outside installed build");
        var resumed = await Install();
        check(resumed.Ok && segments == 2 && File.ReadAllBytes(file).SequenceEqual(payload)
            && Directory.GetFiles(root, "*.part").Length == 0, "resume into new staging directory and publish");

        const string alias = "test_publish/one";
        var collision = await LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, Catalog(alias), settings, downloader,
            alias, version, null, null, CancellationToken.None);
        check(collision.Failure == RepositoryInstallFailure.Publication
            && !LauncherInstalledBuilds.IsVersionInstalled(alias, version) && segments == 2,
            "another repo cannot claim an identical file via a normalized directory alias");
        var removed = await Install(() =>
        {
            LauncherInstalledBuilds.Forget(repo, version, "default");
            return Lock();
        });
        check(removed.Failure == RepositoryInstallFailure.Publication
            && !LauncherInstalledBuilds.IsVersionInstalled(repo, version) && File.Exists(file),
            "do not resurrect an unlisted local build while waiting on its write lease");
    }
}
