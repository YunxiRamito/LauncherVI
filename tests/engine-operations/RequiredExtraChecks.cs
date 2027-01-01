using System.Security.Cryptography;
using LauncherVI.Engine;

internal static class RequiredExtraChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "required-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { RunAsync(directory, check).GetAwaiter().GetResult(); }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task RunAsync(string directory, Action<bool, string> check)
    {
        byte[] contents = [1, 2, 3];
        string sha = Convert.ToHexString(SHA256.HashData(contents));
        string file = $$"""{"url":"https://example.invalid/run.dll","sha256":"{{sha}}"}""";
        string spec = $$$"""{"id":"runtime","target":"{installDir}","required":true,"source":{"kind":"files","files":[{{{file}}}]}}""";
        static RepositoryVersion Parse(string extras) => RepositoryCatalog.Parse($$$"""
            [{"repo":"test/port","versions":[{"name":"v","executable":{"assetId":"a","fileName":"a.zip","sizeBytes":1},"extras":[{{{extras}}}]}]}]
            """).Find("test/port")!.Versions.Single();
        var version = Parse(spec);
        var extra = version.Extras.Single();
        check(extra.Required && !version.InvalidRequiredExtras, "explicit file runtime is mandatory");
        var other = Parse(spec.Replace("runtime", "other")).Extras.Single();
        var duplicate = await RepositoryExtras.ValidateRequiredTargetsAsync([(extra, directory), (other, directory)], directory, default);
        check(!duplicate.Valid && duplicate.Failure == RepositoryExtras.RequiredTargetFailure.Manifest
            && duplicate.RelativePath == "run.dll"
            && await RepositoryExtras.RequiredTargetsValidAsync([(extra, directory), (other, Path.Combine(directory, "bin"))],
                directory, default), "distinct components cannot overwrite the same required DLL");
        string typeConflictFile = Path.Combine(directory, "bin-as-file");
        File.WriteAllBytes(typeConflictFile, [1]);
        var typeConflict = await RepositoryExtras.ValidateRequiredTargetsAsync([(extra, typeConflictFile)], directory, default);
        check(!typeConflict.Valid && typeConflict.Failure == RepositoryExtras.RequiredTargetFailure.TypeConflict
            && typeConflict.RelativePath == "bin-as-file", "file where target directory expected reports TypeConflict");
        string runAsDir = Path.Combine(directory, "run.dll");
        Directory.CreateDirectory(runAsDir);
        var fileDirConflict = await RepositoryExtras.ValidateRequiredTargetsAsync([(extra, directory)], directory, default);
        check(!fileDirConflict.Valid && fileDirConflict.Failure == RepositoryExtras.RequiredTargetFailure.TypeConflict
            && fileDirConflict.RelativePath == "run.dll", "directory where required file expected reports TypeConflict");
        Directory.Delete(runAsDir);
        File.Delete(typeConflictFile);
        if (OperatingSystem.IsWindows())
        {
            string linkTarget = Directory.CreateDirectory(Path.Combine(directory, "real-target")).FullName;
            string junction = Path.Combine(directory, "junction-target");
            var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{linkTarget}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            mklink?.WaitForExit();
            if (mklink?.ExitCode == 0 && Directory.Exists(junction))
            {
                var linkCheck = await RepositoryExtras.ValidateRequiredTargetsAsync([(extra, junction)], directory, default);
                check(!linkCheck.Valid && linkCheck.Failure == RepositoryExtras.RequiredTargetFailure.Link
                    && linkCheck.RelativePath == "junction-target", "junction target reports Link failure");
                Directory.Delete(junction);
            }
            Directory.Delete(linkTarget);
        }
        check(!Parse(spec.Replace("\"required\":true,", "")).Extras.Single().Required
            && !Parse(spec.Replace("true", "false")).Extras.Single().Required
            && !Parse(spec.Replace("true", "\"true\"")).Extras.Single().Required, "old and non-boolean flags stay optional");
        check(Parse(spec.Replace(sha, "abc")).InvalidRequiredExtras
            && Parse(spec.Replace(file, file + ",{}")).InvalidRequiredExtras
            && Parse(spec.Replace("https://example.invalid/run.dll", "ftp://example.invalid/run.dll")).InvalidRequiredExtras
            && Parse(spec.Replace("\"id\"", "\"kind\":\"mod\",\"id\"")).InvalidRequiredExtras
            && Parse(spec + "," + spec).InvalidRequiredExtras, "bad or ambiguous mandatory declaration blocks only its version");
        var optionalSpec = spec.Replace("\"required\":true,", "").Replace("runtime", "optional");
        var duplicateOptional = Parse(optionalSpec + "," + optionalSpec);
        check(!duplicateOptional.InvalidRequiredExtras && duplicateOptional.Extras.Count == 0,
            "duplicate optional IDs are removed instead of sharing one state key");
        var optional = Parse(optionalSpec).Extras.Single();
        check(!await RepositoryExtras.FileTargetsValidAsync([(extra, directory)], [(optional, directory)], directory, default),
            "required and optional file extras cannot claim the same destination");
        var mixed = await RepositoryExtras.ValidateFileTargetsAsync(
            [(extra, directory)], [(optional, directory)], directory, default);
        check(!mixed.Valid && mixed.ExtraId == optional.Id && mixed.RelativePath == "run.dll"
            && mixed.Failure == RepositoryExtras.RequiredTargetFailure.Manifest,
            "mixed validation identifies the colliding optional file without exposing its absolute path");
        check(await RepositoryExtras.FileTargetsValidAsync([(extra, directory)],
            [(optional, Path.Combine(directory, "other"))], directory, default),
            "the same file name in distinct destinations is allowed");
        check(!await RepositoryExtras.FileTargetsValidAsync([(extra, directory)],
            [(optional, Path.Combine(directory, "RUN.DLL"))], directory, default),
            "a required file cannot become a selected optional file's parent directory");
        var profile = new Dictionary<string, string>
        {
            [RepositoryExtras.ChosenKey] = "a,b", [RepositoryExtras.UnchosenKey] = "c,d,runtime"
        };
        var yes = RepositoryExtras.ParseIdList("a,b");
        var no = RepositoryExtras.ParseIdList("c,d");
        check(RequiredExtraPolicy.ShouldInstall(yes, no, "A", true, false)
            && !RequiredExtraPolicy.ShouldInstall(yes, no, "C", false, true)
            && RequiredExtraPolicy.ShouldInstall(yes, no, "new", false, false)
            && RequiredExtraPolicy.ShouldInstall(yes, no, "new", true, true)
            && !RequiredExtraPolicy.ShouldInstall(yes, no, "new", true, false),
            "explicit choices override new component and migration defaults");
        RequiredExtraPolicy.MergeChoices(profile, ["C"], ["B"]);
        check(RepositoryExtras.ParseIdList(profile[RepositoryExtras.ChosenKey]).SetEquals(["a", "c"])
            && RepositoryExtras.ParseIdList(profile[RepositoryExtras.UnchosenKey]).SetEquals(["b", "d", "runtime"]),
            "partial choices preserve unrelated preferences and update both lists");
        var first = RepositoryExtras.ChoiceScope("3.1.0", "AMD");
        var older = RepositoryExtras.ChoiceScope("2.4.0", "AMD");
        var otherBuild = RepositoryExtras.ChoiceScope("3.1.0", "NVIDIA");
        var scoped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        check(RepositoryExtras.ChoicesFor(profile, first, true).Count == 3 &&
            RepositoryExtras.ChoicesFor(profile, older).Count == 0, "legacy choices only seed an active build");
        var skip = new Dictionary<string, string>();
        RequiredExtraPolicy.MergeChoices(skip, [], ["runtime", "mod:kit"]);
        RepositoryExtras.SaveChoices(scoped, first, skip);
        check(RepositoryExtras.HasChoices(scoped) && RepositoryExtras.ChoicesFor(scoped, older).Count == 0 &&
            RepositoryExtras.ChoicesFor(scoped, otherBuild).Count == 0, "skip all is scoped by version and build");
        var install = new Dictionary<string, string> { ["pack.mod:kit"] = "core,car" };
        RequiredExtraPolicy.MergeChoices(install, ["runtime", "mod:kit"], []);
        RepositoryExtras.SaveChoices(scoped, older, install);
        scoped["extra.build." + first + "runtime"] = "done";
        check(RepositoryExtras.RemoveExtraStates(scoped) && RepositoryExtras.ChoicesFor(scoped, older)["pack.mod:kit"] == "core,car" &&
            RepositoryExtras.MigrationExclusions(RepositoryExtras.ChoicesFor(scoped, older))?.Count == 0 &&
            RepositoryExtras.MigrationExclusions(RepositoryExtras.ChoicesFor(scoped, RepositoryExtras.ChoiceScope("3.1.0", "amd")))?.SetEquals(["kit"]) == true,
            "resetting install state preserves different pack choices and migration policies per target");
        var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [RepositoryExtras.RememberKey] = "1",
            [RepositoryExtras.ChosenKey] = "a,b",
            [RepositoryExtras.UnchosenKey] = "c",
            ["extra.a"] = "done:1",
            ["extra.c"] = "skip",
            ["launchProfileKey"] = "keep",
        };
        check(RepositoryExtras.RemoveExtraStates(saved)
              && saved.ContainsKey(RepositoryExtras.RememberKey)
              && saved[RepositoryExtras.ChosenKey] == "a,b"
              && saved[RepositoryExtras.UnchosenKey] == "c"
              && saved["launchProfileKey"] == "keep"
              && !saved.ContainsKey("extra.a") && !saved.ContainsKey("extra.c"),
            "version changes clear component states but keep remembered choices");
        saved["extra.a"] = "done:1";
        check(RepositoryExtras.RemoveExtraStates(saved, ["a"])
              && !saved.ContainsKey("extra.a") && saved.ContainsKey(RepositoryExtras.RememberKey),
            "partial component clearing also keeps remembered choices");

        var flow = new RequiredExtraPolicy();
        int confirmations = 0;
        Task<bool> Confirm(RequiredExtraPolicy policy, params string[] missing) =>
            policy.ConfirmAdoptedAsync("test/port", "v", directory, missing, () =>
            {
                confirmations++;
                return Task.FromResult(true);
            });
        check(await Confirm(flow, "a", "b") && await Confirm(flow, "b", "a") && confirmations == 1,
            "rechecking the same adopted components prompts only once per launch");
        check(await Confirm(flow, "a", "c") && await Confirm(flow) && await Confirm(flow, "a", "c")
            && await Confirm(new RequiredExtraPolicy(), "a", "c") && confirmations == 4,
            "changed, reappearing and next-launch missing components require confirmation");
        var prompts = new List<RequiredExtraPrompt>();
        Task<RequiredExtraResult> Ensure(RequiredExtraPolicy policy, Func<Task<RepositoryExtraInstallOutcome>> install,
            Func<RequiredExtraPrompt, RequiredExtraChoice> decide, string build = "v") =>
            policy.EnsureAsync("test/port", build, extra, directory, directory, install, prompt =>
            {
                prompts.Add(prompt);
                return Task.FromResult(decide(prompt));
            }, CancellationToken.None);
        static Task<RepositoryExtraInstallOutcome> Offline() => Task.FromResult(new RepositoryExtraInstallOutcome(false, "offline"));
        static RequiredExtraChoice Force(RequiredExtraPrompt prompt) =>
            prompt == RequiredExtraPrompt.Install ? RequiredExtraChoice.Install : RequiredExtraChoice.ContinueOnce;
        check(await Ensure(flow, Offline, Force) == RequiredExtraResult.ContinuedOnce
            && await Ensure(flow, Offline, Force) == RequiredExtraResult.ContinuedOnce
            && prompts.SequenceEqual([RequiredExtraPrompt.Install, RequiredExtraPrompt.Retry]), "missing files allow one override per launch");
        check(await Ensure(new(), Offline, _ => RequiredExtraChoice.Cancel) == RequiredExtraResult.Cancelled
            && await Ensure(flow, Offline, _ => RequiredExtraChoice.Cancel, "v2") == RequiredExtraResult.Cancelled,
            "no override across launches or versions");
        string path = Path.Combine(directory, "run.dll");
        var mingw = Parse(spec.Replace("runtime", "mingw-runtime").Replace("true", "false")).Extras.Single();
        string state = RepositoryExtras.InstalledState(mingw, directory);
        Task<bool> Ready(string? saved) => RepositoryExtras.IsOptionalInstalledForLaunchAsync(
            saved, directory, mingw, directory, default);
        check(!mingw.Required && !await Ready(state), "missing optional MinGW returns to component selection");
        File.WriteAllBytes(path, contents);
        check(await Ready(state) && !await Ready(null), "only matching recorded MinGW files are ready");
        var verified = await RepositoryExtras.EnsureAsync(mingw, directory, "test.exe", directory,
            new Dictionary<string, string>(), (_, _) => { }, (_, _) => { }, default);
        check(verified.Ok, "reinstall reuses verified MinGW DLLs without downloading");
        File.WriteAllBytes(path, [3, 2, 1]);
        check(!await Ready(state) && File.ReadAllBytes(path).SequenceEqual(new byte[] { 3, 2, 1 }),
            "on-disk MinGW corruption overrides a matching state without modifying files during inspection");
        check(await Ensure(flow, Offline, Force) == RequiredExtraResult.Cancelled
            && prompts[^1] == RequiredExtraPrompt.Integrity, "corruption supersedes prior override");
        File.Delete(path);
        check(await Ensure(new(), Offline, prompt =>
        {
            if (prompt == RequiredExtraPrompt.Retry) File.WriteAllBytes(path, [0]);
            return Force(prompt);
        }) == RequiredExtraResult.Cancelled && prompts[^1] == RequiredExtraPrompt.Integrity,
            "a corrupted file appearing while the retry prompt is open prevents the override");
        File.Delete(path);
        int attempts = 0;
        check(await Ensure(new(), () => Task.FromResult(new RepositoryExtraInstallOutcome(false, "failed")
            { IntegrityFailure = ++attempts == 1 }), _ => attempts < 2 ? RequiredExtraChoice.Install : RequiredExtraChoice.ContinueOnce)
            == RequiredExtraResult.Cancelled && prompts[^1] == RequiredExtraPrompt.Integrity, "timeout after integrity failure cannot unlock override");
        check(await Ensure(new(), () => Task.FromResult(new RepositoryExtraInstallOutcome(true, "not on disk")), Force)
            == RequiredExtraResult.Cancelled && prompts[^1] == RequiredExtraPrompt.Integrity, "success still requires verified files");
        attempts = 0;
        check(await Ensure(new(), () =>
        {
            if (++attempts == 1) return Offline();
            File.WriteAllBytes(path, contents);
            return Task.FromResult(new RepositoryExtraInstallOutcome(true, "ok"));
        }, _ => RequiredExtraChoice.Install) == RequiredExtraResult.Ready && attempts == 2, "retry verifies installed bytes");
        check(await Ensure(new(), Offline, _ => throw new Exception("unexpected prompt")) == RequiredExtraResult.Ready,
            "valid files require no prompt or state record");

        string ordinaryPath = path;
        var ordinary = Parse(spec.Replace("runtime", "ordinary").Replace("\"required\":true,", "")).Extras.Single();
        string ordinaryState = RepositoryExtras.InstalledState(ordinary, directory);
        File.WriteAllBytes(ordinaryPath, contents);
        check(await RepositoryExtras.IsOptionalInstalledForLaunchAsync(ordinaryState, directory, ordinary, directory, default),
            "ordinary optional files report ready only after a matching SHA-256 check");
        File.WriteAllBytes(ordinaryPath, [9, 8, 7]);
        check(!await RepositoryExtras.IsOptionalInstalledForLaunchAsync(ordinaryState, directory, ordinary, directory, default),
            "ordinary optional file corruption invalidates a matching saved state");
    }
}
