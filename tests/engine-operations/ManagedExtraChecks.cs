using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;

internal static class ManagedExtraChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        const string id = "mingw-runtime";
        const string repo = "test/port";
        var target = Directory.CreateDirectory(Path.Combine(root, "managed-extra")).FullName;
        File.WriteAllText(Path.Combine(target, "game.exe"), "synthetic");
        InstalledPort Installed(string source = "repository", string stamp = "1") => new()
        {
            PortDir = target, Repo = repo, Exe = "game.exe", Version = "v", DeployedAt = stamp, Source = source
        };
        var names = new[] { "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll" };
        var paths = names.Select(name => Path.Combine(target, name)).ToArray();
        byte[] data = [7, 5, 3];
        string sha = Convert.ToHexString(SHA256.HashData(data));
        string spec = JsonSerializer.Serialize(new
        {
            id, target = "{installDir}",
            source = new
            {
                kind = "files",
                files = names.Select(name => new
                {
                    name, url = "https://dl.ramirinko.top/runtime/" + name, sha256 = sha, sizeBytes = data.Length
                })
            }
        });
        RepositoryVersion Parse(string extras) => RepositoryCatalog.Parse($$$"""
            [{"repo":"test/port","versions":[{"name":"v","executable":{"assetId":"a","fileName":"a.exe","sizeBytes":1},"extras":[{{{extras}}}]}]}]
            """).Find(repo)!.Versions.Single();
        var version = Parse(spec);
        var context = new VersionContractContext { InstallDir = target };
        ManagedExtraPlan? Plan(RepositoryVersion? v = null, InstalledPort? installed = null) =>
            ManagedExtraInstaller.Plan(installed ?? Installed(), v ?? version, context, id);
        var plan = Plan()!;
        ManagedExtraPlan? Selected(string? selectedRepo = repo, string? build = "v", string? source = null,
            string? picker = repo, int length = 64) =>
            ManagedExtraRequest.Select(selectedRepo, "custom", repo, picker, build, new string('a', length), source,
                _ => Installed(), (_, _) => version, (_, _) => context);
        check(Selected()?.Identity == plan.Identity, "AI offers exact installed extra");
        check(Selected(null) == null && Selected("custom") == null && Selected(picker: "other") == null &&
            Selected(build: "old") == null, "AI rejects mismatched repository or build");
        check(Selected(source: "override") == null && Selected(length: 0) == null, "AI requires online catalog");
        check(plan is not null && plan.Files.SequenceEqual(names), "only exact MinGW DLLs shown for approval");
        foreach (string mode in new[] { "busy", "decline", "change", "cancel", "verify-cancel", "success", "save-error" })
        {
            var ports = new LauncherPortOperation();
            using var stop = new CancellationTokenSource();
            var selected = plan;
            int installs = 0, saves = 0;
            string requestResult = await ManagedExtraRequest.RunAsync(ports, repo, "v", id, () => mode == "busy",
                () => true, () => selected, () => (root, "game.exe"),
                () =>
                {
                    if (mode == "verify-cancel") stop.Cancel();
                    return Task.FromResult<(string?, string?)>((target, "game.exe"));
                },
                (_, current, _) =>
                {
                    check(ports.IsBusy && current(), "approval owns lease " + mode);
                    try
                    {
                        using var writer = File.OpenWrite(Path.Combine(target, "game.exe"));
                        throw new Exception("unprotected executable");
                    }
                    catch (IOException) { }
                    if (mode == "change") selected = null;
                    if (mode == "cancel") stop.Cancel();
                    return Task.FromResult(mode != "decline");
                },
                (_, _, _) => { installs++; return Task.FromResult(ManagedExtraResult.Installed); },
                _ => { saves++; if (mode == "save-error") throw new IOException(); },
                () => throw new Exception("unexpected quota"), stop.Token);
            string expected = mode switch
            {
                "busy" => "busy", "change" => "target_changed", "cancel" or "verify-cancel" or "decline" => "cancelled", _ => "completed"
            };
            using var unlocked = File.OpenWrite(Path.Combine(target, "game.exe"));
            check(!ports.IsBusy && requestResult == expected && installs == (expected == "completed" ? 1 : 0)
                && saves == installs, "managed request " + mode);
        }
        foreach (var invalid in new[]
        {
            spec.Replace(sha, "abc"), spec.Replace("https:", "http:"),
            spec.Replace("dl.ramirinko.top", "other.invalid"), spec.Replace(names[0], names[1]),
            spec.Replace(names[0], "install.exe"), spec.Replace(names[0], "../" + names[0]),
            spec.Replace("{installDir}", "{gameDir}"), spec.Replace("\"kind\":\"files\"", "\"kind\":\"zip\""),
            spec.Replace("\"files\":[", "\"files\":[{},"),
            spec.Replace("\"source\":", "\"command\":[\"get\"],\"source\":"),
            spec.Replace("\"source\":", "\"kind\":\"mod\",\"source\":"), spec + "," + spec
        })
            check(Plan(Parse(invalid)) is null, "unsafe or incomplete managed source rejected");
        var retired = Parse(spec);
        retired.Retired = true;
        check(Plan(retired) is null && Plan(installed: Installed("adopt")) is null
            && ManagedExtraInstaller.Plan(Installed(), version, context, "../mingw-runtime") is null,
            "retired, unmanaged and arbitrary model inputs rejected");
        int calls = 0;
        Task Fetch(RepositoryExtraFile file, string path, CancellationToken token)
        {
            calls++;
            return File.WriteAllBytesAsync(path, data, token);
        }
        Task<ManagedExtraResult> Install(Func<ManagedExtraPlan?> current, CancellationToken token = default) =>
            ManagedExtraInstaller.InstallAsync(plan!, current, token, Fetch);
        var changed = Parse(spec.Replace("runtime/", "runtime2/"));
        check(await Install(() => Plan(changed)) == ManagedExtraResult.Changed && calls == 0,
            "changed catalog invalidates approval before downloading");
        File.WriteAllText(paths[0], "old");
        bool Preserved() => File.ReadAllText(paths[0]) == "old" && !File.Exists(paths[1]) && !File.Exists(paths[2])
            && !Directory.EnumerateFiles(target, ".runtime-*").Any();
        var bad = await ManagedExtraInstaller.InstallAsync(plan!, () => Plan(), default, (file, path, _) =>
            File.WriteAllBytesAsync(path, file.FileName == names[2] ? [1] : data));
        check(bad == ManagedExtraResult.Failed && Preserved(), "bad last download leaves all files intact");
        var quota = await ManagedExtraInstaller.InstallAsync(plan!, () => Plan(), default, (file, path, _) =>
            file.FileName == names[1] ? throw new LauncherVI.RepositoryMirrorQuotaException() : File.WriteAllBytesAsync(path, data));
        check(quota == ManagedExtraResult.MirrorQuota && Preserved(),
            "CC quota refusal during staging preserves the installation and reports a distinct result");
        int read = 0;
        check(await Install(() => ++read == 1 ? Plan() : Plan(installed: Installed(stamp: "2"))) == ManagedExtraResult.Changed
            && Preserved(), "replacement installation while staging discards download");
        using var cancel = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await ManagedExtraInstaller.InstallAsync(plan!, () => Plan(), cancel.Token, async (file, path, ct) =>
            {
                await Fetch(file, path, ct);
                cancel.Cancel();
            });
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && Preserved(), "cancellation leaves previous files intact");
        using var lateCancel = new CancellationTokenSource();
        cancelled = false;
        read = 0;
        try
        {
            await Install(() =>
            {
                if (++read == 2) lateCancel.Cancel();
                return Plan();
            }, lateCancel.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && Preserved(), "cancellation after all downloads still prevents commit");
        read = 0;
        var tamper = await Install(() =>
        {
            if (++read == 2)
                File.WriteAllText(Directory.EnumerateFiles(target, ".runtime-*.tmp").First(), "tampered");
            return Plan();
        });
        check(tamper == ManagedExtraResult.Changed && Preserved(), "recheck staged hashes immediately before replacement");
        read = 0;
        var result = await Install(() =>
        {
            if (++read == 2) File.WriteAllText(paths[2], "changed outside");
            return Plan();
        });
        check(result == ManagedExtraResult.Changed && File.ReadAllText(paths[0]) == "old"
            && !File.Exists(paths[1]) && File.ReadAllText(paths[2]) == "changed outside"
            && !Directory.EnumerateFiles(target, ".runtime-*").Any(),
            "late conflict rolls back repaired and new files without replacing external changes");
        File.Delete(paths[2]);
        Directory.CreateDirectory(paths[2]);
        check(Plan() is null, "directory in place of DLL rejected");
        Directory.Delete(paths[2]);
        calls = 0;
        File.WriteAllBytes(paths[2], data);
        check(await Install(() => Plan()) == ManagedExtraResult.Installed && calls == 2
            && paths.All(path => File.ReadAllBytes(path).SequenceEqual(data))
            && !Directory.EnumerateFiles(target, ".runtime-*").Any(), "only missing or damaged files installed");
        check(await Install(() => Plan()) == ManagedExtraResult.AlreadyInstalled && calls == 2,
            "repeat request does not download or replace files");
    }
}
