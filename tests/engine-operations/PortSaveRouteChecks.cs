using LauncherVI;
using LauncherVI.Engine;

internal static class PortSaveRouteChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        string data = LauncherPaths.DataDir;
        string subdir = Path.Combine(data, "data");
        string home = LauncherSaves.ProfileHome(root, 1);
        string profile = LauncherSaves.ProfileSaves(home);
        string other = Path.Combine(root, "other");
        static string Saves(string dir) => Path.Combine(dir, "7952987A", "saves");
        Directory.CreateDirectory(Saves(other));
        Directory.CreateDirectory(profile);

        var context = new VersionContractContext { InstallDir = root, DataDir = data, CacheDir = Path.Combine(root, "cache") };
        foreach (var (repo, exe, prefix, alias, direct) in new[]
        {
            ("EternalEXE/coroq", "coroq-engine.exe", "COROQ", "COROQENGINE", true),
            ("ByBogdy/victory-bogdy", "victory-amd.exe", "BOGDY", "VICTORYAMD", false),
            ("DKSus17/Suspect", "suspect-classic.exe", "SUSPECT", "SUSPECTCLASSIC", false),
            ("DKSus17/Suspect", "victory-suspect.exe", "SUSPECT", "VICTORYSUSPECT", false),
            ("skuza-oss/vodka", "vodka.exe", "LARP", "VODKA", true),
            ("ClemEsBot1/vodka-continued", "vodka-continued.exe", "LARP", "VODKACONTINUED", true),
            ("recompdev/tequila", "tequila.exe", "LARP", "TEQUILA", true),
        })
        {
            string key = prefix + "_DATA_DIR", legacy = alias + "_DATA_DIR";
            string original = direct ? data : subdir;
            check(LauncherVersionContract.PortEnvPrefix(exe.ToUpperInvariant()) == prefix, $"{exe} uses its runtime prefix");
            RepositoryVersion Version(Dictionary<string, string> paths) => new()
            {
                Executable = new() { EntryPoint = exe },
                Launch = new() { Executable = exe, Environment = paths },
                ShaderCache = new() { Supported = true, Precompile = new() { Environment = paths } },
            };
            var declared = Version(new() { [key] = direct ? "{dataDir}" : Path.Combine("{dataDir}", "data") });
            var plan = LauncherVersionContract.BuildLaunchPlan(declared, context, out var error) ?? throw new Exception(error);
            var precompile = LauncherVersionContract.BuildPrecompilePlan(declared, context, out error) ?? throw new Exception(error);
            check(plan.Env[key] == original && precompile.Env[key] == original &&
                !plan.Env.ContainsKey(legacy) && !precompile.Env.ContainsKey(legacy) &&
                LauncherSaves.ResolveSavesDirFor(null, repo) == Saves(original) &&
                LauncherSaves.ResolveRuntimeSavesDir(plan.Env, data) == Saves(original),
                $"{exe} managed, launch and precompile roots agree");
            var fallback = LauncherVersionContract.BuildLaunchPlan(Version(new()), context, out error) ?? throw new Exception(error);
            check(fallback.Env[key] == original && fallback.Env[prefix + "_HOME"] == data,
                $"{exe} uses its own layout without a declared directory");
            var empty = new VersionContractContext { InstallDir = root };
            var missing = LauncherVersionContract.BuildLaunchPlan(declared, empty, out error) ?? throw new Exception(error);
            var cold = LauncherVersionContract.BuildPrecompilePlan(declared, empty, out error) ?? throw new Exception(error);
            check(missing.Env[key] == original && cold.Env[key] == original,
                $"{exe} missing data context cannot produce a drive-relative directory");
            var custom = LauncherVersionContract.BuildLaunchPlan(Version(new() { [key] = other }), context, out error)
                ?? throw new Exception(error);
            check(LauncherSaves.ResolveRuntimeSavesDir(custom.Env, data) == Saves(other),
                $"{exe} explicit runtime path takes precedence over defaults");
            var lowercase = LauncherVersionContract.BuildLaunchPlan(Version(new() { [key.ToLowerInvariant()] = other }), context, out error)
                ?? throw new Exception(error);
            check(LauncherSaves.ResolveRuntimeSavesDir(lowercase.Env, data) == Saves(other),
                $"{exe} Windows environment casing does not create a conflicting fallback");

            var old = new Dictionary<string, string>
            {
                [legacy] = other, [alias + "_HOME"] = other, [key] = original, ["XDG_CACHE_HOME"] = other,
            };
            check(LauncherSaves.ResolveRuntimeSavesDir(old, data) == Saves(original),
                $"{exe} ignores a stale alias listed before the contract key");
            check(LauncherSaves.ResolveRuntimeSavesDir(old.Reverse().ToDictionary(), data) == Saves(original),
                $"{exe} also honors the contract key before its alias");
            check(LauncherSaves.RouteProfile(old, home, prefix) && old[key] == Path.Combine(home, "data") &&
                old[legacy] == old[key] && old[alias + "_HOME"] == home && old["XDG_CACHE_HOME"] == other &&
                LauncherSaves.ResolveRuntimeSavesDir(old, data) == profile,
                $"{exe} launch and cloud baseline use the selected profile");
            var aliasOnly = new Dictionary<string, string> { [legacy] = other };
            check(LauncherSaves.RouteProfile(aliasOnly, home, alias) && aliasOnly[key] == Path.Combine(home, "data") &&
                aliasOnly[legacy] == aliasOnly[key], $"{exe} upgrades an alias-only profile plan");
        }

        await CheckProfileAsync(check);
        string target = Path.Combine(root, "runtime");
        var mixed = new Dictionary<string, string> { ["COROQ_DATA_DIR"] = target, ["BOGDY_DATA_DIR"] = other };
        var before = mixed.ToArray();
        check(!LauncherSaves.RouteProfile(mixed, home, "COROQ") && mixed.SequenceEqual(before) &&
            LauncherSaves.ResolveRuntimeSavesDir(mixed, data).Length == 0,
            "conflicting ports cannot select an arbitrary write target");
        const string coroq = "EternalEXE/coroq", slot = "SARC0001~0123456789abcdef";
        var settings = new LauncherSettings { Ui = { SelectedRepo = coroq } };
        string source = fixture(Saves(other), slot, "source");
        string existing = fixture(Saves(target), slot, "current");
        LauncherSaves.TryMarkActiveSlot(settings, coroq, Saves(other), slot, () => true);
        var refused = await LaunchSavePreparation.ApplyAsync(settings, coroq, mixed, "coroq-engine.exe",
            () => throw new Exception(), _ => throw new Exception(), () => true, default);
        check(refused.Failure?.FailureOperation == "SaveInvalid" && File.ReadAllText(existing) == "current" &&
            File.ReadAllText(source) == "source" && LauncherSaves.PendingSlotSourceFor(settings, coroq) == Saves(other),
            "ambiguous routing preserves both same-numbered slots and the pending choice");
        var wrong = new Dictionary<string, string> { ["LARP_DATA_DIR"] = other };
        var aliases = new Dictionary<string, string> { ["VODKA_DATA_DIR"] = other, ["TEQUILA_DATA_DIR"] = target };
        check(LauncherSaves.ResolveRuntimeSavesDir(aliases, data).Length == 0,
            "disagreeing aliases without a real key cannot choose a write target");
        check(!LauncherSaves.RouteProfile(wrong, home, "BOGDY") && wrong.Single().Value == other,
            "an unrelated port key cannot authorize profile routing");
        check(!LauncherSaves.RouteProfile(wrong, Path.Combine(root, "missing"), "LARP") && wrong.Single().Value == other,
            "an absent profile cannot redirect any environment keys");
        var generic = new Dictionary<string, string> { ["LARP_DATA_DIR"] = other, ["DARNER_DATA_DIR"] = other, ["DARNER_HOME"] = other };
        check(LauncherSaves.RouteProfile(generic, home, "GAME") && generic["DARNER_HOME"] == home &&
            LauncherSaves.ResolveRuntimeSavesDir(generic, data) == profile,
            "custom launch still supports the shared legacy layout");
    }

    private static async Task CheckProfileAsync(Action<bool, string> check)
    {
        int id = Random.Shared.Next(100000000, int.MaxValue);
        string home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, id);
        if (Path.Exists(home)) throw new IOException("A fresh profile is required.");
        string profile = LauncherSaves.ProfileSaves(home);
        Directory.CreateDirectory(profile);
        try
        {
            foreach (var (repo, exe, key) in new[]
            {
                ("EternalEXE/coroq", "coroq-engine.exe", "COROQ_DATA_DIR"),
                ("ByBogdy/victory-bogdy", "victory-amd.exe", "BOGDY_DATA_DIR"),
                ("Beer-XOF/Beer", "beer.exe", "BEER_DATA_DIR"),
                ("ka1qux/clancy-larp", "clancy.exe", "CLANCY_DATA_DIR"),
                ("gamingwithhomie/larp", "larp.exe", "LARP_DATA_DIR"),
            })
            {
                string initial = LauncherSaves.UsesDirectDataDir(repo) ? LauncherPaths.DataDir : Path.Combine(LauncherPaths.DataDir, "data");
                var plan = new LaunchPlan { Exe = exe, Env = { [key] = initial } };
                var settings = new LauncherSettings { Ui = { SelectedRepo = repo } };
                var baseline = CloudSaveRun.Capture(settings, repo, plan, default);
                check(baseline?.Scope.Root == Path.Combine(initial, "7952987A", "saves"),
                    $"{exe} initial save and cloud roots agree");
                settings.Saves.Profile = id;
                var routed = await LaunchSavePreparation.ApplyAsync(settings, repo, plan.Env, exe,
                    () => throw new Exception(), _ => throw new Exception(), () => true, default);
                check(routed == default && plan.Env[key] == Path.Combine(home, "data") &&
                    LauncherSaves.ResolveSavesDirFor(settings, repo) == profile &&
                    LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir) == profile &&
                    !baseline!.Matches(settings) && CloudSaveRun.Capture(settings, repo, plan, default)?.Scope.Root == profile,
                    $"{exe} profile switch binds the runtime, preview and cloud baseline to the same data folder");
            }
        }
        finally
        {
            Directory.Delete(profile);
            Directory.Delete(Path.GetDirectoryName(profile)!);
            Directory.Delete(Path.Combine(home, "data"));
            Directory.Delete(home);
        }
    }
}
