using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Plugins;

// 启动器侧「分构建 + 下载 + 卸载」的契约检查：
//   1. repos.json 的 builds[] 解析（含旧版单 executable 回落与坏条目跳过）；
//   2. 显卡匹配只按 model > architecture > vendor > 通用，未知硬件不硬猜；
//   3. 下载端点的 Range 续传、429 额度、401 授权、SHA-256 校验与复用；
//   4. 卸载：目录安全判定、着色器开关、"删不掉就不清登记"的顺序。
//
// 卸载检查要跑真实的文件操作，所以先用 LAUNCHER_VI_DATA 把数据目录指到临时区
// （必须在任何代码第一次读 LauncherPaths.DataDir 之前设置）。
string removalRoot = Path.Combine(Path.GetTempPath(), "launcher-removal-checks-" + Guid.NewGuid().ToString("N"));
string removalDataDir = Path.Combine(removalRoot, "data");
Directory.CreateDirectory(removalDataDir);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", removalDataDir);

int passed = 0;
int failures = 0;
if (args is ["--darner-launch"])
{
    try
    {
        DarnerLaunchChecks.Run(removalRoot, Check);
        Console.WriteLine($"Darner launch: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}
if (args is ["--wingvin"])
{
    try
    {
        WingVInChecks.Run(removalRoot, Check);
        Console.WriteLine($"WingVIn: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}
await GraphicsReviewChecks.RunAsync(Check);

void Check(bool condition, string name)
{
    if (condition) { passed += 1; return; }
    failures += 1;
    Console.Error.WriteLine($"FAIL {name}");
}

{
    const string name = "Test/Port";
    Check(CustomRepositoryLookup.Normalize("https://github.com/Test/Port.git", value => value == name) == name &&
        CustomRepositoryLookup.Normalize("https://github.com/Test/Port?bad=1", value => value == name) == "", "custom repository URL");
    var populated = new RepositoryCatalog { Repositories = [new() { Repo = name }] };
    var empty = new RepositoryCatalog();
    var snapshots = new PublishedSnapshot<RepositoryCatalog> { Current = populated };
    Check(CustomRepositoryLookup.Choose(name, "1", false, null, name, snapshots.Current)?.Version == "1",
        "unchanged remote keeps selected version");
    Check(CustomRepositoryLookup.Choose("other", "1", false, null, name, snapshots.Current)?.Version == "",
        "different remote clears selected version");
    Check(CustomRepositoryLookup.Choose(name, "1", false, null, name, null) is null, "removed remote rejected");
    Check(CustomRepositoryLookup.Choose(name, "1", false, "local.exe", null, null)?.Repo == LauncherLocalRepository.Id,
        "choose local repository");
    Check(CustomRepositoryLookup.Choose(LauncherLocalRepository.Id, "1", true, null, null, null)?.Repo == "",
        "remove selected local");
    Check(CustomRepositoryLookup.Choose(name, "1", true, null, null, null)?.Version == "1",
        "local removal preserves remote");
    Check(await CustomRepositoryLookup.VerifyAsync(snapshots, name, default, _ => throw new Exception()) == name,
        "custom repository cache hit");
    foreach (bool added in new[] { true, false })
    {
        snapshots.Current = null;
        var response = new TaskCompletionSource<RepositoryCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CustomRepositoryLookup.VerifyAsync(snapshots, name, default, _ => response.Task);
        snapshots.Current = added ? populated : empty;
        response.SetResult(added ? empty : populated);
        Check(await pending == (added ? name : null) && snapshots.Current == (added ? populated : empty),
            $"concurrent catalog wins, added={added}");
    }
    using var closing = new CancellationTokenSource();
    try
    {
        await CustomRepositoryLookup.VerifyAsync(snapshots, name, closing.Token, _ =>
        {
            closing.Cancel();
            return Task.FromResult(populated);
        });
        Check(false, "cancelled lookup accepted");
    }
    catch (OperationCanceledException) { Check(snapshots.Current == empty, "cancelled result discarded"); }
    try { await CustomRepositoryLookup.VerifyAsync(snapshots, name, default, _ => throw new IOException()); }
    catch (IOException) { Check(snapshots.Current == empty, "failed lookup leaves snapshot intact"); }
    Check(CustomRepositoryLookup.Choose(name, "1", false, null, name, snapshots.Current) is null,
        "stale selection rejected after remote disappeared");
    Check(await CustomRepositoryLookup.VerifyAsync(snapshots, name, default, _ => Task.FromResult(populated)) == name,
        "custom repository retry");
}

foreach (string mode in new[] { "normal", "cancel", "revoke", "throw" })
{
    var source = new ModContribution { Arguments = { "--old" },
        Files = { new() { RelativeTarget = "one" }, new() { RelativeTarget = "two" } } };
    var snapshot = LauncherModMerge.Snapshot(source);
    source.Files[0].RelativeTarget = "changed";
    source.Arguments.Clear();
    var targetPlan = new LaunchPlan();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    using var stop = new CancellationTokenSource();
    List<string> written = [];
    bool granted = true;
    List<string> writeFailures = [];
    var operation = LauncherModMerge.ApplyAsync(targetPlan, [new("first", snapshot, []),
        new("peer", new ModContribution { Arguments = { "--peer" } }, [])],
        id => id == "peer" || granted, (_, action) =>
        {
            written.Add(action.RelativeTarget);
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            if (mode == "throw") throw new IOException("disk");
            return "";
        }, (id, reason) => writeFailures.Add(id + reason), stop.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    try
    {
        if (mode == "cancel") stop.Cancel();
        if (mode == "revoke") granted = false;
        Check(!operation.IsCompleted && targetPlan.Args.Count == 0, $"mod write awaits before publication {mode}");
    }
    finally { release.Set(); }
    try { await operation; Check(mode != "cancel", "cancelled mod batch must stop"); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Check(writeFailures.SequenceEqual(mode == "throw" ? new[] { "firstdisk", "firstdisk" } : []), $"mod errors {mode}");
    Check(written.SequenceEqual(mode is "normal" or "throw" ? new[] { "one", "two" } : ["one"]) &&
        targetPlan.Args.SequenceEqual(mode is "normal" or "throw" ? new[] { "--old", "--peer" } :
            mode == "revoke" ? ["--peer"] : []), $"ordered mod writes and live grants {mode}");
}

// Offline preflight. Never start a downloaded executable or write to a game directory.
if (args is ["--check-launch-contracts", var catalogPath])
{
    try
    {
        CheckNvidiaCandidatePorts();
        string document = File.ReadAllText(catalogPath);
        var parsed = RepositoryCatalog.Parse(document);
        var rows = JsonNode.Parse(document)!.AsArray();
        int expected = rows.Sum(r => r!["versions"]!.AsArray().Count);
        int starts = 0, preparations = 0;
        var paths = new VersionContractContext
        {
            InstallDir = Path.Combine(removalRoot, "端口 & builds"),
            DataDir = removalDataDir, GameDir = Path.Combine(removalRoot, "game data"),
            GameExe = Path.Combine(removalRoot, "game data", "game_scarlett_master.exe"),
            CacheDir = Path.Combine(removalRoot, "cache"), Jobs = 4,
        };
        foreach (var record in parsed.Repositories)
        foreach (var version in record.Versions)
        {
            string key = record.Repo + "/" + version.Name;
            var raw = version.ContractSource!.Value.Version.DeepClone().AsObject();
            // Also check which existing entries can opt into the stricter v1 layout.
            if (!raw.ContainsKey("launchContract")) raw["launchContract"] = "standard-v1";
            Check(RepositoryLaunchRequirement.Read(record.Repo, raw).Allowed, key + " entry and workdir");
            Check(!version.InvalidRequiredExtras, key + " required components");
            var play = LauncherVersionContract.BuildLaunchPlan(version, paths, out string startError);
            string entry = Path.Combine(paths.InstallDir, version.Executable?.EntryPoint ?? "");
            Check(play is not null && Path.GetFullPath(play.Exe) == entry &&
                Path.GetFullPath(play.Workdir) == paths.InstallDir, key + " launch " + startError);
            starts++;
            if (version.ShaderCache.Precompile is null) continue;
            var prep = LauncherVersionContract.BuildPrecompilePlan(version, paths, out string prepError);
            Check(prep is not null && Path.GetFullPath(prep.Exe) == entry &&
                Path.GetFullPath(prep.Workdir) == paths.InstallDir, key + " prepare " + prepError);
            preparations++;
        }
        Check(expected > 0 && expected == starts, "catalog parser retained every declared version");
        Console.WriteLine($"Launch contracts: {starts} versions, {preparations} preparations, {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--nerr-native", ..])
{
    try
    {
        if (args.Length > 2)
            throw new ArgumentException("Usage: --nerr-native [repos.json]");
        NerrNativeChecks.Run(removalRoot, Check, args.ElementAtOrDefault(1));
        Console.WriteLine($"Nerr Native: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--enginehook", ..])
{
    try
    {
        if (args.Length > 2)
            throw new ArgumentException("Usage: --enginehook [repos.json]");
        EngineHookChecks.Run(removalRoot, Check, args.ElementAtOrDefault(1));
        Console.WriteLine($"EngineHook: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--local-lmb"])
{
    try
    {
        string bin = Path.Combine(removalRoot, "0.7.0-hotfix2", "universal");
        Directory.CreateDirectory(bin);
        string title = Path.Combine(removalRoot, "游戏 test.exe");
        File.WriteAllText(title, "");
        string port = Path.Combine(bin, "larp.exe");
        File.WriteAllText(port, "");
        string[] Local(string exe, string[] input, string game) =>
            LauncherLocalRepository.BuildEffectiveLaunch(exe, input, removalRoot, game).Arguments;
        Check(Local(port, [], title).Length == 0, "no defaults on unidentified executable");
        File.WriteAllText(Path.Combine(bin, "shader_tune_table.json"), "{}");
        var generated = Local(port, [], title);
        Check(generated.SequenceEqual(["run", title, "--execute"]), "standalone LMB receives run, one game path and --execute");
        Check(Local(port, ["config"], title).SequenceEqual(["config"]), "explicit custom command survives");
        Check(Local(port, ["run", "{gameExe}", "--execute"], title).SequenceEqual(["run", title, "--execute"]), "no duplicate run");
        Check(Local(port, [], title + ".missing").Length == 0, "no automatic command for missing game");
        Check(Local(Path.Combine(bin, "other.exe"), [], title).Length == 0, "other tools are unchanged");
        var prepared = LauncherLarpLaunch.Prepare(new LaunchPlan { Exe = port, Workdir = bin, Args = [.. generated] },
            null, title, removalDataDir);
        Check(prepared.Args.SequenceEqual(["run", title, "--execute"]), "LMB final argv survives preparation");
        Check(!LauncherLarpLaunch.IsPackage(port), "LMB fallback does not opt in to shader heap or recovery changes");
        Console.WriteLine($"local LMB: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args.Length == 0 || args is ["--launcher-requirements"])
{
    try
    {
        const string fixture = """
            [{"repo":"owner/demo","versions":[
              {"name":"3.0.0","minLauncherVersion":"99.0.0","executable":{"assetId":"hi","fileName":"a.exe","sizeBytes":100}},
              {"name":"2.0.0","minLauncherVersion":"1.1.0.1","launchContract":"standard-v1",
               "launch":{"workingDirectory":"{installDir}","executable":"{installDir}/a.exe"},
               "executable":{"assetId":"ok","fileName":"a.exe","entryPoint":"a.exe","sizeBytes":100}},
              {"name":"1.0.0","executable":{"assetId":"old","fileName":"a.exe","sizeBytes":100}}]}]
            """;
        var repo = RepositoryCatalog.Parse(fixture).Repositories.Single();
        var future = repo.Versions[0];
        var compatible = repo.Versions[1];
        Check(repo.Versions.Count == 3 && !future.IsLauncherCompatible &&
            repo.LatestCompatible == compatible && repo.Versions[2].IsLauncherCompatible, "visible versions and default");
        Check(future.LauncherRequirementLabel("zh-CN").Contains("需要更新启动器") &&
            future.LauncherRequirementLabel("en").Contains("99.0.0") &&
            future.LauncherRequirementLabel("zh-TW").Contains("啟動器") &&
            future.LauncherRequirementLabel("ja").Contains("更新"), "localized requirement");
        Check(LauncherRepositoryInstall.PickVersion(repo, future.Name) is null &&
            LauncherRepositoryInstall.PickBuild(future).Build is null, "explicit selection never substitutes a version");
        Check(LauncherRepositoryInstall.PickVersion(repo.WithVersions([future]), null) is null,
            "all gated, no GPU fallback");
        Check(LauncherVersionContract.BuildLaunchPlan(future, new(), out string launchError) is null &&
            launchError.Contains("99.0.0") && LauncherVersionContract.BuildPrecompilePlan(future, new(), out string prepError) is null &&
            prepError == launchError, "block before launch and preparation");
        Check(!future.Requirement.AllowsLegacyFallback && !compatible.Requirement.AllowsLegacyFallback &&
            repo.Versions[2].Requirement.AllowsLegacyFallback, "explicit contract never invokes legacy template");
        var node = compatible.ContractSource!.Value.Version.DeepClone().AsObject();
        bool Allows(string key = "owner/demo") => RepositoryLaunchRequirement.Read(key, node).Allowed;
        Check(Allows() && !RepositoryLaunchRequirement.Read(repo.Repo, node, new Version(1, 1, 0, 0)).Allowed,
            "fourth component enforced");
        foreach (string bad in new[] { "1.1", "1.1.0.0.1", "01.0.0", "", "1.0.65536", "1.0.0-beta", "1.1.0 " })
        {
            node["minLauncherVersion"] = bad;
            Check(!Allows(), "invalid minimum " + bad);
        }
        node["minLauncherVersion"] = null;
        Check(!Allows(), "null is not an omitted minimum");
        node["minLauncherVersion"] = 1;
        Check(!Allows(), "wrong type");
        node["minLauncherVersion"] = "1.1.0";
        Check(Allows(), "three components normalize to zero revision");
        node["launchContract"] = "future-v2";
        Check(!Allows(), "higher launcher version does not imply protocol support");
        node["launchContract"] = "standard-v1";
        node["launch"]!["executable"] = "{installDir}/b.exe";
        Check(!Allows(), "entry mismatch");
        node["name"] = "7.1";
        node["launchContract"] = "nerr-native-v1";
        node["launch"] = JsonNode.Parse("""{"executable":"{installDir}/Nerr.exe","workingDirectory":"{installDir}","arguments":["--play"]}""");
        node["executable"]!["entryPoint"] = "Nerr.exe";
        node["shaderCache"] = JsonNode.Parse("""{"defaultPath":"{cacheDir}/nerr-native","precompile":{"workingDirectory":"{installDir}","arguments":["--prepare"]}}""");
        const string native = "kodachromez/nerr-kodachrome";
        Check(!Allows(native), "native minimum must include the first supported build");
        node["minLauncherVersion"] = "1.1.0.1";
        Check(Allows(native) && !Allows(), "native contract belongs to one repository");
        node["launch"]!["arguments"] = new JsonArray("--play", "--prepare");
        Check(!Allows(native), "native entry requires one switch");
        node.Remove("launchContract");
        Check(!Allows(native), "no implicit native contract for gated versions");

        var ehNode = JsonNode.Parse("""
            {
              "name": "3.3",
              "minLauncherVersion": "2.0.0.3",
              "launchContract": "enginehook-v1",
              "executable": { "assetId": "eh", "fileName": "enginehook.exe", "entryPoint": "enginehook.exe", "sizeBytes": 100 },
              "launch": {
                "executable": "{installDir}/enginehook.exe",
                "workingDirectory": "{installDir}",
                "arguments": ["play", "{gameDir}/game_scarlett_master.exe"],
                "environment": { "ENGINEHOOK_HOME": "{dataDir}/enginehook", "ENGINEHOOK_GAME_DIR": "{gameDir}" }
              },
              "shaderCache": {
                "supported": true,
                "environmentVariable": "ENGINEHOOK_CACHE_DIR",
                "defaultPath": "{cacheDir}",
                "precompile": {
                  "workingDirectory": "{installDir}",
                  "arguments": ["prewarm", "{gameDir}/game_scarlett_master.exe"],
                  "environment": { "ENGINEHOOK_HOME": "{dataDir}/enginehook", "ENGINEHOOK_GAME_DIR": "{gameDir}" }
                }
              }
            }
            """)!.AsObject();
        const string ehRepo = "SavageCore/EngineHook";
        Check(RepositoryLaunchRequirement.Read(ehRepo, ehNode, new Version(2, 0, 0, 3)).Allowed,
            "enginehook-v1 allowed at 2.0.0.3");
        Check(!RepositoryLaunchRequirement.Read(ehRepo, ehNode, new Version(2, 0, 0, 2)).Allowed,
            "enginehook-v1 blocked below 2.0.0.3");
        Check(!RepositoryLaunchRequirement.Read("owner/demo", ehNode, new Version(2, 0, 0, 3)).Allowed,
            "enginehook-v1 belongs only to EngineHook repos");
        ehNode["minLauncherVersion"] = "2.0.0.2";
        Check(!RepositoryLaunchRequirement.Read(ehRepo, ehNode, new Version(2, 0, 0, 3)).Allowed,
            "enginehook-v1 rejects minimum below 2.0.0.3");
        ehNode["minLauncherVersion"] = "2.0.0.3";
        ehNode["launch"]!["environment"]!["ENGINEHOOK_DATA_DIR"] = "{dataDir}/data";
        Check(!RepositoryLaunchRequirement.Read(ehRepo, ehNode, new Version(2, 0, 0, 3)).Allowed,
            "enginehook-v1 rejects forbidden ENGINEHOOK_DATA_DIR");
        ehNode["launch"]!["environment"]!.AsObject().Remove("ENGINEHOOK_DATA_DIR");
        ehNode.Remove("launchContract");
        Check(!RepositoryLaunchRequirement.Read(ehRepo, ehNode, new Version(2, 0, 0, 3)).Allowed,
            "no implicit enginehook contract for gated versions");
        if (args.Length > 0)
        {
            Console.WriteLine($"Launcher requirements: {passed} passed, {failures} failed");
            return failures == 0 ? 0 : 1;
        }
    }
    finally { if (args.Length > 0) Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--catalog-routes"])
{
    try
    {
        const string suggestions = """
            {"repos":[
              {"repo":"owner/legacy","versions":[{"name":"1","executable":{"assetId":"1","fileName":"a.exe","sizeBytes":1}}]},
              {"repo":"owner/bad","recommendedFor":"amd","versions":[{"name":"1","executable":{"assetId":"2","fileName":"b.exe","sizeBytes":1}}]},
              {"repo":"owner/future","recommendedFor":["nvidia"],"versions":[{"name":"1","minLauncherVersion":"99.0.0",
                "executable":{"assetId":"3","fileName":"c.exe","sizeBytes":1}}]},
              {"repo":"owner/mismatch","recommendedFor":["amd"],"gpuVendor":"AMD","versions":[{"name":"1",
                "gpuCompatibility":{"vendors":["Nvidia"]},"executable":{"assetId":"4","fileName":"d.exe","sizeBytes":1}}]},
              {"repo":"owner/shared","recommendedFor":[" NVIDIA ","amd","AMD",null,7,{},false,"unknown"],"versions":[{"name":"1",
                "executable":{"assetId":"5","fileName":"e.exe","sizeBytes":1}}]},
              {"repo":"owner/second","recommendedFor":["amd","Intel"],"versions":[{"name":"1","builds":[
                {"id":"u","gpuCompatibility":{"vendors":["AMD","Intel"]},"executable":{"assetId":"6","fileName":"f.exe","sizeBytes":1}}]}]}
            ]}
            """;
        var vendorRows = RepositoryCatalog.Parse(suggestions).Repositories;
        Check(vendorRows.Count == 6 && vendorRows[0].RecommendedFor.Count == 0 && vendorRows[1].RecommendedFor.Count == 0 &&
              vendorRows[4].RecommendedFor.SequenceEqual(["nvidia", "amd"]) && vendorRows[4].Categories.Count == 0,
              "optional recommendations ignore bad fields and never add supported GPU tags");
        Check(RepositoryRecommendations.Select(vendorRows, ["AMD"]).SetEquals(["OWNER/shared"]) &&
              RepositoryRecommendations.Select(vendorRows, ["nvidia"]).SetEquals(["owner/shared"]) &&
              RepositoryRecommendations.Select(vendorRows, ["intel"]).SetEquals(["owner/second"]),
              "first eligible recommendation per brand skips incompatible builds and future launchers");
        Check(RepositoryRecommendations.Select(vendorRows, []).SetEquals(["owner/shared", "owner/second"]) &&
              RepositoryRecommendations.Select(vendorRows, ["intel", "amd"]).Count == 2 &&
              RepositoryRecommendations.Select(vendorRows, ["nvidia", "amd"]).Count == 1 &&
              RepositoryRecommendations.Select(vendorRows, ["unknown"]).Count == 0,
              "all and multi-brand filters deduplicate shared recommendations");
        Check(RepositoryRecommendations.Select(vendorRows.Skip(5), ["amd"]).SetEquals(["owner/second"]),
              "hidden rows cannot consume a recommendation");
        vendorRows[4].Versions[0].Retired = true;
        Check(RepositoryRecommendations.Select(vendorRows, ["nvidia"]).Count == 0 &&
              RepositoryRecommendations.Select(vendorRows, ["amd"]).SetEquals(["owner/second"]),
              "retired contracts cannot retain a recommendation");

        const string body = """
            [{"repo":"owner/demo","recommendedFor":["nvidia"],"versions":[{"name":"v1","builds":[{"id":"u","executable":{
             "assetId":"a1","fileName":"a.exe","sizeBytes":10,
             "sha256":"59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b"}}]}]},
             {"repo":"owner/soon","recommendedFor":["amd"],"previewOnly":true,"versions":[]}]
            """;
        var requests = new List<(Uri Route, string? Etag)>();
        string mode = "tls";
        using var client = new HttpClient(new FixtureHttpHandler(async (request, token) =>
        {
            var route = request.RequestUri!;
            requests.Add((route, request.Headers.IfNoneMatch.FirstOrDefault()?.Tag));
            if (mode == "invalid")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (mode == "offline")
                throw new HttpRequestException(HttpRequestError.NameResolutionError);
            if (route.Host != "fixture.test")
            {
                string current = RepositoryLaunchRequirement.Current.ToString(4);
                Check(request.Headers.GetValues("X-Launcher-Version").Single() == current &&
                    request.Headers.UserAgent.ToString() == "LauncherVI/" + current, "real version on catalog request");
            }
            else Check(!request.Headers.Contains("X-Launcher-Version"), "no tag on custom catalog");
            if (route.AbsolutePath == LauncherCatalogRoutes.RepositoryV2Path && mode != "native")
            {
                if (mode == "slow")
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                if (mode == "bad")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") };
                if (mode == "unexpected304")
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                if (mode == "duplicate")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"repos":[],"repos":[]}""") };
                throw new HttpRequestException(HttpRequestError.SecureConnectionError);
            }
            if (request.Headers.IfNoneMatch.Any())
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            string responseBody = mode == "native" ? body.Replace("nvidia", "intel") : body;
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseBody) };
            ok.Headers.ETag = new("\"mirror\"");
            return ok;
        }));
        var api = new RepositoryDownloader(client);
        Check(api.LoadListing() is null, "first run has no listing cache");
        var live = await api.FetchCatalogAsync(CancellationToken.None, allowOffline: false);
        Check(requests.Count == 2 && requests[0].Route.AbsolutePath == LauncherCatalogRoutes.RepositoryV2Path &&
              requests[1].Route.AbsoluteUri == RepositoryDownloader.CatalogUrl &&
              live.Find("owner/demo") is not null, "first run succeeds via mirror after TLS failure");
        Check(api.LoadListing() is { Repositories.Count: 1, Previews.Count: 1 } &&
              LauncherRepositoryContractCache.LoadOffline() is null, "complete listing is separate from launch contracts");
        Check(api.LoadListing() is { Repositories: [var cachedRow], Previews: [var previewRow] } &&
              cachedRow.RecommendedFor.SequenceEqual(["nvidia"]) && previewRow.RecommendedFor.Count == 0,
              "listing preserves recommendations without promoting previews");
        var refreshed = await api.RefreshCatalogIfChangedAsync(live, CancellationToken.None);
        Check(refreshed.NotModified && !refreshed.UsedFallback && requests[^2].Etag is null &&
              requests[^1].Etag == "\"mirror\"", "ETag is only sent to its issuing origin");
        foreach (string issue in new[] { "bad", "unexpected304", "duplicate", "slow" })
        {
            mode = issue;
            int requestCount = requests.Count;
            await api.FetchCatalogAsync(CancellationToken.None, timeout: TimeSpan.FromSeconds(1));
            Check(requests.Count == requestCount + 2, issue + " primary leaves time for a mirror");
        }
        mode = "native";
        int v2Start = requests.Count;
        var changedHints = await api.RefreshCatalogIfChangedAsync(live, CancellationToken.None);
        Check(changedHints.Updated && changedHints.Catalog?.Find("owner/demo")?.RecommendedFor is ["intel"] &&
              api.LoadListing()?.Find("owner/demo")?.RecommendedFor is ["intel"],
              "a recommendation-only response change refreshes the live and cached listing");
        Check(requests.Count == v2Start + 1 && requests[^1].Etag is null &&
            requests[^1].Route.AbsolutePath == LauncherCatalogRoutes.RepositoryV2Path,
            "prefer v2 and never forward a legacy ETag to the new route");
        mode = "slow";
        using var cancel = new CancellationTokenSource(50);
        int started = requests.Count;
        try { await api.FetchCatalogAsync(cancel.Token); Check(false, "caller cancellation propagated"); }
        catch (OperationCanceledException) { Check(requests.Count == started + 1, "no retry on cancellation"); }
        mode = "invalid";
        try { await api.FetchCatalogAsync(CancellationToken.None); Check(false, "empty catalog rejected"); }
        catch (InvalidDataException) { Check(api.LoadListing() is not null, "empty catalog cannot evict listing"); }
        mode = "offline";
        try { await api.FetchCatalogAsync(CancellationToken.None, allowOffline: false); Check(false, "no deployments from cache"); }
        catch (HttpRequestException) { Check(api.LoadListing() is not null, "live-only request cannot use a cached catalog"); }
        var down = await api.RefreshCatalogIfChangedAsync(null, CancellationToken.None);
        Check(down.UsedFallback && down.Catalog is null, "browse-only listing never serves as launch contract");
        var custom = new RepositoryDownloader(client, catalogUrl: "https://fixture.test/catalog");
        started = requests.Count;
        try { await custom.FetchCatalogAsync(CancellationToken.None); Check(false, "custom request cannot escape"); }
        catch (HttpRequestException) { Check(requests.Count == started + 1 && custom.LoadListing() is null, "custom endpoint isolated"); }
        string file = RepositoryDownloader.ListingFile;
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8));
        Check(api.LoadListing() is null, "expired listing rejected");
        File.AppendAllText(file, " ");
        Check(api.LoadListing() is null, "corrupt listing rejected");

        // Different downloader instances share only the wire body, not mutable deployment state.
        int sent = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pooled = new CatalogHttpClient(new FixtureHttpHandler(async (request, token) =>
        {
            int n = Interlocked.Increment(ref sent);
            string version = RepositoryLaunchRequirement.Current.ToString(4);
            Check(request.Headers.GetValues("X-Launcher-Version").Single() == version &&
                request.Headers.UserAgent.ToString() == "LauncherVI/" + version, "GET and HEAD carry the same launcher version");
            if (n == 1)
            {
                Check(request.Method == HttpMethod.Get, "main cold start skips HEAD");
                entered.SetResult();
                await releaseRead.Task.WaitAsync(token);
            }
            else if (n is 4 or 6)
                Check(request.Method == HttpMethod.Get && !request.Headers.IfNoneMatch.Any(),
                    "changed HEAD requires the new body, never its validator");
            else
            {
                Check(request.Method == HttpMethod.Head &&
                    request.Headers.IfNoneMatch.Single().Tag == (n == 7 ? "\"v2\"" : "\"v1\""),
                    "HEAD validates the caller's current catalog, even if another browser already fetched a newer one");
                if (n == 2) return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(request.Method == HttpMethod.Head ? "" :
                    n == 1 ? body : body.Replace("nvidia", "intel")) };
            ok.Headers.ETag = new(n == 1 ? "\"v1\"" : "\"v2\"");
            return ok;
        }));
        Task<RepositoryCatalog> Read(bool browse = true, CancellationToken token = default) =>
            new RepositoryDownloader(pooled).FetchCatalogAsync(token, allowOffline: browse);
        var firstRead = Read();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var otherRead = Read();
        using var abandon = new CancellationTokenSource();
        var cancelledRead = Read(token: abandon.Token);
        abandon.Cancel();
        try { await cancelledRead; Check(false, "cancelled queue must not publish"); }
        catch (OperationCanceledException) { Check(sent == 1, "queued browser cancels independently"); }
        var deployRead = Read(browse: false);
        releaseRead.SetResult();
        var firstLive = await firstRead;
        var otherLive = await otherRead;
        var checkedLive = await deployRead;
        Check(sent == 2 && !ReferenceEquals(firstLive, otherLive) &&
              checkedLive.Find("owner/demo")?.RecommendedFor is ["nvidia"],
              "coalesce concurrent reads but deployment still revalidates with a fresh HTTP request");
        var updated = await Read(browse: false);
        Check(sent == 4 && updated.Find("owner/demo")?.RecommendedFor is ["intel"],
              "new online contract replaces response on next deployment");
        var staleRefresh = await new RepositoryDownloader(pooled).RefreshCatalogIfChangedAsync(firstLive, default);
        Check(sent == 6 && staleRefresh.Updated && staleRefresh.Catalog?.Find("owner/demo")?.RecommendedFor is ["intel"],
              "explicit older contract receives the changed response");
        var matchedRefresh = await new RepositoryDownloader(pooled).RefreshCatalogIfChangedAsync(updated, default);
        Check(sent == 7 && matchedRefresh.NotModified && ReferenceEquals(updated, matchedRefresh.Catalog),
              "matching HEAD 200 preserves the caller's validated catalog");

        using var stopHead = new CancellationTokenSource();
        int cancellationRequests = 0;
        using var duringHead = new CatalogHttpClient(new FixtureHttpHandler((request, _) =>
        {
            ++cancellationRequests;
            Check(request.Method == HttpMethod.Head, "known caller ETag can validate on a fresh connection");
            stopHead.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        }));
        try
        {
            await new RepositoryDownloader(duringHead).RefreshCatalogIfChangedAsync(updated, stopHead.Token);
            Check(false, "late HEAD must observe cancellation");
        }
        catch (OperationCanceledException) { Check(cancellationRequests == 1, "no fallback GET after cancellation"); }

        int restarts = 0;
        using var interrupted = new CatalogHttpClient(new FixtureHttpHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref restarts) == 1) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }));
        using var stopFirst = new CancellationTokenSource();
        var interruptedRead = new RepositoryDownloader(interrupted).FetchCatalogAsync(stopFirst.Token);
        var remaining = new RepositoryDownloader(interrupted).FetchCatalogAsync(default);
        stopFirst.Cancel();
        try { await interruptedRead; Check(false, "cancelled initiator must not publish"); }
        catch (OperationCanceledException) { }
        Check((await remaining.WaitAsync(TimeSpan.FromSeconds(3))).Find("owner/demo") is not null && restarts == 2,
              "remaining browser can retry when the initiator cancels");
        Console.WriteLine($"Repository catalog routes: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--game-setting-pins"])
{
    try
    {
        GameSettingPinChecks.Run(removalDataDir, Check);
        Console.WriteLine($"Game setting pins: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--bogdy"])
{
    try
    {
        var bogdy = LauncherPortProfiles.ResolveForRepo("ByBogdy/victory-bogdy")!;
        Check(bogdy.Id == "victory-bogdy" && LauncherPortProfiles.ResolveForRepo("other/victory-bogdy") is null,
            "Bogdy matches only the published repository");
        string path = LauncherPortIniStore.ResolveSettingsIniPath(bogdy, removalDataDir);
        Check(path == Path.Combine(removalDataDir, "data", "7952987A", "settings.ini"),
            "Bogdy shares F10 settings under BOGDY_DATA_DIR");
        Check(bogdy.FindOption("frame_generation")!.Choices.Select(c => c.Value).SequenceEqual(["default", "off", "2x"]),
            "Bogdy offers only Radeon frame generation modes");
        Check(bogdy.FindOption("anisotropy") is { Target: "ini", Section: "textures" },
            "anisotropy is a texture setting");
        var doc = PortIniDocument.Parse("[picture]\ncustom = keep\n");
        foreach (var o in bogdy.AllOptions().Where(o => o.Target == "ini"))
        {
            Check(o.DefaultValue == "default" && o.Choices.Any(c => c.Value == o.DefaultValue),
                o.Key + " supports engine defaults");
            doc.SetOrElide(o.Section, o.TargetKey, o.Choices.Last().Value);
        }
        Check(LauncherPortIniStore.SaveSettings(bogdy, doc, out var problem, removalDataDir), "save Bogdy " + problem);
        doc = LauncherPortIniStore.LoadSettings(bogdy, removalDataDir);
        Check(doc.Get("picture", "frame_rate") == "unlimited" && doc.Get("textures", "anisotropy") == "16x"
              && doc.Get("picture", "custom") == "keep", "F10 settings round-trip without replacing unrelated keys");
        doc.SetOrElide("picture", "frame_rate", "default");
        Check(doc.Get("picture", "frame_rate") is null, "restore engine default");
        var plan = new LaunchPlan { Args = ["run", "game.exe", "--execute"], Env = { ["BOGDY_DATA_DIR"] = "keep" } };
        var overrides = new Dictionary<string, string>();
        var baseline = LauncherPortProfiles.ApplyToLaunchPlan(bogdy, plan, overrides, removalRoot, removalDataDir, removalRoot);
        Check(baseline.Args.SequenceEqual(plan.Args) && baseline.Env.SequenceEqual(plan.Env), "defaults leave the launch plan intact");
        overrides["console"] = "series-s";
        overrides["unimplemented"] = "zero";
        var changed = LauncherPortProfiles.ApplyToLaunchPlan(bogdy, plan, overrides, removalRoot, removalDataDir, removalRoot);
        Check(changed.Args.SequenceEqual(["run", "game.exe", "--execute", "--console", "series-s", "--unimplemented", "zero"])
              && changed.Env.SequenceEqual(plan.Env), "both legacy options emit once and preserve paths");
        Console.WriteLine($"Bogdy: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--graphics-advice"])
{
    try
    {
        var advicePayload = """{"estimate":{"recommendation":{"avgFps":32.5,"targetFps":30,"resolution":"1080p","consoleProfile":"series-s","upscaler":"fsr-balanced","rayTracing":"off","env":"untrusted"}}}"""u8.ToArray();
        foreach (var profile in LauncherPortProfiles.BuiltInProfiles)
        {
            var advice = PortGraphicsAdvice.Parse(advicePayload, profile);
            Check(advice != null && advice.Values.Count > 0 && !advice.Values.ContainsKey("env"), profile.Id + " only consumes supported settings");
            Check(advice != null && advice.Values.All(item => profile.AllOptions().Any(o => o.Key == item.Key &&
                (LauncherPortProfiles.IsBooleanKind(o.Kind) || o.Choices.Any(c => c.Value == item.Value)))), profile.Id + " values belong to local profile");
            Check(PortGraphicsAdvice.Parse("""{"estimate":null}"""u8.ToArray(), profile) == null, profile.Id + " missing estimates leave settings alone");
        }
        var wing = LauncherPortProfiles.FindById("wingvin")!;
        var display = PortGraphicsAdvice.Parse(advicePayload, wing)!.Values;
        Check(display.Count == 3 && display["display.output"] == "1920x1080" &&
            display["title.console"] == "series-s" && display["display.ray_tracing"] == "off",
            "WingVIn maps explicit graphics choices without guessing an FSR backend");
        var vodka = LauncherPortProfiles.FindById("vodka")!;
        var recommended = PortGraphicsAdvice.Parse(advicePayload, vodka)!.Values;
        Check(recommended["resolution"] == "1920x1080" && recommended["console"] == "series-s" &&
            recommended["upscaler"] == "fsr" && recommended["upscaler_mode"] == "balanced" && !recommended.ContainsKey("rt"),
            "VODKA maps the full preset without changing hardware-only RT");
        Check(PortGraphicsAdvice.Parse("""{"estimate":{"recommendation":{"avgFps":32,"targetFps":30,"resolution":"invalid","upscaler":"invalid"}}}"""u8.ToArray(), vodka) == null,
            "No supported options means no Apply");
        var mapped = PortGraphicsAdvice.Map(vodka, 32.5, 30, "1080p", "series-s", "off", "fsr-balanced")!;
        Check(mapped.Values.SequenceEqual(recommended), "estimate and first launch map the same supported graphics");
        Check(PortGraphicsAdvice.Map(vodka, double.NaN, 30, "1080p", "", "", "") is null &&
              PortGraphicsAdvice.Map(vodka, 32, 90, "1080p", "", "", "") is null, "reject malformed requests");
        var storedValues = new Dictionary<string, string> { ["console"] = "series-x", ["upscaler"] = "dlss" };
        var diff = mapped.Changes(vodka, storedValues, null, (_, _) => true);
        Check(diff.Any(item => item.Option.Key == "console" && item.Before == "series-x" &&
            item.Proposed == "series-s") && storedValues["console"] == "series-x", "preview is read-only");
        Check(!mapped.Changes(vodka, storedValues, null, (o, _) => o.Key != "upscaler")
            .Any(item => item.Option.Key is "upscaler" or "upscaler_mode"), "never retune the wrong upscaler");
        Check(mapped.Changes(vodka, storedValues, null, (_, _) => false).Count == 0, "empty trial if all options are protected");

        Check(ScoutRecommendations.SameGpu("NVIDIA GeForce RTX 4060", "RTX4060"), "GPU vendor aliases");
        Check(!ScoutRecommendations.SameGpu("RTX 4060", "RTX 4060 Laptop GPU") &&
            !ScoutRecommendations.SameGpu("RTX 4060", "RTX 4060 Ti") &&
            !ScoutRecommendations.SameGpu("RTX 4060", "RTX 4060 SUPER"), "mobile and model variants stay distinct");
        Check(!ScoutRecommendations.SameGpu("", "") && !ScoutRecommendations.SameGpu("AMD Radeon", "AMD Radeon"),
            "generic or unknown GPUs cannot claim measurements");
        ScoutRecommendations.Evidence Row(string name, double? local, int samples, double? fps, double? normalized = null)
            => new(name, local, samples, fps, normalized, null, 0, null);
        var picks = ScoutRecommendations.Rank([Row("A", null, 3, 120), Row("B", null, 20, 66, 52),
            Row("C", null, 20, 50, 64), Row("Local", 32, 0, null), Row("Tiny", null, 2, 300)]);
        Check(picks.Select(p => p.Repo).SequenceEqual(["Local", "C", "B"]) && picks[1].Median == 50,
            "prioritize local results, prefer comparable samples, display native FPS");
        Check(ScoutRecommendations.Rank([Row("bad", double.PositiveInfinity, 8, double.NaN),
            Row("tiny", null, 2, 90), Row("zero", 0, 0, 0)]).Length == 0, "no recommendations without evidence");
        Check(ScoutRecommendations.Rank([Row("A", null, 5, 45), Row("a", null, 5, 50)]).Length == 1,
            "one result per repository");
        Console.WriteLine($"Graphics advice: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--vodka-09"])
{
    try
    {
        Vodka09Checks.Run(removalDataDir, Check);
        Console.WriteLine($"VODKA 0.9: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--vodka-console"])
{
    try
    {
        VodkaConsoleChecks.Run(removalDataDir, Check);
        Console.WriteLine($"VODKA console presets: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--download-404"])
{
    try
    {
        await DownloadRetryChecks.CheckPublicDownload404Async(Check);
        Console.WriteLine($"Public download 404: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--upgrade-cleanup"])
{
    try
    {
        await RepositoryUpgradeCleanupChecks.RunAsync(Check);
        Console.WriteLine($"Upgrade cleanup: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--repository-deployment"])
{
    try
    {
        await RepositoryDeploymentChecks.RunAsync(Check);
        Console.WriteLine($"Repository deployment: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--download-cache"])
{
    try
    {
        int transfers = 0;
        var content = "verified-build"u8.ToArray();
        using var client = new HttpClient(new FixtureHttpHandler((_, _) =>
        {
            transfers++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }));
        var repository = new RepositoryDownloader(client, "http://127.0.0.1:1");
        var package = new RepositoryBuildAsset
        {
            AssetId = "cache-demo", FileName = "port.exe", SizeBytes = content.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()
        };
        var deploy = Path.Combine(removalRoot, "ports");
        Task<RepositoryDownloadOutcome> Fetch(string version) => repository.DownloadAsync(package,
            Path.Combine(deploy, version), null, null, default, deployRoot: deploy, reusePackage: true);
        var firstInstall = await Fetch("v1");
        var secondInstall = await Fetch("v2");
        Check(!firstInstall.Reused && secondInstall.Reused && transfers == 1 &&
            File.ReadAllBytes(secondInstall.File).SequenceEqual(content), "two builds, one transfer");
        Check(!DownloadPackageCache.CanChoose(Path.Combine(deploy, "v1"), deploy),
            "cache location inside a build must be rejected");
        string external = Path.Combine(removalRoot, "other-drive");
        Check(await DownloadPackageCache.MoveAsync(external), "move verified package");
        Check(LauncherRepositoryRemoval.SafetyRefusal(external, removalDataDir, "").Length > 0 &&
              LauncherRepositoryRemoval.SafetyRefusal(DownloadPackageCache.DefaultRoot, removalDataDir, "").Length > 0 &&
              LauncherRepositoryRemoval.SafetyRefusal(LauncherPaths.ExtrasCacheDir, removalDataDir, "").Length > 0,
            "protect external, original and legacy caches");
        var oldPlan = new RepositoryRemovalPlan("test", [external], []);
        Check(!LauncherRepositoryRemoval.Execute(oldPlan).Ok && !LauncherRepositoryRemoval.Execute(oldPlan, _ => { }).Ok &&
            DownloadPackageCache.Contains(package.Sha256), "stale removal plans cannot take out a relocated cache");
        File.WriteAllBytes(Path.Combine(DownloadPackageCache.Location, package.Sha256 + ".bin"), new byte[content.Length]);
        Check(!(await Fetch("v3")).Reused && transfers == 2 && (await Fetch("v4")).Reused,
            "changed package fetched once, then reused");
        using var late = new CancellationTokenSource();
        var lateBody = "post-publish-cancellation"u8.ToArray();
        using var lateClient = new HttpClient(new FixtureHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(lateBody) })));
        var lateCatalog = RepositoryCatalog.Parse($$"""
            [{"repo":"test/late","versions":[{"name":"v1","builds":[
              {"id":"default","executable":{"assetId":"late-asset","fileName":"late.exe",
                "sizeBytes":{{lateBody.Length}},"sha256":"{{Convert.ToHexString(SHA256.HashData(lateBody))}}",
                "entryPoint":"late.exe"} }
            ]}]}]
            """);
        var lateSettings = new LauncherSettings();
        var lateFile = Path.Combine(lateSettings.RepoDirFor("test/late", "v1", "default"), "late.exe");
        var onPublish = new InlineProgress<(long, long)>(_ => { if (File.Exists(lateFile)) late.Cancel(); });
        var lateResult = await LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, lateCatalog, lateSettings,
            new RepositoryDownloader(lateClient, "http://127.0.0.1:1"), "test/late", "v1", null, onPublish, late.Token);
        Check(late.IsCancellationRequested && lateResult.Build != null && File.Exists(lateFile) &&
            LauncherInstalledBuilds.IsVersionInstalled("test/late", "v1"),
            $"cancellation after publishing a verified executable cannot skip build registration: {lateResult.Failure}");

        Console.WriteLine($"Download cache: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

if (args is ["--contracts"])
{
    try
    {
        await CheckRepositoryContractsAsync();
        Console.WriteLine($"Repository contracts: {passed} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }
    finally { Directory.Delete(removalRoot, recursive: true); }
}

try
{
    await DownloadRetryChecks.RunAsync(removalRoot, Check);
    await AdaptiveDownloadChecks.RunAsync(removalRoot, Check);
}
finally
{
    if (args is ["--download-retry"]) Directory.Delete(removalRoot, recursive: true);
}
if (args is ["--download-retry"])
{
    Console.WriteLine($"Download retry: {passed} passed, {failures} failed");
    return failures == 0 ? 0 : 1;
}

// Local argv is one nonblank line per argument, including literal shell metacharacters.
string[] localArgs = LauncherLocalRepository.ParseArguments("--windowed\r\n\r\n--name=测试 Game\r  literal spaces  \n\"quoted\" & |\n\t\n");
Check(localArgs.SequenceEqual(["--windowed", "--name=测试 Game", "  literal spaces  ", "\"quoted\" & |"]),
    "local argument editor preserves spaces, Unicode, quotes and metacharacters across mixed line endings");
Check(LauncherLocalRepository.NormalizeArguments(["regular", "bad\0argument", "bad\nargument", " ", null!])
          .SequenceEqual(["regular"]) && LauncherLocalRepository.NormalizeArguments(null).Length == 0,
    "malformed persisted arguments are removed without affecting valid entries");
string localExePath = Path.Combine(removalDataDir, "Game with spaces.exe");
File.WriteAllBytes(localExePath, []);
Check(LauncherLocalRepository.IsExecutable(localExePath) && !LauncherLocalRepository.IsExecutable("Game with spaces.exe")
       && !LauncherLocalRepository.IsExecutable(Path.Combine(removalDataDir, "missing.exe")),
    "local launcher requires an existing absolute .exe path");
var localLaunch = LauncherLocalRepository.StartInfo(localExePath, localArgs);
Check(!localLaunch.UseShellExecute && localLaunch.FileName == localExePath && localLaunch.WorkingDirectory == removalDataDir,
    "local launch uses selected executable and its directory, with shell execution off");
Check(localLaunch.Arguments.Length == 0 && localLaunch.ArgumentList.SequenceEqual(localArgs),
    "local launch passes argv without constructing a command string");

// A repository .cmd is a launcher recipe: set variables become process environment,
// and its first executable line becomes the repository EXE plus argv.
string scriptDir = Path.Combine(removalRoot, "repository-script");
Directory.CreateDirectory(scriptDir);
string scriptExe = Path.Combine(scriptDir, "darner.exe");
File.WriteAllBytes(scriptExe, []);
string scriptPath = Path.Combine(scriptDir, "Play-Darner.cmd");
File.WriteAllText(scriptPath, """
    @echo off
    setlocal
    set "GAME=%~1"
    if not defined GAME set "GAME=%~dp0..\GTA6\game_scarlett_master.exe"
    for %%I in ("%GAME%") do set "GAME=%%~fI"
    set "DARNER_GAME_DIR=%%~dpI"
    set "DARNER_TEXTURE_NO_WAIT=1"
    set "DARNER_RELAY=2"
    set "DARNER_PIPELINE_WORKERS=4"
    if not exist "%~dp0logs" mkdir "%~dp0logs"
    "%~dp0darner.exe" run "%GAME%" --console series-s --execute > "%~dp0logs\victory.log" 2>&1
    pause
    """);
string testGameExe = Path.Combine(removalRoot, "GTA6", "game.exe");
bool parsedScript = LauncherLocalRepository.TryReadBatchScript(scriptPath, testGameExe,
    out string scriptLaunchExe, out string[] scriptLaunchArgs, out var scriptEnvironment, out string scriptError);
Check(await CustomRepositoryLookup.ExistsAsync(scriptExe, default) &&
    !await CustomRepositoryLookup.ExistsAsync(scriptExe + ".missing.exe", default), "repository executable existence");
try
{
    await CustomRepositoryLookup.ExistsAsync(scriptExe, new CancellationToken(true));
    Check(false, "cancelled executable check");
}
catch (OperationCanceledException) { Check(true, "cancelled executable check"); }
var backgroundScript = await LauncherLocalRepository.ReadScriptAsync(scriptPath, testGameExe, default);
Check(backgroundScript.Valid && backgroundScript.Path == scriptLaunchExe &&
    backgroundScript.Arguments.SequenceEqual(scriptLaunchArgs) &&
    backgroundScript.Environment.OrderBy(p => p.Key).SequenceEqual(scriptEnvironment.OrderBy(p => p.Key)),
    "async script preserves executable arguments and environment");
Check(await LauncherLocalRepository.DetectAsync(Path.Combine(removalRoot, "absent", "port.exe"), default) is null,
    "missing local executable has no detected arguments");
try
{
    await LauncherLocalRepository.ReadScriptAsync(scriptPath, testGameExe, new CancellationToken(true));
    Check(false, "closed script read rejected");
}
catch (OperationCanceledException) { Check(true, "closed script read rejected"); }
Check(parsedScript && scriptError.Length == 0 && scriptLaunchExe == scriptExe,
    "batch launcher resolves the repository EXE relative to the script");
Check(scriptLaunchArgs.SequenceEqual(["run", testGameExe, "--console", "series-s", "--execute"]),
    "batch launcher keeps the repository arguments and substitutes the global game path");
Check(scriptEnvironment.TryGetValue("DARNER_RELAY", out string? relay) && relay == "2" &&
      scriptEnvironment.TryGetValue("DARNER_TEXTURE_NO_WAIT", out string? noWait) && noWait == "1" &&
      scriptEnvironment.TryGetValue("DARNER_PIPELINE_WORKERS", out string? workers) && workers == "4" &&
      scriptEnvironment.TryGetValue("GAME", out string? game) && game == testGameExe &&
      scriptEnvironment.TryGetValue("DARNER_GAME_DIR", out string? gameDirectory) &&
      gameDirectory == Path.GetDirectoryName(testGameExe),
    "batch launcher captures set variables and the global game path");
var scriptLaunch = LauncherLocalRepository.StartInfo(scriptLaunchExe, scriptLaunchArgs,
    Path.GetDirectoryName(testGameExe), testGameExe, scriptEnvironment);
Check(scriptLaunch.Environment["DARNER_RELAY"] == "2" && scriptLaunch.Environment["GAME"] == testGameExe &&
      scriptLaunch.ArgumentList.SequenceEqual(scriptLaunchArgs),
    "batch environment reaches the repository process without a command string");

static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

const string CatalogJson = """
[
  {
    "repo": "trustno1-coder/VIctory-NVIDIA",
    "gpuVendor": "Nvidia",
    "title": { "zh-CN": "VIctory-NVIDIA", "en": "VIctory-NVIDIA" },
    "description": { "zh-CN": "面向 NVIDIA 的分支", "en": "NVIDIA fork" },
    "versions": [
      {
        "name": "20261203_1",
        "builtAt": "2026-12-03T00:00:00Z",
        "builds": [
          {
            "id": "nvidia-rtx",
            "label": { "zh-CN": "NVIDIA 专用构建", "en": "NVIDIA build" },
            "gpuCompatibility": { "vendors": ["Nvidia"], "architectures": ["Ada"], "models": ["GeForce RTX 40"] },
            "requires": ["NVIDIA DLSS runtime"],
            "executable": { "assetId": "victory-nvidia-20261203_1-exe", "fileName": "victory.exe", "sizeBytes": 85, "sha256": "SHA1" }
          }
        ]
      }
    ]
  },
  {
    "repo": "ProjectLeonida/mandy",
    "gpuVendor": "Nvidia",
    "versions": [
      {
        "name": "20261202_1",
        "executable": { "assetId": "mandy-legacy", "fileName": "leonida.exe", "sizeBytes": 101 }
      }
    ]
  },
  { "repo": "broken/entry", "versions": [ { "name": "x", "builds": [ { "id": "bad" } ] } ] },
  { "repo": "not a repo", "versions": [] }
]
""";

var catalog = RepositoryCatalog.Parse(CatalogJson);

Check(catalog.Repositories.Count == 2, "catalog keeps only valid repositories");
var victory = catalog.Find("trustno1-coder/VIctory-NVIDIA");
Check(victory is not null, "catalog finds VIctory-NVIDIA");
Check(victory!.Category == "Nvidia", "catalog normalizes the vendor");
Check(victory.Versions[0].Name == "20261203_1", "version keeps the date_counter name");
Check(victory.Versions[0].Builds[0].Id == "nvidia-rtx", "build id is parsed");
Check(victory.Versions[0].Builds[0].Label("zh-CN") == "NVIDIA 专用构建", "four-language label resolves");
Check(victory.Versions[0].Builds[0].Label("ja") == "NVIDIA 专用构建", "missing locale falls back to zh-CN");
Check(victory.Versions[0].Builds[0].Requires.Contains("NVIDIA DLSS runtime"), "runtime requirement is kept");

var mandy = catalog.Find("ProjectLeonida/mandy");
Check(mandy!.Versions[0].Builds.Count == 1 && mandy.Versions[0].Builds[0].Id == "default",
    "catalog without builds[] becomes one legacy build");
Check(mandy.Versions[0].Builds[0].Asset.AssetId == "mandy-legacy", "legacy build keeps its asset id");
Check(mandy.Versions[0].Builds[0].IsUnrestricted, "legacy build carries no compatibility claim");

bool threw = false;
try { RepositoryCatalog.Parse("{ not json"); } catch (InvalidDataException) { threw = true; }
Check(threw, "invalid catalog JSON is refused");
threw = false;
try { RepositoryCatalog.Parse("{}"); } catch (InvalidDataException) { threw = true; }
Check(threw, "catalog without repos array is refused");

// ---- matching -------------------------------------------------------------
var adapters = new[]
{
    new GpuAdapter("Nvidia", "GeForce RTX 40", "Ada", "NVIDIA GeForce RTX 4090"),
    new GpuAdapter("AMD", "Radeon RX 7000", "RDNA 3", "AMD Radeon RX 7900 XTX"),
};

RepositoryBuild Build(string id, string[] vendors, string[] architectures, string[] models) => new()
{
    Id = id,
    Vendors = vendors,
    Architectures = architectures,
    Models = models,
    Asset = new RepositoryBuildAsset { AssetId = id, FileName = "x.exe", SizeBytes = 1 },
};

var nvidia = Build("nvidia-rtx", ["Nvidia"], ["Ada", "Ampere"], []);
var amd = Build("amd-rdna4", ["AMD"], ["RDNA 4"], []);
var universal = Build("universal", [], [], []);

var selected = RepositoryBuildMatcher.Select([universal, amd, nvidia], adapters);
Check(selected?.Build.Id == "nvidia-rtx", "vendor+architecture match beats universal");
Check(selected?.Score == RepositoryBuildMatch.ArchitectureMatch, "architecture match scores 2");

var exact = Build("nvidia-rtx40", ["Nvidia"], ["Ada"], ["GeForce RTX 40"]);
Check(RepositoryBuildMatcher.Select([nvidia, exact], adapters)?.Build.Id == "nvidia-rtx40",
    "exact model match wins over architecture");

Check(RepositoryBuildMatcher.Select([amd], [adapters[0]]) is null, "no compatible build returns null");
Check(RepositoryBuildMatcher.Select([nvidia, amd], []) is null, "unknown hardware never picks a restricted build");
Check(RepositoryBuildMatcher.Select([nvidia, universal], [])?.Build.Id == "universal",
    "unknown hardware may use an unrestricted build");

var amdOnly = new[] { new GpuAdapter("AMD", "Radeon RX 9070 XT", "RDNA 4", "AMD Radeon RX 9070 XT") };
Check(RepositoryBuildMatcher.Select([amd], amdOnly)?.Score == RepositoryBuildMatch.ArchitectureMatch,
    "AMD RDNA 4 machine selects the RDNA 4 build");

// ---- GPU classification ---------------------------------------------------
var classified = LauncherGpuInventory.Classify("NVIDIA GeForce RTX 4090");
Check(classified.Vendor == "Nvidia" && classified.Model == "GeForce RTX 40" && classified.Architecture == "Ada",
    "RTX 40 classifies as Ada");
var rtx50 = LauncherGpuInventory.Classify("NVIDIA GeForce RTX 5070 Ti");
Check(rtx50.Architecture == "Blackwell", "RTX 50 classifies as Blackwell");
var rx9070 = LauncherGpuInventory.Classify("AMD Radeon RX 9070 XT");
Check(rx9070.Vendor == "AMD" && rx9070.Architecture == "RDNA 4" && rx9070.Model.Contains("9070"),
    "RX 9070 classifies as RDNA 4");
var arc = LauncherGpuInventory.Classify("Intel(R) Arc(TM) A770 Graphics");
Check(arc.Vendor == "Intel" && arc.Architecture == "Alchemist", "Arc A770 classifies as Alchemist");
var virtualAdapter = LauncherGpuInventory.Classify("Parsec Virtual Display Adapter");
Check(virtualAdapter.Vendor.Length == 0, "virtual adapters are ignored");
Check(LauncherGpuInventory.Classify("NVIDIA GeForce RTX 3080").Architecture == "Ampere", "RTX 30 classifies as Ampere");

// ---- quota payload --------------------------------------------------------
var quota = RepositoryQuota.Parse("""{"quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":1234,"resetAt":"2026-12-03T07:00:00Z"}}""");
Check(quota is not null && quota.Scope == "guest" && quota.LimitBytes == 52428800 && quota.RemainingBytes == 1234,
    "quota payload parses");
Check(RepositoryQuota.Parse("""{"assets":[]}""") is null, "payload without a quota is not mistaken for one");

// ---- downloader against a local endpoint ----------------------------------
byte[] payload = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("vi-all-in-one-launcher-", 200)));
string payloadSha = Sha256(payload);
string root = Path.Combine(Path.GetTempPath(), "launcher-repo-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

await using var server = new TestEndpoint(request =>
{
    string path = request.Path;
    if (path.EndsWith("/api/launcher/quota"))
        return TestResponse.Json("""{"quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":52428000,"resetAt":""}}""");
    if (path.Contains("quota-429"))
        return TestResponse.TooManyRequests();
    if (path.Contains("denied-401"))
        return TestResponse.Refused(401);
    if (path.Contains("wrong-range"))
        return TestResponse.Bytes(206, "application/octet-stream", payload[500..],
            ("Content-Range", $"bytes 0-{payload.Length - 501}/{payload.Length}"));
    if (path.Contains("ignore-range"))
        return TestResponse.Bytes(200, "application/octet-stream", payload);
    if (path.Contains("tampered"))
        return TestResponse.Bytes(200, "application/octet-stream", payload.Select(b => (byte)(b ^ 0xFF)).ToArray());
    if (path.Contains("catalog"))
        return TestResponse.Json(CatalogJson.Replace("\"SHA1\"", $"\"{payloadSha}\""));

    long start = request.RangeStart ?? 0;
    if (start > 0)
        return TestResponse.Bytes(206, "application/octet-stream", payload[(int)start..],
            ("Content-Range", $"bytes {start}-{payload.Length - 1}/{payload.Length}"));
    return TestResponse.Bytes(200, "application/octet-stream", payload);
});

var downloader = new RepositoryDownloader(new HttpClient(), server.BaseUrl, server.BaseUrl + "/catalog");
RepositoryBuildAsset Asset(string id) => new()
{
    AssetId = id,
    FileName = "victory.exe",
    SizeBytes = payload.Length,
    Sha256 = payloadSha,
};

var asset = Asset("victory-nvidia-20261203_1-exe");

string fullDir = Path.Combine(root, "full");
var full = await downloader.DownloadAsync(asset, fullDir, null, null, CancellationToken.None);
Check(File.ReadAllBytes(full.File).SequenceEqual(payload), "download writes the exact bytes");
Check(full.Bytes == payload.Length && !full.Reused, "download reports the transferred size");

var reuse = await downloader.DownloadAsync(asset, fullDir, null, null, CancellationToken.None);
Check(reuse.Reused && reuse.Bytes == payload.Length, "a verified copy is reused instead of downloaded again");

string resumeDir = Path.Combine(root, "resume");
Directory.CreateDirectory(resumeDir);
await File.WriteAllBytesAsync(Path.Combine(resumeDir, "victory.exe.part"), payload[..500]);
int before = server.RangeRequests;
var resumed = await downloader.DownloadAsync(asset, resumeDir, null, null, CancellationToken.None);
Check(server.RangeRequests == before + 1, "a partial file is resumed with a Range request");
Check(File.ReadAllBytes(resumed.File).SequenceEqual(payload), "resumed download produces the whole file");
Check(!File.Exists(Path.Combine(resumeDir, "victory.exe.part")), "the .part file is gone after a clean finish");

string partialPath = Path.Combine(resumeDir, "victory.exe.part");
File.Delete(resumed.File);
await File.WriteAllBytesAsync(partialPath, payload[..500]);
threw = false;
try { await downloader.DownloadAsync(Asset("wrong-range"), resumeDir, null, null, CancellationToken.None); }
catch (InvalidDataException) { threw = true; }
Check(threw && File.ReadAllBytes(partialPath).SequenceEqual(payload[..500]),
    "an incorrect Content-Range cannot change the saved prefix, even if the payload hashes correctly");
var restarted = await downloader.DownloadAsync(Asset("ignore-range"), resumeDir, null, null, CancellationToken.None);
Check(File.ReadAllBytes(restarted.File).SequenceEqual(payload), "HTTP 200 on resume restarts cleanly");

string quotaDir = Path.Combine(root, "quota");
threw = false;
try
{
    await downloader.DownloadAsync(Asset("quota-429"), quotaDir, null, null, CancellationToken.None);
}
catch (RepositoryQuotaException error)
{
    threw = error.RetryAfterSeconds == 30 && error.Quota?.RemainingBytes == 52428000;
}
Check(threw, "429 surfaces retry time and remaining quota");

string deniedDir = Path.Combine(root, "denied");
threw = false;
try { await downloader.DownloadAsync(Asset("denied-401"), deniedDir, "stale-token", null, CancellationToken.None); }
catch (RepositoryAuthorizationException) { threw = true; }
Check(threw, "an expired token surfaces as an authorization error");

string tamperedDir = Path.Combine(root, "tampered");
threw = false;
try { await downloader.DownloadAsync(Asset("tampered"), tamperedDir, null, null, CancellationToken.None); }
catch (InvalidDataException) { threw = true; }
Check(threw, "a hash mismatch is refused");
Check(!File.Exists(Path.Combine(tamperedDir, "victory.exe.part")), "a mismatched download is discarded");
Check(!File.Exists(Path.Combine(tamperedDir, "victory.exe")), "a mismatched download never becomes the final file");

string previousFile = Path.Combine(tamperedDir, "victory.exe");
await File.WriteAllTextAsync(previousFile, "installed");
threw = false;
try { await downloader.DownloadAsync(Asset("tampered"), tamperedDir, null, null, CancellationToken.None); }
catch (InvalidDataException) { threw = true; }
Check(threw && File.ReadAllText(previousFile) == "installed", "failed replacement preserves the previous file");
await downloader.DownloadAsync(asset, tamperedDir, null, null, CancellationToken.None);
Check(File.ReadAllBytes(previousFile).SequenceEqual(payload), "a verified update replaces the previous file");

var quotaSnapshot = await downloader.QuotaAsync(null, CancellationToken.None);
Check(quotaSnapshot?.RemainingBytes == 52428000, "quota endpoint is read through the same client");

var remoteCatalog = await downloader.FetchCatalogAsync(CancellationToken.None);
Check(remoteCatalog.Repositories.Count == 2 && remoteCatalog.Find("ProjectLeonida/mandy") is not null,
    "catalog fetch parses the served document");

Directory.Delete(root, recursive: true);

// ---- version.json 契约：解析、占位符展开、容错 ----
const string ContractJson = """
[
  {
    "repo": "TrustNo1/Darner",
    "gpuVendor": "Nvidia",
    "versions": [
      {
        "name": "20261203_1",
        "builtAt": "2026-12-03T00:00:00Z",
        "builds": [
          {
            "id": "universal",
            "executable": {
              "assetId": "darner-exe",
              "fileName": "darner.exe",
              "sizeBytes": 20221952,
              "sha256": "59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b",
              "entryPoint": "darner.exe"
            }
          }
        ],
        "settings": [
          { "key": "resolution", "type": "select", "default": "native", "options": ["native", "1440"], "apply": { "kind": "environment", "name": "DARNER_RESOLUTION" } },
          { "key": "rayTracing", "type": "boolean", "default": false, "apply": { "kind": "argument", "value": "-RayTracing" } },
          { "key": "shaderCacheDir", "type": "path", "default": "{cacheDir}", "apply": { "kind": "environment", "name": "DARNER_CACHE_DIR" } },
          { "type": "select", "default": "broken" }
        ],
        "launch": {
          "workingDirectory": "{installDir}",
          "executable": "{installDir}/darner.exe",
          "arguments": ["play"],
          "environment": { "DARNER_HOME": "{dataDir}" }
        },
        "shaderCache": {
          "supported": true,
          "settingKey": "shaderCacheDir",
          "environmentVariable": "DARNER_CACHE_DIR",
          "defaultPath": "{cacheDir}",
          "precompile": { "arguments": ["preload", "{gameDir}"], "workingDirectory": "{installDir}", "environment": {} }
        },
        "executable": { "assetId": "darner-exe", "fileName": "darner.exe", "sizeBytes": 20221952, "entryPoint": "darner.exe" }
      },
      {
        "name": "20260101_1",
        "builtAt": "2026-01-01T00:00:00Z",
        "builds": [
          { "id": "universal", "executable": { "assetId": "legacy-exe", "fileName": "legacy.exe", "sizeBytes": 1024 } }
        ]
      }
    ]
  }
]
""";

var contractCatalog = RepositoryCatalog.Parse(ContractJson);
var darner = contractCatalog.Find("TrustNo1/Darner");
Check(darner is not null && darner.Versions.Count == 2, "contract catalog parses both versions");
var contractVersion = darner!.Versions[0];
Check(contractVersion.Settings.Count == 3, "settings[] drops entries without a key");
Check(contractVersion.Launch.Arguments is ["play"], "launch.arguments parsed");
Check(contractVersion.ShaderCache is { Supported: true, SettingKey: "shaderCacheDir" } &&
      contractVersion.ShaderCache.Precompile is { Arguments.Count: 2 }, "shaderCache.precompile parsed");
Check(contractVersion.Executable?.EntryPoint == "darner.exe", "version-level entryPoint parsed");
Check(contractVersion.Builds[0].Asset.EntryPoint == "darner.exe", "build-level entryPoint parsed");

var contractless = darner.Versions[1];
Check(contractless.Launch.Executable.Length == 0 && !contractless.ShaderCache.Supported,
    "missing contract fields read as unsupported");

var contractContext = new VersionContractContext
{
    InstallDir = @"C:\port\Darner",
    GameDir = @"D:\Games\GTA6",
    GameExe = @"D:\Games\GTA6\game.exe",
    CacheDir = @"C:\cache\Darner",
    DataDir = @"C:\data\LauncherVI",
    UserCacheDir = @"C:\data\LauncherVI\cache",
    RepoSlug = "TrustNo1-Darner",
};

// A cached catalog may still offer the removed standalone Darner preload command.
foreach (string build in new[] { "20261224_4", "20261225_1", "20261226_1", "20261227_1" })
{
    string stale = ContractJson.Replace("20261203_1", build)
        .Replace("""["preload", "{gameDir}"]""", """["preload", "{gameDir}", "--all"]""")
        .Replace("""["play"]""", """["run", "{gameExe}", "--execute"]""");
    var parsed = RepositoryCatalog.Parse(stale).Find("TrustNo1/Darner")!.Versions[0];
    var warmup = LauncherVersionContract.BuildPrecompilePlan(parsed, contractContext, out _);
    bool legacy = build == "20261224_4";
    Check(parsed.ShaderCache.Supported == legacy && parsed.AllowsAdapterPrecompile == legacy && (warmup is not null) == legacy,
        $"Darner {build} only offers standalone preload on a compatible build");
    var run = LauncherVersionContract.BuildLaunchPlan(parsed, contractContext, out _);
    Check(run?.Args is ["run", var darnerGame, "--execute"] && darnerGame == contractContext.GameExe &&
        run.Env["DARNER_CACHE_DIR"] == contractContext.CacheDir, $"Darner {build} keeps game and cache paths");
    var other = RepositoryCatalog.Parse(stale.Replace("TrustNo1/Darner", "Test/Fork")).Find("Test/Fork")!.Versions[0];
    var revised = RepositoryCatalog.Parse(stale.Replace("\"preload\"", "\"prepare\"")).Find("TrustNo1/Darner")!.Versions[0];
    Check(other.ShaderCache.Precompile is not null && revised.ShaderCache.Precompile is not null,
        "Do not override a fork or a revised command");
}

foreach (string build in new[] { "3.2.0", "3.2.0-deluxe" })
{
    const string bogdyRepo = "ByBogdy/victory-bogdy";
    string snapshot = ContractJson.Replace("TrustNo1/Darner", bogdyRepo).Replace("20261203_1", build)
        .Replace("""["preload", "{gameDir}"]""", """["prepare"]""").Replace("DARNER_CACHE_DIR", "BOGDY_CACHE_DIR");
    var parsed = RepositoryCatalog.Parse(snapshot).Find(bogdyRepo)!.Versions[0];
    bool standard = build == "3.2.0";
    Check(parsed.AllowsAdapterPrecompile == standard && (parsed.ShaderCache.Precompile != null) == standard &&
        parsed.ShaderCache.EnvironmentVariable == "BOGDY_CACHE_DIR", $"ByBogdy {build} standalone prepare and cache");
    var required = RepositoryCatalog.Parse(snapshot.Replace("\"precompile\": {", "\"precompile\": { \"requireBeforeLaunch\": true,"))
        .Find(bogdyRepo)!.Versions[0];
    Check(required.ShaderCache.Precompile is { RequireBeforeLaunch: true }, "Never drop a required preparation");
}

var contractLaunch = LauncherVersionContract.BuildLaunchPlan(contractVersion, contractContext, out string contractError);
Check(contractLaunch is not null, "launch contract expands (" + contractError + ")");
Check(contractLaunch!.Exe == @"C:\port\Darner\darner.exe", "launch.executable expands to install dir");
Check(contractLaunch.Workdir == @"C:\port\Darner", "workingDirectory {installDir} expands");
Check(contractLaunch.Args is ["play"], "argv keeps 'play' as a separate item");
Check(contractLaunch.Env.TryGetValue("DARNER_HOME", out string? home) && home == @"C:\data\LauncherVI",
    "environment {dataDir} expands");
Check(contractLaunch.Env.TryGetValue("DARNER_RESOLUTION", out string? resolution) && resolution == "native",
    "setting default goes to its environment variable");
Check(contractLaunch.Env.TryGetValue("DARNER_CACHE_DIR", out string? cacheVariable) && cacheVariable == @"C:\cache\Darner",
    "shader cache setting reaches its environment variable");
Check(!contractLaunch.Args.Contains("-RayTracing"), "boolean default false adds no flag");

var overriddenContext = new VersionContractContext
{
    InstallDir = contractContext.InstallDir,
    GameDir = contractContext.GameDir,
    GameExe = contractContext.GameExe,
    CacheDir = contractContext.CacheDir,
    DataDir = contractContext.DataDir,
    UserCacheDir = contractContext.UserCacheDir,
    RepoSlug = contractContext.RepoSlug,
    Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["rayTracing"] = "true",
        ["resolution"] = "1440",
    },
};
var overriddenLaunch = LauncherVersionContract.BuildLaunchPlan(contractVersion, overriddenContext, out _);
Check(overriddenLaunch!.Args.Contains("-RayTracing"), "boolean override adds the argument flag");
Check(overriddenLaunch.Env["DARNER_RESOLUTION"] == "1440", "user override wins over the default");

var contractPrecompile = LauncherVersionContract.BuildPrecompilePlan(contractVersion, contractContext, out string precompileError);
Check(contractPrecompile is not null, "precompile contract expands (" + precompileError + ")");
Check(contractPrecompile!.Exe == @"C:\port\Darner\darner.exe", "precompile uses the install-dir entry point");
Check(contractPrecompile.Args.Count == 2 && contractPrecompile.Args[1] == @"D:\Games\GTA6",
    "precompile arguments expand {gameDir}");
Check(contractPrecompile.CacheDir == @"C:\cache\Darner", "precompile cache dir comes from the setting");
Check(LauncherVersionContract.Expand("{unknownToken}", contractContext) == string.Empty,
    "unknown placeholders are cleared, never passed through");
Check(LauncherVersionContract.BuildLaunchPlan(contractless, contractContext, out _) is null,
    "contractless version yields no launch plan");

// ---- P0-3：「必填占位符展开成空串」的命令不许发出去 ----
// 现场：用户没登记游戏程序时 `run {gameExe} --execute` 变成 `run --execute`，端口只回一个 exit 2，
// 日志里只有「代码 2」，看起来像端口坏了。这里把「拦不拦得住」「拦下来说什么」钉死。
const string GamePathContractJson = """
[
  {
    "repo": "gamingwithhomie/larp",
    "versions": [
      {
        "name": "20261207_1",
        "builds": [
          { "id": "universal", "executable": { "assetId": "larp-exe", "fileName": "larp.exe", "sizeBytes": 4096, "entryPoint": "larp.exe" } }
        ],
        "launch": {
          "workingDirectory": "{installDir}",
          "executable": "{installDir}/larp.exe",
          "arguments": ["run", "{gameExe}", "--execute"],
          "environment": { "LARP_GAME_DIR": "{gameDir}", "LARP_HOME": "{dataDir}", "LARP_CACHE_DIR": "{cacheDir}" }
        },
        "shaderCache": {
          "supported": false,
          "precompile": { "arguments": ["shaders", "{gameDir}", "--jobs", "{jobs}"], "workingDirectory": "{installDir}" }
        },
        "executable": { "assetId": "larp-exe", "fileName": "larp.exe", "entryPoint": "larp.exe" }
      }
    ]
  }
]
""";
var gamePathVersion = RepositoryCatalog.Parse(GamePathContractJson).Find("gamingwithhomie/larp")!.Versions[0];
// P1-3 之后私有缓存根不再带版本号：<数据目录>\ports\<端口>\home\cache
const string sharedPortCache = @"C:\data\LauncherVI\ports\gamingwithhomie-larp\home\cache";

var noGameContext = new VersionContractContext
{
    InstallDir = @"C:\port\larp",
    CacheDir = sharedPortCache,
    DataDir = @"C:\data\LauncherVI",
    UserCacheDir = @"C:\data\LauncherVI\cache",
    RepoSlug = "gamingwithhomie-larp",
};
var blockedLaunch = LauncherVersionContract.BuildLaunchPlan(gamePathVersion, noGameContext, out string blockedLaunchError);
Check(blockedLaunch is null, "P0-3 empty {gameExe} yields no launch plan (never `run --execute`)");
Check(blockedLaunchError.Contains("这个版本要用游戏程序路径", StringComparison.Ordinal)
      && blockedLaunchError.Contains("{gameExe}", StringComparison.Ordinal)
      && blockedLaunchError.Contains("launch.arguments", StringComparison.Ordinal),
    "P0-3 the refusal is human and names the placeholder: " + blockedLaunchError);

// 同一个契约，游戏程序有、游戏目录空：命令行不缺项（不拦），只把"环境变量被丢掉"记成一条说明。
var gameExeOnlyContext = new VersionContractContext
{
    InstallDir = noGameContext.InstallDir,
    GameExe = @"D:\Games\GTA6\game_scarlett_master.exe",
    CacheDir = sharedPortCache,
    DataDir = noGameContext.DataDir,
    UserCacheDir = noGameContext.UserCacheDir,
    RepoSlug = noGameContext.RepoSlug,
};
var gameExeOnlyPlan = LauncherVersionContract.BuildLaunchPlan(gamePathVersion, gameExeOnlyContext, out string gameExeOnlyError);
Check(gameExeOnlyPlan is not null, "P0-3 a resolvable {gameExe} still launches (" + gameExeOnlyError + ")");
Check(gameExeOnlyPlan!.Args.SequenceEqual(["run", @"D:\Games\GTA6\game_scarlett_master.exe", "--execute"]),
    "P0-3 argv keeps the game path as its own item: " + string.Join(' ', gameExeOnlyPlan.Args));
Check(gameExeOnlyPlan.Notes.Any(note => note.Contains("LARP_GAME_DIR", StringComparison.Ordinal)
                                        && note.Contains("{gameDir}", StringComparison.Ordinal)),
    "P0-3 an empty placeholder inside an environment variable is reported, not silently dropped");

// 两边都有的正常契约：参数、{cacheDir}、{jobs}=0 的既有行为都不许变。
var fullGameContext = new VersionContractContext
{
    InstallDir = noGameContext.InstallDir,
    GameDir = @"D:\Games\GTA6",
    GameExe = @"D:\Games\GTA6\game_scarlett_master.exe",
    CacheDir = sharedPortCache,
    DataDir = noGameContext.DataDir,
    UserCacheDir = noGameContext.UserCacheDir,
    RepoSlug = noGameContext.RepoSlug,
};
var fullGamePlan = LauncherVersionContract.BuildLaunchPlan(gamePathVersion, fullGameContext, out string fullGameError);
Check(fullGamePlan is not null && fullGamePlan.Args.SequenceEqual(
        ["run", @"D:\Games\GTA6\game_scarlett_master.exe", "--execute"]),
    "P0-3 a complete contract expands exactly as before (" + fullGameError + ")");
Check(fullGamePlan!.Env.TryGetValue("LARP_CACHE_DIR", out string? larpCache) && larpCache == sharedPortCache,
    "P1-3 {cacheDir} resolves to the port-shared cache root: " + larpCache);
Check(LauncherVersionContract.ExpandAll(["shaders", "{gameDir}", "--jobs", "{jobs}"], fullGameContext)
        .SequenceEqual(["shaders", @"D:\Games\GTA6"]),
    "jobs=0 still drops --jobs together with its empty value");

// 预编译契约同样要拦：`shaders {gameDir} --jobs {jobs}` 少了 gameDir 就会退化成
// `shaders --jobs`，端口报「no paths given」然后退出 0 —— 看起来像"已经预热好了"。
var blockedPrecompilePlan = LauncherVersionContract.BuildPrecompilePlan(gamePathVersion, noGameContext,
    out string blockedPrecompileError);
Check(blockedPrecompilePlan is null
      && blockedPrecompileError.Contains("{gameDir}", StringComparison.Ordinal)
      && blockedPrecompileError.Contains("shaderCache.precompile.arguments", StringComparison.Ordinal),
    "P0-3 precompile with an empty {gameDir} is refused too: " + blockedPrecompileError);
var fullPrecompilePlan = LauncherVersionContract.BuildPrecompilePlan(gamePathVersion, fullGameContext,
    out string fullPrecompileError);
Check(fullPrecompilePlan is not null && fullPrecompilePlan.Args.SequenceEqual(["shaders", @"D:\Games\GTA6"]),
    "P0-3 a complete precompile contract expands exactly as before (" + fullPrecompileError + ")");

Console.WriteLine("Darner 启动参数展开（回归对照）：" + string.Join(' ', contractLaunch.Args)
                  + "｜预编译：" + string.Join(' ', contractPrecompile.Args));
Console.WriteLine("P0-3 拦下启动：" + blockedLaunchError);
Console.WriteLine("P0-3 拦下预编译：" + blockedPrecompileError);
Console.WriteLine("P0-3 环境变量说明：" + string.Join(" ／ ", gameExeOnlyPlan.Notes));
Console.WriteLine("P1-3 {cacheDir} 展开：" + larpCache);
Console.WriteLine("jobs=0 展开：" + string.Join(' ',
    LauncherVersionContract.ExpandAll(["shaders", "{gameDir}", "--jobs", "{jobs}"], fullGameContext)));

// 全局启动参数映射：console <-> seriesS、VIda 分辨率别名 / fsrQuality / frameGeneration，以及运行时环境变量与 F1 配置文件同步。
var leonidaFixture = RepositoryCatalog.Parse("""
{
  "repos": [
    {
      "repo": "ProjectLeonida/mandy",
      "versions": [
        {
          "name": "20261202_2",
          "builds": [
            {
              "id": "universal",
              "executable": {
                "assetId": "leonida-exe",
                "fileName": "leonida.exe",
                "sizeBytes": 100,
                "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "entryPoint": "leonida.exe"
              }
            }
          ],
          "launch": {
            "executable": "{installDir}/leonida.exe",
            "arguments": ["run", "{gameExe}", "--execute"],
            "environment": { "LEONIDA_HOME": "{dataDir}" }
          },
          "settings": [
            { "key": "console", "type": "select", "default": "series-x", "options": ["series-x", "series-s"], "apply": { "kind": "argument", "name": "--console" } },
            { "key": "resolution", "type": "select", "default": "auto", "options": ["auto", "1920x1080", "2560x1440", "3840x2160"], "apply": { "kind": "environment", "name": "TEST_OUTPUT" } },
            { "key": "fsrQuality", "type": "select", "default": "quality", "options": ["quality", "balanced", "performance"], "apply": { "kind": "environment", "name": "TEST_FSR" } },
            { "key": "frameGeneration", "type": "select", "default": "0", "options": ["0", "1"], "apply": { "kind": "environment", "name": "TEST_FG" } }
          ]
        }
      ]
    }
  ]
}
""").Repositories[0].Versions[0];

var leonidaOverrides = LauncherVersionContract.BuildLaunchOverrides(
    leonidaFixture,
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["console"] = "series-x" },
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["seriesS"] = "true",
        ["res"] = "4k",
        ["dlss"] = "performance",
        ["framegen"] = "2",
    });
Check(leonidaOverrides["console"] == "series-s", "seriesS overrides console=series-s");
Check(leonidaOverrides["resolution"] == "3840x2160", "res=4k maps to WxH option");
Check(leonidaOverrides["fsrQuality"] == "performance", "dlss maps to fsrQuality");
Check(leonidaOverrides["frameGeneration"] == "1", "framegen>0 maps to frameGeneration=1");

var leonidaPlan = LauncherVersionContract.BuildLaunchPlan(
    leonidaFixture,
    new VersionContractContext
    {
        InstallDir = @"C:\port\mandy",
        GameDir = contractContext.GameDir,
        GameExe = contractContext.GameExe,
        CacheDir = @"C:\cache\mandy",
        DataDir = contractContext.DataDir,
        UserCacheDir = contractContext.UserCacheDir,
        RepoSlug = "ProjectLeonida-mandy",
        Overrides = leonidaOverrides,
    },
    out _,
    new LauncherVersionContract.ContractLaunchExtras
    {
        SupportsSet = false,
        Sets = [new KeyValuePair<string, string>("LEONIDA_FPS_CAP", "120")],
        Args = ["--strict"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LEONIDA_HOME"] = @"C:\wrong\override",
            ["LEONIDA_FPS_CAP"] = "0",
            ["LEONIDA_TEARING"] = "1",
        },
    });
Check(leonidaPlan is not null, "leonida plan with extras builds cleanly");
Check(leonidaPlan!.Args.Contains("--console") && leonidaPlan.Args.Contains("series-s"), "seriesS reaches --console series-s");
Check(leonidaPlan.Args.Contains("--strict"), "extra args append to argv");
Check(leonidaPlan.Env["LEONIDA_HOME"] == contractContext.DataDir, "contract environment wins over default extras env");
Check(leonidaPlan.Env["LEONIDA_TEARING"] == "1", "runtime extra env populates missing key");
Check(leonidaPlan.Env["LEONIDA_FPS_CAP"] == "120", "user ExtraSets override runtime extra env");

// Issue #60：默认关闭「由启动器覆盖游戏内设置」时，不注入画面与 S/X 模式预设环境变量和参数，
// 避免锁死游戏内 F1 菜单；仅保留运行路径（LEONIDA_HOME）与用户显式填写的 ExtraArgs / ExtraSets。
var unlockedLeonidaPlan = LauncherVersionContract.BuildLaunchPlan(
    leonidaFixture,
    new VersionContractContext
    {
        InstallDir = @"C:\port\mandy",
        GameDir = contractContext.GameDir,
        GameExe = contractContext.GameExe,
        CacheDir = @"C:\cache\mandy",
        DataDir = contractContext.DataDir,
        UserCacheDir = contractContext.UserCacheDir,
        RepoSlug = "ProjectLeonida-mandy",
        Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    },
    out _,
    new LauncherVersionContract.ContractLaunchExtras
    {
        ApplyPresetSettings = false,
        SupportsSet = false,
        Sets = [new KeyValuePair<string, string>("USER_CUSTOM", "1")],
        Args = ["--strict"],
    });
Check(unlockedLeonidaPlan is not null, "unlocked leonida plan builds cleanly without preset injection");
Check(!unlockedLeonidaPlan!.Args.Contains("--console"), "console preset arg is skipped when ApplyPresetSettings=false");
Check(!unlockedLeonidaPlan.Env.ContainsKey("TEST_OUTPUT")
      && !unlockedLeonidaPlan.Env.ContainsKey("TEST_FSR")
      && !unlockedLeonidaPlan.Env.ContainsKey("TEST_FG"),
    "preset environment variables are not injected when ApplyPresetSettings=false");
Check(unlockedLeonidaPlan.Env["LEONIDA_HOME"] == contractContext.DataDir
      && unlockedLeonidaPlan.Env["LEONIDA_DATA_DIR"] == Path.Combine(contractContext.DataDir, "data")
      && unlockedLeonidaPlan.Env["USER_CUSTOM"] == "1"
      && unlockedLeonidaPlan.Args.Contains("--strict"),
    "runtime path env (including fallback *_DATA_DIR) and explicit user ExtraSets/ExtraArgs remain intact when presets are disabled");

// 契约已显式声明 *_DATA_DIR（如 larp / mandy 的 {dataDir}）时，启动器不得覆写为 <dataDir>/data。
var explicitDataDirFixture = RepositoryCatalog.Parse("""
    {
      "repos": [
        {
          "repo": "gamingwithhomie/larp",
          "versions": [
            {
              "name": "20261209_1",
              "builds": [
                {
                  "id": "universal",
                  "executable": {
                    "assetId": "larp-exe",
                    "fileName": "larp.exe",
                    "sizeBytes": 100,
                    "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    "entryPoint": "larp.exe"
                  }
                }
              ],
              "launch": {
                "executable": "{installDir}/larp.exe",
                "arguments": ["run", "{gameExe}", "--execute"],
                "environment": { "LARP_DATA_DIR": "{dataDir}" }
              }
            }
          ]
        }
      ]
    }
    """).Repositories[0].Versions[0];
var explicitDataDirPlan = LauncherVersionContract.BuildLaunchPlan(explicitDataDirFixture, contractContext, out _);
Check(explicitDataDirPlan is not null
      && explicitDataDirPlan.Env["LARP_DATA_DIR"] == contractContext.DataDir
      && explicitDataDirPlan.Env["LARP_HOME"] == contractContext.DataDir,
    "explicit contract *_DATA_DIR is preserved rather than overwritten with <dataDir>/data");

string menuTempPath = Path.Combine(Path.GetTempPath(), $"launchervi-menu-check-{Guid.NewGuid():N}.txt");
try
{
    File.WriteAllLines(menuTempPath,
    [
        "# Saved by the F1 menu",
        "DARNER_MENU_S_RES=540",
        "DARNER_MENU_DLSS=performance",
        "DARNER_MENU_FRAMEGEN=6",
        "DARNER_DLSS_PRESET=auto",
    ]);
    var menuChanged = LauncherVersionContract.SyncMenuSettingsFile(menuTempPath, new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DARNER_MENU_DLSS"] = "balanced",
        ["DARNER_MENU_S_RES"] = "626",
        ["DARNER_MENU_FRAMEGEN"] = "",
        ["DARNER_MENU_CONSOLE"] = "series-s",
    });
    string[] updatedLines = File.ReadAllLines(menuTempPath);
    Check(menuChanged.Count == 3, "sync updates only existing managed keys");
    Check(updatedLines[0] == "# Saved by the F1 menu", "comments preserved in F1 settings file");
    Check(updatedLines[1] == "DARNER_MENU_S_RES=626" && updatedLines[4] == "DARNER_DLSS_PRESET=auto", "Series S res synced and unmanaged F1 keys preserved");
    Check(updatedLines[2] == "DARNER_MENU_DLSS=balanced", "stale DLSS F1 override replaced with launcher setting");
    Check(updatedLines[3] == "DARNER_MENU_FRAMEGEN=", "stale framegen F1 override cleared when launcher has framegen off");
}
finally
{
    if (File.Exists(menuTempPath))
        File.Delete(menuTempPath);
}

// BLAKE3：Darner 用 blake3(exe)[:16] 当"已预热"的标记名，算错就等于没写。
// 官方向量：空串与 "abc"。
Check(Convert.ToHexString(LauncherBlake3.Hash(ReadOnlySpan<byte>.Empty)).ToLowerInvariant()
      == "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262",
    "blake3 matches the empty-input vector");
Check(Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes("abc"))).ToLowerInvariant()
      == "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85",
    "blake3 matches the abc vector");
Check(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1024))).Length == 32,
    "blake3 handles a full chunk");
Check(Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1025)))).ToLowerInvariant()
      != Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1024)))).ToLowerInvariant(),
    "blake3 crosses the chunk boundary differently");

// ---- 主题包目录：容错解析（坏条目跳过）+ 同源 URL + 语言回退 --------------
const string ThemeSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
var themeOrigin = new Uri("https://dl.ramirinko.top/theme-packs/themes.json");
string themeCatalogFixture = $$"""
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-03T10:00:00.000Z",
  "packs": [
    {
      "id": "vi-classic",
      "displayName": "GTA VI",
      "gameVariant": "vi",
      "version": "20261203_1",
      "sizeBytes": 91500000,
      "sha256": "{{ThemeSha}}",
      "url": "theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
      "previewImage": "theme-packs/vi-classic/preview.webp",
      "description": { "zh-CN": "迈阿密霓虹", "en": "Vice City neon" }
    },
    {
      "id": "v-classic",
      "displayName": "GTA V",
      "gameVariant": "v",
      "version": "20261201_1",
      "sizeBytes": 2400000,
      "sha256": "{{ThemeSha}}",
      "url": "https://dl.ramirinko.top/theme-packs/v-classic/20261201_1/v-classic.vitheme",
      "previewImage": "https://cdn.example.invalid/theme-packs/v-classic/preview.webp",
      "description": { "zh-CN": "洛圣都" }
    },
    { "id": "no-sha", "displayName": "No hash", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "url": "theme-packs/no-sha/1/no-sha.vitheme" },
    { "id": "bad-variant", "displayName": "Bad variant", "gameVariant": "vii", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/bad-variant/1/bad-variant.vitheme" },
    { "id": "escape", "displayName": "Escape", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/../escape.vitheme" },
    { "id": "foreign", "displayName": "Foreign host", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "https://example.invalid/theme-packs/foreign/1/foreign.vitheme" },
    { "id": "mismatch", "displayName": "Key mismatch", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/other/1/other.vitheme" },
    { "id": "not-a-pack", "displayName": "Not a pack", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/not-a-pack/1/not-a-pack.zip" },
    { "id": "UPPER", "displayName": "Uppercase slug", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/UPPER/1/UPPER.vitheme" },
    { "id": "vi-classic", "displayName": "Duplicate id", "gameVariant": "vi", "version": "2", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/vi-classic/2/vi-classic.vitheme" },
    { "id": "negative", "displayName": "Negative size", "gameVariant": "v", "version": "1", "sizeBytes": -5,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/negative/1/negative.vitheme" },
    "not-an-object"
  ]
}
""";

var themeCatalog = LauncherThemeCatalog.Parse(themeCatalogFixture, themeOrigin);
Check(themeCatalog.Packs.Count == 2, "theme catalogue keeps only the valid packs");
Check(themeCatalog.Skipped == 10, "theme catalogue skips every malformed entry");
Check(themeCatalog.Packs[0].Id == "v-classic" && themeCatalog.Packs[1].Id == "vi-classic",
    "theme catalogue sorts packs by display name");
var viCatalogPack = themeCatalog.Packs.Single(pack => pack.Id == "vi-classic");
Check(viCatalogPack.Url.AbsoluteUri == "https://dl.ramirinko.top/theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
    "a relative pack URL resolves against the catalogue origin");
Check(viCatalogPack.PreviewImage == "https://dl.ramirinko.top/theme-packs/vi-classic/preview.webp",
    "a relative preview image resolves against the catalogue origin");
var vCatalogPack = themeCatalog.Packs.Single(pack => pack.Id == "v-classic");
Check(vCatalogPack.Description.Count == 1 && vCatalogPack.Label("ja") == "洛圣都",
    "a missing locale falls back to zh-CN");
Check(vCatalogPack.PreviewImage is null, "a cross-host preview image is dropped without dropping the pack");

foreach (string broken in new[] { "{ not json", "[]", "{\"packs\":{}}", "{\"schemaVersion\":2,\"packs\":[]}" })
{
    threw = false;
    try { LauncherThemeCatalog.Parse(broken, themeOrigin); }
    catch (InvalidDataException) { threw = true; }
    Check(threw, "a broken catalogue document is refused: " + broken);
}

// ---- 主题包下载：体积 / SHA-256 校验 + 取消 + 交给 store 安装 ---------------
byte[] themePackage = BuildThemePackage("good");
string themePackageSha = Sha256(themePackage);
string themeRoot = Path.Combine(Path.GetTempPath(), "launcher-theme-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(themeRoot);

string themeDownloadCatalog = $$"""
{
  "schemaVersion": 1,
  "packs": [
    { "id": "good", "displayName": "Good theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/good/20261203_1/good.vitheme",
      "description": { "zh-CN": "测试主题" } },
    { "id": "tampered", "displayName": "Tampered theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/tampered/20261203_1/tampered.vitheme" },
    { "id": "short", "displayName": "Short theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/short/20261203_1/short.vitheme" }
  ]
}
""";

try
{
    await using var themeServer = new TestEndpoint(request =>
    {
        string path = request.Path;
        if (path.EndsWith("/themes.json", StringComparison.Ordinal))
            return TestResponse.Json(themeDownloadCatalog);
        if (path.Contains("/tampered/", StringComparison.Ordinal))
            return TestResponse.Bytes(200, "application/octet-stream",
                themePackage.Select(value => (byte)(value ^ 0xFF)).ToArray());
        if (path.Contains("/short/", StringComparison.Ordinal))
            return TestResponse.Bytes(200, "application/octet-stream", themePackage[..100]);
        return TestResponse.Bytes(200, "application/octet-stream", themePackage);
    });

    var themeClient = new LauncherThemeCatalogClient(new HttpClient(),
        themeServer.BaseUrl + "/theme-packs/themes.json");
    var remoteThemeCatalog = await themeClient.FetchAsync(CancellationToken.None);
    Check(remoteThemeCatalog.Packs.Count == 3, "the served catalogue parses into three packs");

    string downloadDir = Path.Combine(themeRoot, "downloads");
    long progressReports = 0;
    var themeProgress = new InlineProgress<LauncherThemeDownloadProgress>(_ => progressReports += 1);
    var goodCatalogPack = remoteThemeCatalog.Packs.Single(pack => pack.Id == "good");
    string downloadedPack = await themeClient.DownloadAsync(goodCatalogPack, downloadDir, themeProgress,
        CancellationToken.None);
    Check(File.ReadAllBytes(downloadedPack).SequenceEqual(themePackage), "the downloaded pack matches the served bytes");
    Check(downloadedPack.EndsWith(".vitheme", StringComparison.Ordinal), "a finished download is renamed to .vitheme");
    Check(Directory.GetFiles(downloadDir, "*.part").Length == 0, "no .part file survives a clean download");
    Check(progressReports > 0, "download progress is reported");

    string rejectedDir = Path.Combine(themeRoot, "rejected");
    threw = false;
    try
    {
        await themeClient.DownloadAsync(remoteThemeCatalog.Packs.Single(pack => pack.Id == "tampered"), rejectedDir,
            null, CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.HashMismatch;
    }
    Check(threw, "a SHA-256 mismatch is refused");
    Check(!Directory.EnumerateFileSystemEntries(rejectedDir).Any(), "a hash-mismatched download leaves no file behind");

    threw = false;
    try
    {
        await themeClient.DownloadAsync(remoteThemeCatalog.Packs.Single(pack => pack.Id == "short"), rejectedDir,
            null, CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.SizeMismatch;
    }
    Check(threw, "a size mismatch is refused");
    Check(!Directory.EnumerateFileSystemEntries(rejectedDir).Any(), "a short download leaves no file behind");

    string copyPath = Path.Combine(themeRoot, "verify-copy.vitheme");
    File.WriteAllBytes(copyPath, themePackage);
    threw = false;
    try
    {
        await LauncherThemeCatalogClient.VerifyAsync(copyPath, themePackage.Length + 1, themePackageSha,
            CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.SizeMismatch;
    }
    Check(threw, "verification rejects a wrong length");

    threw = false;
    try
    {
        await LauncherThemeCatalogClient.VerifyAsync(copyPath, themePackage.Length, new string('0', 64),
            CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.HashMismatch;
    }
    Check(threw, "verification rejects a wrong hash");

    using var cancelSource = new CancellationTokenSource();
    int cancelReports = 0;
    var cancellingProgress = new InlineProgress<LauncherThemeDownloadProgress>(value =>
    {
        if (value.Received > 0 && Interlocked.Increment(ref cancelReports) == 1)
            cancelSource.Cancel();
    });
    string cancelDir = Path.Combine(themeRoot, "cancelled");
    threw = false;
    try
    {
        await themeClient.DownloadAsync(goodCatalogPack, cancelDir, cancellingProgress, cancelSource.Token);
    }
    catch (OperationCanceledException)
    {
        threw = true;
    }
    Check(threw, "a cancelled download surfaces as OperationCanceledException");
    Check(!Directory.EnumerateFileSystemEntries(cancelDir).Any(), "a cancelled download removes its .part file");

    string themeStorePath = Path.Combine(themeRoot, "store");
    Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", themeStorePath);
    try
    {
        var themeStore = new LauncherThemePackStore();
        var installedTheme = await themeStore.InstallArchiveAsync(downloadedPack);
        Check(installedTheme.Id == "good" && installedTheme.GameVariant == "vi",
            "a verified download installs through the theme store");
        Check(themeStore.LoadInstalled().Single().Id == "good", "the store lists the freshly installed pack");
        Check(themeStore.Uninstall("good"), "the freshly installed pack uninstalls");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", null);
    }

    var installRecords = new LauncherThemeInstallRecords(Path.Combine(themeRoot, "records", "installed.json"));
    installRecords.Record("good", "20261203_1", DateTimeOffset.UtcNow);
    Check(installRecords.Version("good") == "20261203_1", "the install record remembers the catalogue version");
    installRecords.Prune(Array.Empty<string>());
    Check(installRecords.Version("good") is null, "pruning drops records for removed themes");
    var missingRecords = new LauncherThemeInstallRecords(Path.Combine(themeRoot, "records", "absent.json"));
    Check(missingRecords.Version("good") is null, "a missing record file reads as empty");
}
finally
{
    Directory.Delete(themeRoot, recursive: true);
}

// 有效 .vitheme（ZIP）：theme.json + 两张「不可压缩」的帧，保证下载跨越多次读取，
// 这样进度与取消才不会因为一次读完而测不到。
static byte[] BuildThemePackage(string id)
{
    var random = new Random(20261203);
    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
    {
        var manifest = new
        {
            schemaVersion = 1,
            id,
            displayName = "GTA VI Store Test",
            gameVariant = "vi",
            loadingTextLayout = "VI",
            frameDurationMilliseconds = 100,
            buttonSounds = Array.Empty<object>(),
            launcherIntroFrames = new[] { "intro.webp" },
            gameLaunchLoopFrames = new[] { "loop.webp" }
        };
        using (var writer = new StreamWriter(archive.CreateEntry("theme.json").Open(), new UTF8Encoding(false)))
            writer.Write(JsonSerializer.Serialize(manifest));
        foreach (string name in new[] { "intro.webp", "loop.webp" })
        {
            byte[] frame = new byte[180_000];
            random.NextBytes(frame);
            using var stream = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
            stream.Write(frame);
        }
    }

    return memory.ToArray();
}
// ---- 本地仓库卸载：目录安全判定、着色器开关、删不掉就不清登记 ----
// 卸载的顺序是"先删文件、确认删干净、再清登记"，所以这里不但验判定，也验真实删除与失败分支。
string removalGameDir = Path.Combine(removalRoot, "game");
Directory.CreateDirectory(removalGameDir);
Check(LauncherPaths.DataDir == removalDataDir, "the check data dir points at the temp area");
foreach (string unsafeRoot in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "user-data") })
{
    bool refused = false;
    try { LauncherPaths.EnsureDataOutsideInstallation(unsafeRoot); }
    catch (InvalidOperationException) { refused = true; }
    Check(refused, "an update must not swap the active data directory out of the installation");
}
LauncherPaths.EnsureDataOutsideInstallation(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + "-data");
if (Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) is { } installParent)
    LauncherPaths.EnsureDataOutsideInstallation(installParent.FullName);

string installDir = Path.Combine(removalGameDir, "repo", "owner_name", "20261203_1", "universal");
string shaderDir = Path.Combine(removalDataDir, "cache", "per-port", "owner-name");
Directory.CreateDirectory(installDir);
Directory.CreateDirectory(shaderDir);
File.WriteAllText(Path.Combine(installDir, "victory.exe"), "binary");
File.WriteAllText(Path.Combine(shaderDir, "pipeline.bin"), new string('x', 128));

Check(LauncherRepositoryRemoval.SafetyRefusal("", removalDataDir, removalGameDir).Length > 0,
    "an empty folder is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(@"relative\port", removalDataDir, removalGameDir).Length > 0,
    "a relative folder is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(@"C:\", removalDataDir, removalGameDir).Length > 0,
    "a drive root is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalDataDir, removalDataDir, removalGameDir).Length > 0,
    "the data dir itself is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(Path.Combine(removalDataDir, "cache"), removalDataDir, removalGameDir).Length > 0,
    "a direct child of the data dir is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(shaderDir, removalDataDir, removalGameDir).Length == 0,
    "a cache folder deep inside the data dir is allowed (that is where shader caches live)");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalRoot, removalDataDir, removalGameDir).Length > 0,
    "an ancestor of the data dir is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalGameDir, removalDataDir, removalGameDir).Length > 0,
    "the game dir itself is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(installDir, removalDataDir, removalGameDir).Length == 0,
    "an install folder under the game dir is allowed");

var keepShaders = LauncherRepositoryRemoval.Plan("owner/name", [installDir], [shaderDir],
    deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
Check(keepShaders.Folders.Count == 1 && keepShaders.Folders[0] == installDir,
    "the shader cache stays out of the plan when the toggle is off");

var withShaders = LauncherRepositoryRemoval.Plan("owner/name", [installDir, installDir], [shaderDir],
    deleteFiles: true, deleteShaders: true, removalDataDir, removalGameDir);
Check(withShaders.Folders.Count == 2, "install and shader folders are both planned, duplicates dropped");
Check(withShaders.Refused.Count == 0, "no valid folder is refused");

var mixedPlan = LauncherRepositoryRemoval.Plan("owner/name", [removalDataDir, installDir], [],
    deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
Check(mixedPlan.Folders.Count == 1 && mixedPlan.Refused.Count == 1,
    "a folder inside the data dir is refused while the safe one still goes");
Check(mixedPlan.Refused[0].Reason.Length > 0, "a refused folder carries its reason");

var unregisterPlan = LauncherRepositoryRemoval.Plan("owner/name", [installDir], [shaderDir],
    deleteFiles: false, deleteShaders: false, removalDataDir, removalGameDir);
Check(unregisterPlan.Folders.Count == 0, "removing from the list only touches no folder");

LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = "owner/name",
    Version = "20261203_1",
    BuildId = "universal",
    Directory = installDir,
    FileName = "victory.exe",
    SizeBytes = 6,
    Sha256 = "deadbeef",
    InstalledAt = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
});
Check(LauncherInstalledBuilds.IsVersionInstalled("owner/name", "20261203_1"),
    "the recorded build reads as installed while the exe is there");

string indexJson = File.ReadAllText(LauncherInstalledBuilds.StoreFile);
var existingBuild = LauncherInstalledBuilds.Load().First(item => item.Repo == "owner/name");
File.WriteAllText(LauncherInstalledBuilds.StoreFile, "[broken");
threw = false;
try { LauncherInstalledBuilds.Record(existingBuild); }
catch (IOException) { threw = true; }
Check(threw && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == "[broken",
    "recording an install never overwrites an unreadable index");
File.WriteAllText(LauncherInstalledBuilds.StoreFile, indexJson);
if (OperatingSystem.IsWindows())
{
    using var lockedIndex = File.Open(LauncherInstalledBuilds.StoreFile, FileMode.Open, FileAccess.Read, FileShare.Read);
    threw = false;
    try { LauncherInstalledBuilds.Forget("owner/name", "20261203_1", "universal"); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { threw = true; }
    Check(threw && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == indexJson &&
        !Directory.EnumerateFiles(Path.GetDirectoryName(LauncherInstalledBuilds.StoreFile)!, "launcher-builds.json.*.tmp").Any(),
        "a blocked commit reports failure, preserves the index and cleans its staging file");
}
File.WriteAllText(LauncherInstalledBuilds.StoreFile, indexJson.Insert(indexJson.IndexOf('[') + 1,
    """null, {"repo": null}, """));
Check(LauncherInstalledBuilds.IsVersionInstalled("owner/name", "20261203_1"),
    "null entries cannot hide valid records in the same installation index");
File.WriteAllText(LauncherInstalledBuilds.StoreFile, indexJson);
var installedSnapshot = LauncherInstalledBuilds.CaptureInstalledVersions();
Check(installedSnapshot("OWNER/Name", "20261203_1") && !installedSnapshot("owner/name", "missing"),
    "installed version lookups are case insensitive and specific to a version");
var outcome = LauncherRepositoryRemoval.Execute(withShaders);
Check(installedSnapshot("owner/name", "20261203_1") &&
    !LauncherInstalledBuilds.CaptureInstalledVersions()("owner/name", "20261203_1"),
    "each refresh sees current disk state without changing an existing snapshot");
Check(outcome.Ok && outcome.Leftover.Count == 0, "execute deletes every planned folder");
Check(!Directory.Exists(installDir), "the install folder is gone after execute");
Check(!Directory.Exists(shaderDir), "the shader cache is gone after execute");

LauncherRepositoryRemoval.PruneEmptyParents(installDir, Path.Combine(removalGameDir, "repo"));
Check(!Directory.Exists(Path.Combine(removalGameDir, "repo", "owner_name")),
    "empty repository folders are pruned");
Check(Directory.Exists(Path.Combine(removalGameDir, "repo")), "pruning stops at the ports root");

LauncherInstalledBuilds.Forget("owner/name", "20261203_1", "universal");
Check(LauncherInstalledBuilds.Load().All(entry => entry.Repo != "owner/name"),
    "the build record is cleared once the files are gone");

// 删不掉的时候必须报失败：调用方据此保留登记，用户还能重试。
string lockedDir = Path.Combine(removalGameDir, "repo", "locked_repo", "20261203_1");
Directory.CreateDirectory(lockedDir);
string lockedFile = Path.Combine(lockedDir, "locked.exe");
File.WriteAllText(lockedFile, "still open");
using (new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
{
    var lockedPlan = LauncherRepositoryRemoval.Plan("locked/repo", [lockedDir], [],
        deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
    var lockedOutcome = LauncherRepositoryRemoval.Execute(lockedPlan);
    Check(!lockedOutcome.Ok, "a locked install folder reports failure instead of pretending to be gone");
    Check(lockedOutcome.Leftover.Contains(lockedDir), "the still-present folder is reported as leftover");
}
Check(Directory.Exists(lockedDir), "the folder survives, so the registration can be kept for a retry");

// 进度回调路径：逐项删除并把进度推到 100%。
string progressDir = Path.Combine(removalGameDir, "repo", "progress_repo", "20261203_1");
Directory.CreateDirectory(Path.Combine(progressDir, "nested"));
File.WriteAllText(Path.Combine(progressDir, "a.bin"), "1");
File.WriteAllText(Path.Combine(progressDir, "nested", "b.bin"), "2");
var progressEvents = new List<RepositoryRemovalProgress>();
var progressPlan = LauncherRepositoryRemoval.Plan("progress/repo", [progressDir], [],
    deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
var progressOutcome = LauncherRepositoryRemoval.Execute(progressPlan, progressEvents.Add);
Check(progressOutcome.Ok && !Directory.Exists(progressDir), "progress execute removes nested folder tree");
Check(progressEvents.Any(e => e.Indeterminate) && progressEvents.Any(e => !e.Indeterminate && e.TotalItems >= 3 && e.CompletedItems == e.TotalItems),
    "progress callback emits scanning and 100% completion states");

// ---- 单版本卸载与回退提升（Issue：支持单独卸载仓库小版本） ----------------
string multiPortsRoot = Path.Combine(removalGameDir, "repo");
string multiRepo = "owner/multi";
string v070ZhDir = Path.Combine(multiPortsRoot, "owner_multi", "20261209_2", "universal");
string v070EnDir = Path.Combine(multiPortsRoot, "owner_multi", "20261209_1", "universal");
string v063ZhDir = Path.Combine(multiPortsRoot, "owner_multi", "20261203_1", "universal");
string v080MissingDir = Path.Combine(multiPortsRoot, "owner_multi", "20261210_1", "universal");
string v070ZhShader = Path.Combine(removalDataDir, "ports", "owner-multi", "20261209_2", "home", "cache");
string v070EnShader = Path.Combine(removalDataDir, "ports", "owner-multi", "20261209_1", "home", "cache");
string v063ZhShader = Path.Combine(removalDataDir, "ports", "owner-multi", "20261203_1", "home", "cache");
string multiRepoLevelShader = Path.Combine(removalGameDir, "cache", "owner_multi");

foreach (string dir in new[] { v070ZhDir, v070EnDir, v063ZhDir, v070ZhShader, v070EnShader, v063ZhShader, multiRepoLevelShader })
    Directory.CreateDirectory(dir);
File.WriteAllText(Path.Combine(v070ZhDir, "port.exe"), "v070zh");
File.WriteAllText(Path.Combine(v070EnDir, "port.exe"), "v070en");
File.WriteAllText(Path.Combine(v063ZhDir, "port.exe"), "v063zh");
File.WriteAllText(Path.Combine(v070ZhShader, "s1.bin"), "aaa");
File.WriteAllText(Path.Combine(v070EnShader, "s2.bin"), "bbb");
File.WriteAllText(Path.Combine(v063ZhShader, "s3.bin"), "ccc");
File.WriteAllText(Path.Combine(multiRepoLevelShader, "repo.bin"), "rrrr");

// 非重叠体积统计：父目录与子目录同时传入不重复累加。
string nestedSizeParent = Path.Combine(removalRoot, "size-parent");
string nestedSizeChild = Path.Combine(nestedSizeParent, "child");
Directory.CreateDirectory(nestedSizeChild);
File.WriteAllBytes(Path.Combine(nestedSizeParent, "a.bin"), new byte[10]);
File.WriteAllBytes(Path.Combine(nestedSizeChild, "b.bin"), new byte[25]);
Check(LauncherRepositoryRemoval.SumNonOverlappingDirSizes([nestedSizeChild, nestedSizeParent, nestedSizeChild]) == 35,
    "non-overlapping dir size sums nested parent and child only once");

Check(LauncherPaths.DirSize(nestedSizeParent, 0) == 0 && LauncherPaths.DirSize(nestedSizeParent, 1) == 10 &&
      LauncherPaths.DirSize(nestedSizeParent, 2) == 35, "directory size counts the final file at the limit");

// One activation shares disk measurements between rows and totals. A later one
// must discover file changes, and leaving the page must cancel even a cache hit.
using (var stopScan = new CancellationTokenSource())
{
    var usage = new LauncherRepositoryRemoval.DirectorySizeScan(stopScan.Token);
    Check(usage.Sum([nestedSizeChild]) == 25 && usage.Sum([nestedSizeParent, nestedSizeChild]) == 35,
        "per-version and repository measurements count overlapping directories once");
    File.WriteAllBytes(Path.Combine(nestedSizeChild, "new.bin"), new byte[12]);
    Check(usage.Sum([nestedSizeChild, nestedSizeChild + Path.DirectorySeparatorChar]) == 25 &&
        usage.Sum([nestedSizeParent]) == 35, "repeated roots use this activation's measurements");
    Check(new LauncherRepositoryRemoval.DirectorySizeScan(default).Sum([nestedSizeParent]) == 47,
        "opening the page again includes recent file changes");
    stopScan.Cancel();
    bool cancelledScan = false, cancelledWalk = false;
    try { usage.Sum([nestedSizeChild]); }
    catch (OperationCanceledException) { cancelledScan = true; }
    try { LauncherPaths.DirSize(nestedSizeParent, cancellation: stopScan.Token); }
    catch (OperationCanceledException) { cancelledWalk = true; }
    Check(cancelledScan && cancelledWalk, "cancellation stops both cached totals and new directory walks");
}

// Directory ownership must be rechecked on actual execution, even with progress reporting.
{
    string ports = Path.Combine(removalRoot, "guard-ports");
    const string owner = "guard/A";
    string top = Directory.CreateDirectory(Path.Combine(ports, LauncherPaths.RepoSegment(owner), "v1", "default")).FullName;
    string child = Directory.CreateDirectory(Path.Combine(top, "nested")).FullName;
    string sentinel = Path.Combine(child, "file.exe");
    File.WriteAllText(sentinel, "nested data");
    var buildA = new InstalledBuild { Repo = owner, Version = "v1", BuildId = "default",
        Directory = top, FileName = "game.exe", SizeBytes = 1 };
    File.WriteAllText(Path.Combine(top, buildA.FileName), "x");
    LauncherInstalledBuilds.Record(buildA);
    VersionRemovalPlan Preview(string folder, string[]? protect = null, bool delete = true) =>
        LauncherRepositoryRemoval.PlanVersionRemoval(owner,
            [new("v1", "v1", "", "", ["default"], [folder], [], true, true)], null, [], [],
            false, delete, false, removalDataDir, removalGameDir, new RemovalProtection(ports, protect ?? []));
    var confirmed = Preview(top).DiskPlan;
    Check(confirmed.Folders.SequenceEqual([top]) && confirmed.BlockedReason is null,
        "a registered build at its deployment location can be removed");
    Check(Preview(child).DiskPlan.BlockedReason != null && Preview(top, [child]).DiskPlan.BlockedReason != null
        && Preview(top, [ports]).DiskPlan.BlockedReason != null && Preview(top, [top]).DiskPlan.BlockedReason != null,
        "reject unregistered paths and overlapping configured save or backup roots in either direction");
    foreach (string path in new[] { "relative", LauncherPaths.SaveBackupDir,
        Path.Combine(removalDataDir, "data", "7952987A"), Path.Combine(removalDataDir, "7952987A", "saves", "slot") })
        Check(LauncherRepositoryRemoval.Plan(owner, [path], [], true, false, removalDataDir, removalGameDir)
            is { Folders.Count: 0, Refused.Count: 1 }, "unsafe root excluded at planning: " + path);

    if (OperatingSystem.IsWindows())
    {
        string alias = Path.Combine(removalRoot, "save-junction");
        var junction = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "New-Item -ItemType Junction -Path $env:GUARD_LINK -Target $env:GUARD_TARGET -ErrorAction Stop | Out-Null" },
            Environment = { ["GUARD_LINK"] = alias, ["GUARD_TARGET"] = child },
        };
        using var process = System.Diagnostics.Process.Start(junction)!;
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0 && Preview(top, [alias]).DiskPlan.BlockedReason != null
            && LauncherRepositoryRemoval.SafetyRefusal(alias, removalDataDir, removalGameDir).Length > 0,
            "junctions are invalid deletion targets and protect the real location of aliased saves");
        if (Directory.Exists(alias)) Directory.Delete(alias);
    }

    var buildB = new InstalledBuild { Repo = "guard/B", Version = "v2", BuildId = "default",
        Directory = child, FileName = "file.exe" };
    LauncherInstalledBuilds.Record(buildB);
    Check(Preview(top).DiskPlan is { Folders.Count: 0, BlockedReason: not null }
        && !LauncherRepositoryRemoval.Execute(confirmed).Ok
        && !LauncherRepositoryRemoval.Execute(confirmed, _ => { }).Ok && File.Exists(sentinel),
        "another repository registered after preview protects the entire subtree");
    foreach (string conflict in new[] { top, ports })
    {
        buildB.Directory = conflict;
        LauncherInstalledBuilds.Record(buildB);
        Check(Preview(top).DiskPlan.BlockedReason != null && !LauncherRepositoryRemoval.Execute(confirmed).Ok
            && File.Exists(sentinel), "another repository sharing or owning the parent prevents removal");
    }
    buildB.Directory = "relative";
    LauncherInstalledBuilds.Record(buildB);
    Check(Preview(top).DiskPlan.BlockedReason != null && !LauncherRepositoryRemoval.Execute(confirmed).Ok
        && File.Exists(sentinel), "a relative registration blocks both new and previously confirmed disk deletions");
    Check(LauncherRepositoryRemoval.Execute(Preview(top, delete: false).DiskPlan).Ok
        && LauncherInstalledBuilds.CommitRemoval(() => LauncherInstalledBuilds.ForgetRepository(owner)) == 1
        && LauncherInstalledBuilds.Load().Any(b => b.Repo == buildB.Repo && b.Directory == "relative")
        && File.Exists(sentinel), "relative paths do not prevent unrelated unregister-only operations");
    Check(LauncherInstalledBuilds.CommitRemoval(() => LauncherInstalledBuilds.ForgetRepository(buildB.Repo)) == 1
        && LauncherInstalledBuilds.Load().All(b => b.Repo != buildB.Repo) && File.Exists(sentinel),
        "a relative registration can itself be cleared without deleting files");
    buildA.Source = "adopt";
    LauncherInstalledBuilds.Record(buildA);
    Check(Preview(top).DiskPlan.BlockedReason != null && !LauncherRepositoryRemoval.Execute(confirmed).Ok &&
        LauncherRepositoryRemoval.Execute(Preview(top, delete: false).DiskPlan).Ok && File.Exists(sentinel),
        "external adoption only permits unregistering, even at an expected deployment path");
    buildA.Source = "";
    LauncherInstalledBuilds.Record(buildA);
    var prior = File.ReadAllText(LauncherInstalledBuilds.StoreFile).Replace("\"repo\":", "\"futureFlag\":true, \"repo\":");
    File.WriteAllText(LauncherInstalledBuilds.StoreFile, "[null]");
    Check(Preview(top).DiskPlan.BlockedReason != null && !LauncherRepositoryRemoval.Execute(confirmed).Ok
        && File.Exists(sentinel), "a partial installation ledger cannot authorize deletion");
    bool blockedPartial = false;
    try { LauncherInstalledBuilds.CommitRemoval(() => LauncherInstalledBuilds.ForgetRepository(owner)); }
    catch (IOException) { blockedPartial = true; }
    Check(blockedPartial && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == "[null]",
        "unregister-only changes cannot overwrite an incomplete ledger");
    File.WriteAllText(LauncherInstalledBuilds.StoreFile, prior);

    bool saveFailure = false;
    try
    {
        LauncherInstalledBuilds.CommitRemoval<int>(() =>
        {
            LauncherInstalledBuilds.ForgetRepository(owner);
            throw new IOException("Settings write failed.");
        });
    }
    catch (IOException) { saveFailure = true; }
    Check(saveFailure && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == prior,
        "failed settings persistence restores registrations and reports failure");
    Directory.Move(top, top + "-previous");
    Directory.CreateDirectory(top);
    string replacement = Path.Combine(top, "other.txt");
    File.WriteAllText(replacement, "replacement data");
    Check(!LauncherRepositoryRemoval.Execute(confirmed, _ => { }).Ok && File.Exists(replacement),
        "same path with a different directory identity is not the confirmed target");
    Check(LauncherInstalledBuilds.CommitRemoval(() => LauncherInstalledBuilds.ForgetRepository(owner)) == 1
        && LauncherInstalledBuilds.Load().All(b => b.Repo != owner),
        "retry can unregister after a settings failure");
}

LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = multiRepo, Version = "20261209_2", BuildId = "universal",
    Directory = v070ZhDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "aa",
    InstalledAt = "2026-12-09T12:00:00Z",
});
LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = multiRepo, Version = "20261209_1", BuildId = "universal",
    Directory = v070EnDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "bb",
    InstalledAt = "2026-12-09T10:00:00Z",
});
LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = multiRepo, Version = "20261203_1", BuildId = "universal",
    Directory = v063ZhDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "cc",
    InstalledAt = "2026-12-03T10:00:00Z",
});

var multiSnapshots = new List<InstalledVersionSnapshot>
{
    new("20261209_2", "v0.7.0 中文版", "2026-12-09T02:00:00Z", "2026-12-09T12:00:00Z",
        ["universal"], [v070ZhDir], [v070ZhShader], IsCurrent: true, FolderExists: true),
    new("20261209_1", "v0.7.0", "2026-12-09T01:00:00Z", "2026-12-09T10:00:00Z",
        ["universal"], [v070EnDir], [v070EnShader], IsCurrent: false, FolderExists: true),
    new("20261203_1", "v0.6.3 中文版", "2026-12-03T01:00:00Z", "2026-12-03T10:00:00Z",
        ["universal"], [v063ZhDir], [v063ZhShader], IsCurrent: false, FolderExists: true),
};

// 1) 共享缓存模式下卸载非当前版本：即使勾选删着色器，也绝不碰任何着色器缓存目录。
var sharedModeSinglePlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    multiRepo, multiSnapshots, "20261203_1",
    repoExtraInstallDirs: [v070ZhDir],
    repoLevelShaderDirs: [multiRepoLevelShader],
    perVersionShaderIsolation: false,
    deleteFiles: true,
    deleteShaders: true,
    removalDataDir, removalGameDir);
Check(sharedModeSinglePlan.Scope == RepositoryRemovalScope.SingleVersionKeepCurrent,
    "uninstalling non-current version keeps current registration");
Check(sharedModeSinglePlan.PlannedInstallFolders.SequenceEqual([v063ZhDir]),
    "non-current removal targets only that version install dir");
Check(sharedModeSinglePlan.PlannedShaderFolders.Count == 0 && !sharedModeSinglePlan.RemovesShaderCache,
    "shared shader cache mode never deletes shaders on single-version uninstall");

// 2) 版本隔离模式（perPort）下卸载非当前版本：只删该版本目录 + 该版本专属着色器，保留当前版本与其它版本。
var isolatedNonCurrentPlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    multiRepo, multiSnapshots, "20261203_1",
    repoExtraInstallDirs: [v070ZhDir],
    repoLevelShaderDirs: [multiRepoLevelShader],
    perVersionShaderIsolation: true,
    deleteFiles: true,
    deleteShaders: true,
    removalDataDir, removalGameDir);
Check(isolatedNonCurrentPlan.Scope == RepositoryRemovalScope.SingleVersionKeepCurrent
      && isolatedNonCurrentPlan.RemovesShaderCache
      && isolatedNonCurrentPlan.PlannedShaderFolders.SequenceEqual([v063ZhShader]),
    "perPort single-version removal targets only that version's isolated shader cache");
var isolatedNonCurrentExec = LauncherRepositoryRemoval.Execute(isolatedNonCurrentPlan.DiskPlan);
Check(isolatedNonCurrentExec.Ok && !Directory.Exists(v063ZhDir) && !Directory.Exists(v063ZhShader),
    "non-current version install dir and per-version shader cache are deleted");
Check(Directory.Exists(v070ZhDir) && Directory.Exists(v070EnDir)
      && Directory.Exists(v070ZhShader) && Directory.Exists(v070EnShader) && Directory.Exists(multiRepoLevelShader),
    "other installed versions and shared/repo shader caches stay intact");
LauncherRepositoryRemoval.PruneEmptyParents(v063ZhDir, multiPortsRoot);
LauncherRepositoryRemoval.PruneEmptyShaderParents(v063ZhShader, removalDataDir, string.Empty, Path.Combine(removalGameDir, "cache"));
Check(!Directory.Exists(Path.Combine(multiPortsRoot, "owner_multi", "20261203_1"))
      && Directory.Exists(Path.Combine(multiPortsRoot, "owner_multi"))
      && !Directory.Exists(Path.Combine(removalDataDir, "ports", "owner-multi", "20261203_1"))
      && Directory.Exists(Path.Combine(removalDataDir, "ports", "owner-multi", "20261209_2")),
    "pruning removes empty single-version shells while preserving sibling versions");

bool nonCurrentPromoted = false;
bool nonCurrentCleared = false;
bool nonCurrentForgotShader = false;
string nonCurrentSelected = "20261209_2";
var nonCurrentCommit = LauncherRepositoryRemoval.CommitRemoval(
    isolatedNonCurrentPlan,
    currentInstalledVersion: "20261209_2",
    selectedRepo: multiRepo,
    selectedVersion: nonCurrentSelected,
    setCurrentInstalledBuild: _ => nonCurrentPromoted = true,
    clearRepositoryRegistration: () => nonCurrentCleared = true,
    forgetShaderCompiled: () => nonCurrentForgotShader = true,
    setSelectedVersion: v => nonCurrentSelected = v);
Check(nonCurrentCommit.Scope == RepositoryRemovalScope.SingleVersionKeepCurrent
      && !nonCurrentPromoted && !nonCurrentCleared && !nonCurrentForgotShader && nonCurrentSelected == "20261209_2",
    "committing non-current removal preserves Installed, LaunchProfile, shader compiled mark, and SelectedVersion");
Check(!LauncherInstalledBuilds.IsVersionInstalled(multiRepo, "20261203_1")
      && LauncherInstalledBuilds.IsVersionInstalled(multiRepo, "20261209_2")
      && LauncherInstalledBuilds.IsVersionInstalled(multiRepo, "20261209_1"),
    "only the uninstalled minor version is removed from launcher-builds.json");

// 3) 仅移出列表（deleteFiles=false）：不动磁盘文件和着色器缓存，仅清除对应版本登记。
Directory.CreateDirectory(v063ZhDir);
File.WriteAllText(Path.Combine(v063ZhDir, "port.exe"), "v063zh");
Directory.CreateDirectory(v063ZhShader);
File.WriteAllText(Path.Combine(v063ZhShader, "s3.bin"), "ccc");
LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = multiRepo, Version = "20261203_1", BuildId = "universal",
    Directory = v063ZhDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "cc",
    InstalledAt = "2026-12-03T10:00:00Z",
});
var unregisterSinglePlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    multiRepo, multiSnapshots, "20261203_1",
    repoExtraInstallDirs: [v070ZhDir],
    repoLevelShaderDirs: [multiRepoLevelShader],
    perVersionShaderIsolation: true,
    deleteFiles: false,
    deleteShaders: true,
    removalDataDir, removalGameDir);
Check(unregisterSinglePlan.DiskPlan.Folders.Count == 0 && !unregisterSinglePlan.RemovesShaderCache,
    "unregister-only single-version plan touches zero files and zero shader caches");
var unregisterSingleExec = LauncherRepositoryRemoval.Execute(unregisterSinglePlan.DiskPlan);
Check(unregisterSingleExec.Ok, "unregister-only execute succeeds");
LauncherRepositoryRemoval.CommitRemoval(
    unregisterSinglePlan, "20261209_2", multiRepo, "20261209_2",
    _ => { }, () => { }, () => { }, _ => { });
Check(Directory.Exists(v063ZhDir) && File.Exists(Path.Combine(v063ZhDir, "port.exe")) && Directory.Exists(v063ZhShader),
    "unregister-only keeps files and shaders intact on disk");
Check(!LauncherInstalledBuilds.Load().Any(e => e.Repo == multiRepo && e.Version == "20261203_1"),
    "unregister-only removes only that version's build record");

// 4) 多版本共用同一目录 / 上级目录保护：绝不误删仍在被保留版本使用的目录。
string sharedVersionDir = Path.Combine(multiPortsRoot, "owner_shared", "shared_bin");
Directory.CreateDirectory(sharedVersionDir);
File.WriteAllText(Path.Combine(sharedVersionDir, "port.exe"), "shared");
LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = "owner/shared", Version = "20261209_2", BuildId = "universal",
    Directory = sharedVersionDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "s1",
    InstalledAt = "2026-12-09T12:00:00Z",
});
LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = "owner/shared", Version = "20261209_1", BuildId = "universal",
    Directory = sharedVersionDir, FileName = "port.exe", SizeBytes = 6, Sha256 = "s2",
    InstalledAt = "2026-12-09T10:00:00Z",
});
var sharedSnapshots = new List<InstalledVersionSnapshot>
{
    new("20261209_2", "v0.7.0", "2026-12-09T02:00:00Z", "2026-12-09T12:00:00Z",
        ["universal"], [sharedVersionDir], [], IsCurrent: true, FolderExists: true),
    new("20261209_1", "v0.6.9", "2026-12-09T01:00:00Z", "2026-12-09T10:00:00Z",
        ["universal"], [sharedVersionDir], [], IsCurrent: false, FolderExists: true),
};
var sharedDirPlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    "owner/shared", sharedSnapshots, "20261209_1",
    repoExtraInstallDirs: [], repoLevelShaderDirs: [],
    perVersionShaderIsolation: true, deleteFiles: true, deleteShaders: false,
    removalDataDir, removalGameDir);
Check(sharedDirPlan.DiskPlan.Folders.Count == 0
      && sharedDirPlan.ProtectedSharedFolders.Any(p => string.Equals(p, sharedVersionDir, StringComparison.OrdinalIgnoreCase))
      && sharedDirPlan.DiskPlan.Refused.Any(r => string.Equals(r.Path, sharedVersionDir, StringComparison.OrdinalIgnoreCase)),
    "shared install directory used by another kept version is protected from deletion");
var sharedDirExec = LauncherRepositoryRemoval.Execute(sharedDirPlan.DiskPlan);
Check(sharedDirExec.Ok && File.Exists(Path.Combine(sharedVersionDir, "port.exe")),
    "protected shared directory survives execution intact");
LauncherRepositoryRemoval.CommitRemoval(
    sharedDirPlan, "20261209_2", "owner/shared", "20261209_2",
    _ => { }, () => { }, () => { }, _ => { });
Check(LauncherInstalledBuilds.IsVersionInstalled("owner/shared", "20261209_2")
      && !LauncherInstalledBuilds.Load().Any(e => e.Repo == "owner/shared" && e.Version == "20261209_1"),
    "shared-dir version is forgotten while the kept version remains playable");

// 上级目录包含保留版本时同样受保护，防止旧版平铺目录卸载把子目录里的新版连带删掉。
string ancestorDir = Path.Combine(multiPortsRoot, "owner_nested");
string childKeptDir = Path.Combine(ancestorDir, "20261209_2", "universal");
Directory.CreateDirectory(childKeptDir);
File.WriteAllText(Path.Combine(childKeptDir, "port.exe"), "kept");
var nestedSnapshots = new List<InstalledVersionSnapshot>
{
    new("20261209_2", "v0.7.0", "2026-12-09T02:00:00Z", "2026-12-09T12:00:00Z",
        ["universal"], [childKeptDir], [], IsCurrent: true, FolderExists: true),
    new("legacy", "v0.1.0", "2026-01-01T00:00:00Z", "2026-01-01T00:00:00Z",
        ["universal"], [ancestorDir], [], IsCurrent: false, FolderExists: true),
};
var ancestorPlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    "owner/nested", nestedSnapshots, "legacy",
    repoExtraInstallDirs: [], repoLevelShaderDirs: [],
    perVersionShaderIsolation: true, deleteFiles: true, deleteShaders: false,
    removalDataDir, removalGameDir);
Check(ancestorPlan.DiskPlan.Folders.Count == 0
      && ancestorPlan.ProtectedSharedFolders.Any(p => string.Equals(p, ancestorDir, StringComparison.OrdinalIgnoreCase)),
    "ancestor directory containing another kept version is protected from deletion");

// 5) 卸载当前版本且同仓仍有其它已装版本：自动回退到磁盘上实际存在的剩余最新已装版本（跳过缺失目录的更新版本号）。
var promoteSnapshots = new List<InstalledVersionSnapshot>
{
    new("20261210_1", "v0.8.0", "2026-12-10T01:00:00Z", "2026-12-10T10:00:00Z",
        ["universal"], [v080MissingDir], [], IsCurrent: false, FolderExists: false),
    new("20261209_2", "v0.7.0 中文版", "2026-12-09T02:00:00Z", "2026-12-09T12:00:00Z",
        ["universal"], [v070ZhDir], [v070ZhShader], IsCurrent: true, FolderExists: true),
    new("20261209_1", "v0.7.0", "2026-12-09T01:00:00Z", "2026-12-09T10:00:00Z",
        ["universal"], [v070EnDir], [v070EnShader], IsCurrent: false, FolderExists: true),
};
var promotePlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    multiRepo, promoteSnapshots, "20261209_2",
    repoExtraInstallDirs: [v070ZhDir], repoLevelShaderDirs: [multiRepoLevelShader],
    perVersionShaderIsolation: true, deleteFiles: true, deleteShaders: true,
    removalDataDir, removalGameDir);
Check(promotePlan.Scope == RepositoryRemovalScope.SingleVersionPromoteFallback
      && promotePlan.PromotedVersion?.Version == "20261209_1",
    "uninstalling current version promotes the newest existing remaining version over missing folders");
var promoteExec = LauncherRepositoryRemoval.Execute(promotePlan.DiskPlan);
Check(promoteExec.Ok && !Directory.Exists(v070ZhDir) && !Directory.Exists(v070ZhShader) && Directory.Exists(v070EnDir),
    "removing current version deletes only its own directory and shader cache");
LauncherRepositoryRemoval.PruneEmptyParents(v070ZhDir, multiPortsRoot);
LauncherRepositoryRemoval.PruneEmptyShaderParents(v070ZhShader, removalDataDir, string.Empty, Path.Combine(removalGameDir, "cache"));
InstalledBuild? promotedTo = null;
bool promoteClearedRepo = false;
bool promoteForgotShader = false;
string promoteSelectedVersion = "20261209_2";
var promoteCommit = LauncherRepositoryRemoval.CommitRemoval(
    promotePlan,
    currentInstalledVersion: "20261209_2",
    selectedRepo: multiRepo,
    selectedVersion: promoteSelectedVersion,
    setCurrentInstalledBuild: build => promotedTo = build,
    clearRepositoryRegistration: () => promoteClearedRepo = true,
    forgetShaderCompiled: () => promoteForgotShader = true,
    setSelectedVersion: v => promoteSelectedVersion = v);
Check(promoteCommit.Scope == RepositoryRemovalScope.SingleVersionPromoteFallback
      && promotedTo?.Version == "20261209_1"
      && !promoteClearedRepo
      && promoteForgotShader
      && promoteSelectedVersion == "20261209_1",
    "promoting fallback updates Installed, forgets shader compiled mark, syncs SelectedVersion, and keeps LaunchProfile");

// 6) 卸载最后一个已装版本：自动等价为完整整仓卸载（清登记、清 LaunchProfile、清 SelectedVersion、删仓级缓存与空壳）。
var lastVersionSnapshot = new List<InstalledVersionSnapshot>
{
    new("20261209_1", "v0.7.0", "2026-12-09T01:00:00Z", "2026-12-09T10:00:00Z",
        ["universal"], [v070EnDir], [v070EnShader], IsCurrent: true, FolderExists: true),
};
var lastVersionPlan = LauncherRepositoryRemoval.PlanVersionRemoval(
    multiRepo, lastVersionSnapshot, "20261209_1",
    repoExtraInstallDirs: [v070EnDir],
    repoLevelShaderDirs: [multiRepoLevelShader],
    perVersionShaderIsolation: true,
    deleteFiles: true,
    deleteShaders: true,
    removalDataDir, removalGameDir);
Check(lastVersionPlan.Scope == RepositoryRemovalScope.FullRepository
      && lastVersionPlan.PromotedVersion is null
      && lastVersionPlan.RemovesShaderCache
      && lastVersionPlan.PlannedShaderFolders.Any(p => string.Equals(p, multiRepoLevelShader, StringComparison.OrdinalIgnoreCase)),
    "uninstalling the last remaining version upgrades to FullRepository removal including repo-level shader cache");
var lastVersionExec = LauncherRepositoryRemoval.Execute(lastVersionPlan.DiskPlan);
Check(lastVersionExec.Ok && !Directory.Exists(v070EnDir) && !Directory.Exists(v070EnShader) && !Directory.Exists(multiRepoLevelShader),
    "last-version removal deletes install folder and all repository shader caches");
// 清空之前用于 unregister-only 测试留下的磁盘壳，再验证空壳目录裁剪
LauncherPaths.DeleteTree(Path.Combine(multiPortsRoot, "owner_multi", "20261203_1"));
LauncherRepositoryRemoval.PruneEmptyParents(v070EnDir, multiPortsRoot);
Check(!Directory.Exists(Path.Combine(multiPortsRoot, "owner_multi")) && Directory.Exists(multiPortsRoot),
    "pruning after last-version removal cleans the empty repository directory up to ports root");
bool lastClearedRepo = false;
bool lastForgotShader = false;
string lastSelectedVersion = "20261209_1";
var lastCommit = LauncherRepositoryRemoval.CommitRemoval(
    lastVersionPlan,
    currentInstalledVersion: "20261209_1",
    selectedRepo: multiRepo,
    selectedVersion: lastSelectedVersion,
    setCurrentInstalledBuild: _ => { },
    clearRepositoryRegistration: () => lastClearedRepo = true,
    forgetShaderCompiled: () => lastForgotShader = true,
    setSelectedVersion: v => lastSelectedVersion = v);
Check(lastCommit.Scope == RepositoryRemovalScope.FullRepository
      && lastClearedRepo && lastForgotShader && lastSelectedVersion.Length == 0
      && LauncherInstalledBuilds.Load().All(e => e.Repo != multiRepo),
    "last-version commit clears Installed, LaunchProfile, shader compiled mark, SelectedVersion, and all build records");

Directory.Delete(removalRoot, recursive: true);

// ------------------------------------------------------------------ extras 的 source schema
// 可选组件（DLSS / FidelityFX 这类）现在由契约声明怎么装：启动器代下（source）或端口自己的命令（command）。
// 这里锁住解析结果，免得以后加字段把老契约读坏 —— 老契约只有 command，必须照旧能用。
const string ExtrasJson = """
[
  {
    "repo": "owner/extras",
    "title": { "zh-CN": "extras", "en": "extras" },
    "versions": [
      {
        "name": "20261204_1",
        "builds": [
          {
            "id": "universal",
            "executable": { "assetId": "a1", "fileName": "port.exe", "sizeBytes": 4, "sha256": "00" }
          }
        ],
        "extras": [
          {
            "id": "vendor-a",
            "target": "{dataDir}/vendor-a",
            "marker": "a_*.dll",
            "settingKey": "upscaler",
            "skipWhen": ["off"],
            "source": {
              "kind": "zip",
              "url": "https://example.invalid/sdk.zip",
              "sizeBytes": 123,
              "entries": ["*/bin/x64/*.dll", "*/license.txt"],
              "keepLayout": false,
              "stripPrefix": "/pkg/",
              "dir": "Streamline"
            }
          },
          {
            "id": "vendor-b",
            "target": "{dataDir}/vendor-b",
            "marker": "",
            "source": {
              "kind": "files",
              "files": [
                { "url": "https://example.invalid/kits/signedbin/x.dll", "sha256": "ABC123" },
                { "url": "https://example.invalid/kits/signedbin/y.dll", "name": "renamed.dll", "dir": "sub" }
              ]
            }
          },
          {
            "id": "legacy",
            "target": "{dataDir}/legacy",
            "marker": "old.dll",
            "command": ["get-old"]
          },
          {
            "id": "trainer-explicit",
            "target": "{dataDir}/trainer",
            "marker": "trainer.dll",
            "kind": "mod",
            "command": ["get-trainer"]
          },
          {
            "id": "worldsmith-legacy",
            "target": "{installDir}",
            "marker": "mods/worldsmith.dll",
            "command": ["get-worldsmith"]
          },
          {
            "id": "component-under-mods",
            "target": "{installDir}",
            "marker": "mods/component.dll",
            "kind": "component",
            "command": ["get-component"]
          },
          {
            "id": "dlss-runtime",
            "target": "{installDir}/dlss",
            "marker": "nvngx_dlss.dll",
            "command": ["get-dlss"]
          },
          { "id": "no-way", "target": "{dataDir}/no-way", "marker": "x.dll" },
          { "id": "no-target", "marker": "x.dll", "command": ["get-x"] }
        ]
      }
    ]
  }
]
""";

var extrasCatalog = RepositoryCatalog.Parse(ExtrasJson);
var extrasVersion = extrasCatalog.Find("owner/extras")?.Versions
    .FirstOrDefault(version => version.Name == "20261204_1");
Check(extrasVersion is { Extras.Count: 7 }, "extras with no install route or no target are dropped from the contract");

var zipExtra = extrasVersion!.Extras.First(extra => extra.Id == "vendor-a");
var zip = zipExtra.Source;
Check(zip is { Kind: "zip", IsUsable: true, Url: "https://example.invalid/sdk.zip", SizeBytes: 123, Dir: "Streamline" }
       && zip.Entries.Count == 2,
    "a zip source keeps url / size / entries / dir");
Check(zip is { KeepLayout: false, StripPrefix: "pkg" },
    "keepLayout: false and a slash-wrapped stripPrefix parse into the layout knobs");
Check(zipExtra.Command.Count == 0 && zipExtra.IsActionable && zipExtra.Marker == "a_*.dll"
       && zipExtra.SkipWhen.SequenceEqual(["off"]) && zipExtra.SettingKey == "upscaler",
    "source alone is enough: marker, skipWhen and settingKey still parse next to it");

var filesExtra = extrasVersion.Extras.First(extra => extra.Id == "vendor-b");
var files = filesExtra.Source;
Check(files is { Kind: "files", KeepLayout: true, StripPrefix: "" } && files.Files.Count == 2,
    "a files source defaults to keeping layout and to an empty stripPrefix");
Check(files!.Files[0].FileName == "x.dll" && files.Files[0].Sha256 == "abc123" && files.Files[0].Dir.Length == 0,
    "a file without a name falls back to the URL's last segment and lowercases its sha256");
Check(files.Files[1].FileName == "renamed.dll" && files.Files[1].Dir == "sub",
    "an explicit file name and subdirectory survive parsing");
Check(filesExtra.Marker.Length == 0 && filesExtra.IsActionable,
    "an extras entry may leave the marker empty and rely on its declared file list");

var legacyExtra = extrasVersion.Extras.First(extra => extra.Id == "legacy");
Check(legacyExtra.Source is null && legacyExtra.Command.SequenceEqual(["get-old"]) && legacyExtra.IsActionable,
    "an old contract with only a port command still parses and stays installable");

var explicitModExtra = extrasVersion.Extras.First(extra => extra.Id == "trainer-explicit");
Check(explicitModExtra.IsMod, "kind: mod explicitly classifies an extra as a Mod");
var legacyWorldsmithExtra = extrasVersion.Extras.First(extra => extra.Id == "worldsmith-legacy");
Check(legacyWorldsmithExtra.IsMod, "legacy marker under mods/ falls back to Mod classification");
var componentUnderModsExtra = extrasVersion.Extras.First(extra => extra.Id == "component-under-mods");
Check(!componentUnderModsExtra.IsMod, "kind: component overrides a marker under mods/");
var dlssRuntimeExtra = extrasVersion.Extras.First(extra => extra.Id == "dlss-runtime");
Check(!dlssRuntimeExtra.IsMod && !zipExtra.IsMod && !filesExtra.IsMod && !legacyExtra.IsMod,
    "DLSS runtime and ordinary extras remain non-Mods");


// ——— 管线预热判据（Darner 部署后「完全不 warm」那次事故）———————————————
// 端口 pipelines 目录里除了台账全是索引/输入。旧判据「有非空文件就算预热过」让玩家玩过一局
// 就永久打上 warm 标，从此一条管线都不热。新判据是白名单：warm-done.txt 有内容，或者
// host-pipelines.bin 晚于本次预编译的开始时间。这里按真机目录的样子一件件摆出来验。
string warmRoot = Path.Combine(Path.GetTempPath(), "launcher-warm-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(warmRoot);

string WarmDir(string name)
{
    string dir = Path.Combine(warmRoot, name, "pipelines");
    Directory.CreateDirectory(dir);
    return dir;
}

void PortFile(string dir, string name, int bytes, DateTime? writtenUtc = null)
{
    string path = Path.Combine(dir, name);
    File.WriteAllBytes(path, new byte[bytes]);
    if (writtenUtc is { } written)
        File.SetLastWriteTimeUtc(path, written);
}

// 真机现场（C:\...\ports\trustno1-darner\20261204_4\home\cache\pipelines）：
// 三本台账 + 索引 + 锁 + adapters + hardware-*，warm-done.txt 一直是 0 字节。
string realDir = WarmDir("real-deploy");
PortFile(realDir, "known-pipelines.bin", 4096);
PortFile(realDir, "known-shaders.bin", 2048);
PortFile(realDir, "early-pipelines.txt", 900);
PortFile(realDir, "slow-pipelines.txt", 300);
PortFile(realDir, "static-samplers.txt", 684);
PortFile(realDir, "adapters", 1);
PortFile(realDir, "hardware-10de-28a0", 1);
PortFile(realDir, "host-pipelines.lock", 0);
PortFile(realDir, "warm-done.txt", 0);
PortFile(realDir, "warm-bad.txt", 0);
DateTime since = new(2026, 12, 4, 10, 1, 47, DateTimeKind.Utc);
Check(!LauncherPipelineWarmup.Output(realDir, null).Produced,
    "indexes, locks, adapters and sampler ledgers are not pipeline warm output");
Check(!LauncherPipelineWarmup.Output(realDir, since).Produced,
    "the same index-only directory stays unproduced when checked against a run start");

// 玩一局时端口写出的 host-pipelines.bin：晚于本次开始才算这一轮的产物。
string libraryDir = WarmDir("library");
PortFile(libraryDir, "known-pipelines.bin", 4096, since);
PortFile(libraryDir, "host-pipelines.bin", 512, since.AddMinutes(5));
var freshLibrary = LauncherPipelineWarmup.Output(libraryDir, since);
Check(freshLibrary.Produced && freshLibrary.Evidence == LauncherPipelineWarmup.LibraryFile,
    "host-pipelines.bin written after the run start proves this run produced a pipeline library");
PortFile(libraryDir, "host-pipelines.bin", 512, since.AddMinutes(-5));
Check(!LauncherPipelineWarmup.Output(libraryDir, since).Produced,
    "host-pipelines.bin left over from an earlier run does not prove this run produced anything");
Check(!LauncherPipelineWarmup.Output(libraryDir, null).Produced,
    "without a run start an old library file never counts on its own");
PortFile(libraryDir, "host-pipelines.bin", 512, since);
Check(!LauncherPipelineWarmup.Output(libraryDir, since).Produced,
    "a library written exactly at the run start is not treated as newer");

// 只有 warm-done.txt 有内容才是与本次运行无关的既成事实。
string doneDir = WarmDir("warm-done");
PortFile(doneDir, "known-pipelines.bin", 4096);
PortFile(doneDir, "warm-done.txt", 3);
var doneOutput = LauncherPipelineWarmup.Output(doneDir, null);
Check(doneOutput.Produced && doneOutput.Evidence == LauncherPipelineWarmup.DoneFile,
    "a non-empty warm-done.txt is pipeline warm output on its own");
Check(LauncherPipelineWarmup.Output(Path.Combine(warmRoot, "missing", "pipelines"), since).Produced == false,
    "a directory that does not exist produces nothing");

// 索引指纹：大小 / 写入时间一变，上一次的 warm 记录就不再作数（P1 的失效与旧格式兼容）。
string indexDir = WarmDir("index-stamp");
string indexFile = Path.Combine(indexDir, "known-pipelines.bin");
PortFile(indexDir, "known-pipelines.bin", 1024, since);
var stamp = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(stamp.Exists && stamp.Size == 1024 && stamp.WriteTicks == since.Ticks,
    "the pipeline index fingerprint is its size plus last write time");
var warmRecord = new LauncherPipelineWarmup.WarmRecord("20261204_4", 1, true, stamp);
string encodedRecord = warmRecord.Encode();
Check(LauncherPipelineWarmup.WarmRecord.TryParse(encodedRecord, out var roundTripped)
       && roundTripped.Version == "20261204_4" && roundTripped.Attempts == 1 && roundTripped.Warmed
       && roundTripped.Index == stamp,
    "a warm record round-trips its version, attempts and index fingerprint");
Check(warmRecord.IsWarmFor("20261204_4", stamp)
       && !warmRecord.IsWarmFor("20261204_5", stamp),
    "the fingerprint keeps the warm mark valid for one version only");
PortFile(indexDir, "known-pipelines.bin", 1024, since.AddMinutes(3));
var newerMtime = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(newerMtime.Exists && newerMtime.Size == stamp.Size && newerMtime.WriteTicks != stamp.WriteTicks
       && !warmRecord.IsWarmFor("20261204_4", newerMtime),
    "playing another round (same index size, newer write time) invalidates the warm mark");
PortFile(indexDir, "known-pipelines.bin", 2048, since.AddMinutes(3));
var grownIndex = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(grownIndex.Size == 2048 && !warmRecord.IsWarmFor("20261204_4", grownIndex),
    "a grown pipeline index invalidates the warm mark");
PortFile(indexDir, "known-pipelines.bin", 0, since);
Check(LauncherPipelineWarmup.IndexStamp.Read(indexDir) == LauncherPipelineWarmup.IndexStamp.Missing,
    "a zero-byte index is treated as missing: the port cannot read any pipeline from it");
File.Delete(indexFile);
Check(!LauncherPipelineWarmup.IndexStamp.Read(indexDir).Exists, "a removed index reports as missing");

// 旧格式（没有指纹）还要读得出来，但不能再当「已经预热过」——那个 warm 标就是坏判据打的。
Check(LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|0|2026-12-04T10:01:47.8024695Z|warm", out var legacyWarm)
       && legacyWarm.Warmed && legacyWarm.Attempts == 0
       && legacyWarm.Index == LauncherPipelineWarmup.IndexStamp.Unknown
       && !legacyWarm.IsWarmFor("20261204_4", grownIndex),
    "a legacy record without a fingerprint parses but no longer counts as warm");
Check(LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|2|2026-12-04T10:01:47Z", out var legacyAttempts)
       && !legacyAttempts.Warmed && legacyAttempts.Attempts == 2,
    "a legacy record without the warm flag still reports its attempt count");
Check(!LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|nope|x|warm", out _)
       && !LauncherPipelineWarmup.WarmRecord.TryParse("", out _)
       && !LauncherPipelineWarmup.WarmRecord.TryParse("||||", out _),
    "malformed warm records are dropped instead of disabling pipeline warm for good");

try
{
    Directory.Delete(warmRoot, true);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    // 临时目录删不掉不影响结论。
}

// ---- 参数透传、自定义仓库透传、硬件仅提示、崩溃诊断脱敏回归检查 ----
{
    var passThroughContractVersion = new RepositoryVersion
    {
        Name = "20261205_1",
        Settings =
        [
            new RepositorySetting
            {
                Key = "resolution",
                Type = "select",
                DefaultValue = "1440",
                Options = ["1440", "1080to1440", "4k"],
                Apply = new RepositorySettingApply { Kind = "argument", Name = "--res" },
            },
            new RepositorySetting
            {
                Key = "dlss",
                Type = "select",
                DefaultValue = "quality",
                Options = ["off", "quality", "balanced", "performance"],
                Apply = new RepositorySettingApply { Kind = "argument", Name = "--dlss" },
            },
            new RepositorySetting
            {
                Key = "fgType",
                Type = "select",
                DefaultValue = "auto",
                Options = ["auto", "dlss", "fsr", "fsr4"],
                Apply = new RepositorySettingApply { Kind = "argument", Name = "--fg-type" },
            },
            new RepositorySetting
            {
                Key = "fps",
                Type = "integer",
                DefaultValue = "1000",
                Min = 1,
                Max = 1000,
                Apply = new RepositorySettingApply { Kind = "argument", Name = "--fps" },
            },
            new RepositorySetting
            {
                Key = "seriesS",
                Type = "boolean",
                DefaultValue = "false",
                Apply = new RepositorySettingApply { Kind = "argument", Value = "--series-s" },
            },
        ],
        Launch = new RepositoryLaunchSpec
        {
            Executable = "darner.exe",
            WorkingDirectory = "{installDir}",
            Arguments = ["play", "{gameExe}"],
            Environment = new Dictionary<string, string> { ["DARNER_HOME"] = "{dataDir}" },
        },
        ShaderCache = new RepositoryShaderCache
        {
            Supported = true,
            EnvironmentVariable = "DARNER_CACHE_DIR",
            DefaultPath = "{cacheDir}",
        },
    };

    var globalParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["res"] = "4k",
        ["dlss"] = "balanced",
        ["fgType"] = "fsr4",
        ["framegen"] = "3",
        ["fps"] = "120",
        ["seriesS"] = "true",
    };
    var overrides = LauncherVersionContract.BuildLaunchOverrides(
        passThroughContractVersion, new Dictionary<string, string>(), globalParams);
    var context = new VersionContractContext
    {
        InstallDir = @"D:\Ports\Darner",
        GameDir = @"D:\Games\GTA6",
        GameExe = @"D:\Games\GTA6\game_scarlett_master.exe",
        CacheDir = @"D:\Cache\Darner",
        DataDir = @"D:\Data\LauncherVI",
        UserCacheDir = @"D:\Data\LauncherVI\cache",
        RepoSlug = "TrustNo1-Darner",
        Overrides = overrides,
    };
    var plan = LauncherVersionContract.BuildLaunchPlan(
        passThroughContractVersion,
        context,
        out string planErr,
        new LauncherVersionContract.ContractLaunchExtras
        {
            Framegen = 3,
            SupportsSet = true,
            Sets = [new KeyValuePair<string, string>("CUSTOM_VAR", "42")],
            Args = ["--extra-dir={gameDir}", "--custom-flag"],
        });
    Check(plan is not null && planErr.Length == 0, "contract launch plan builds with full params");
    if (plan is not null)
    {
        Check(plan.Args.SequenceEqual([
            "play", @"D:\Games\GTA6\game_scarlett_master.exe",
            "--res", "4k",
            "--dlss", "balanced",
            "--fg-type", "fsr4",
            "--fps", "120",
            "--series-s",
            "--framegen", "3",
            "--set", "CUSTOM_VAR=42",
            @"--extra-dir=D:\Games\GTA6",
            "--custom-flag",
        ]), "contract launch plan preserves all CLI switches, --framegen, --set, and expanded ExtraArgs");
    }

    var envFallbackPlan = LauncherVersionContract.BuildLaunchPlan(
        passThroughContractVersion,
        context,
        out _,
        new LauncherVersionContract.ContractLaunchExtras
        {
            Framegen = 0,
            SupportsSet = false,
            Sets = [new KeyValuePair<string, string>("CUSTOM_ENV_KEY", "abc")],
        });
    Check(envFallbackPlan is not null
        && envFallbackPlan.Env.TryGetValue("CUSTOM_ENV_KEY", out string? envSetVal)
        && envSetVal == "abc",
        "SupportsSet=false falls back to environment variable pass-through for --set pairs");

    // 自定义本地仓库透传：默认不附加；开启后透传且手写开关优先
    var (plainLocalArgs, plainLocalEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
        @"D:\Local\darner.exe",
        ["play", "{gameExe}"],
        @"D:\Games\GTA6",
        @"D:\Games\GTA6\game.exe",
        new Dictionary<string, string> { ["MANUAL"] = "1" },
        passThrough: null);
    Check(plainLocalArgs.SequenceEqual(["play", @"D:\Games\GTA6\game.exe"])
        && plainLocalEnv["MANUAL"] == "1",
        "local repo without passThrough preserves only manual arguments and env");

    var localPass = new LauncherLocalRepository.LocalLaunchPassThrough
    {
        Res = "1080to1440",
        Dlss = "quality",
        FgType = "dlss",
        Framegen = 2,
        Fps = 144,
        RayTracing = "high",
        TextureQuality = "ultra",
        VSync = "off",
        SeriesS = true,
        ExtraSets = [new KeyValuePair<string, string>("LOCAL_SET", "9")],
        ExtraArgs = ["--local-extra={gameDir}"],
    };
    var (cliPassArgs, _) = LauncherLocalRepository.BuildEffectiveLaunch(
        @"D:\Local\darner.exe",
        ["play", "{gameExe}", "--res", "4k"],
        @"D:\Games\GTA6",
        @"D:\Games\GTA6\game.exe",
        null,
        localPass);
    Check(cliPassArgs.SequenceEqual([
        "play", @"D:\Games\GTA6\game.exe", "--res", "4k",
        "--dlss", "quality", "--fg-type", "dlss", "--framegen", "2",
        "--fps", "144", "--series-s", "--set", "LOCAL_SET=9", @"--local-extra=D:\Games\GTA6",
    ]), "local repo passThrough appends switches without overriding manual --res 4k");

    var (leoArgs, leoEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
        @"D:\Local\leonida.exe",
        ["run", "{gameExe}", "--execute"],
        @"D:\Games\GTA6",
        @"D:\Games\GTA6\game.exe",
        new Dictionary<string, string> { ["LEONIDA_FPS_CAP"] = "60" },
        localPass);
    Check(leoArgs.Contains("--console") && leoArgs.Contains("series-s")
        && leoEnv["LEONIDA_OUTPUT"] == "2560x1440"
        && leoEnv["LEONIDA_UPSCALE"] == "dlss"
        && leoEnv["LEONIDA_FRAME_GEN"] == "2"
        && leoEnv["LEONIDA_HW_RT"] == "1"
        && leoEnv["LEONIDA_TEARING"] == "1"
        && leoEnv["LEONIDA_FPS_CAP"] == "60",
        "local leonida.exe passThrough maps LEONIDA_* env without overwriting manual LEONIDA_FPS_CAP");

    // 硬件感知仅做提示，不拦截
    var passThroughAmdOnly = new[] { new GpuAdapter("AMD", "Radeon RX 7900 XTX", "RDNA 3", "Radeon RX 7900 XTX") };
    var passThroughNvidiaOnly = new[] { new GpuAdapter("Nvidia", "GeForce RTX 40", "Ada", "GeForce RTX 40") };
    Check(LauncherGpuInventory.DlssAdvisoryKey("quality", passThroughAmdOnly) == "launchParamsDlssNonNvidiaHint",
        "AMD GPU gets advisory hint key for DLSS");
    Check(LauncherGpuInventory.DlssAdvisoryKey("quality", []) is null,
        "unknown GPU list emits no false DLSS advisory");
    Check(LauncherGpuInventory.FgTypeAdvisoryKey("fsr4", passThroughNvidiaOnly) == "launchParamsFgFsr4Hint",
        "non-RDNA4 GPU gets advisory hint key for FSR 4");

    // 崩溃诊断脱敏：剥离个人路径和 token，保留参数透传证据
    string sanitized = LauncherDiagnostics.SanitizeText(
        @"Running C:\Users\Alice\AppData\Local\LauncherVI\ports\darner.exe --res 1440 Bearer secretToken123 D:\MyGames\GTA6\game.exe",
        gameDir: @"D:\MyGames\GTA6",
        localAppData: @"C:\Users\Alice\AppData\Local",
        userProfile: @"C:\Users\Alice",
        tempDir: @"C:\Users\Alice\AppData\Local\Temp",
        userName: "Alice");
    Check(!sanitized.Contains("Alice", StringComparison.OrdinalIgnoreCase)
        && !sanitized.Contains("secretToken123", StringComparison.Ordinal)
        && sanitized.Contains("<GAME_DIR>")
        && sanitized.Contains("<LOCALAPPDATA>")
        && sanitized.Contains("--res 1440"),
        "diagnostic sanitization removes user path and tokens while keeping launch flags");

    string crashReport = LauncherDiagnostics.BuildCrashReport(
        "0.2.1-alpha.2", "TrustNo1/Darner", "20261205_1", unchecked((int)0xC0000005),
        "Access Violation", @"D:\MyGames\GTA6\repo\darner.exe",
        ["play", "--res", "4k"],
        new Dictionary<string, string> { ["DARNER_HOME"] = @"C:\Users\Alice\AppData\Local\LauncherVI" },
        ["note"], "NVIDIA GeForce RTX 40 · Ada", ["line1 Bearer abc"], @"D:\MyGames\GTA6");
    Check(crashReport.Contains("0xC0000005") && crashReport.Contains("--res 4k") && !crashReport.Contains("abc"),
        "crash diagnostic report includes exit code & pass-through args while redacting secrets");
}

// 游戏归档预检：端口只在 game_scarlett_master.exe 旁边找 .rpf，
// 启动器把同一份清单提前判一遍，并把「整套归档在下一层 / 隔壁」这种解压形状说清楚。
string assetsParent = Path.Combine(Path.GetTempPath(), "launcher-game-assets-" + Guid.NewGuid().ToString("N"));
string assetsRoot = Path.Combine(assetsParent, "game");
Directory.CreateDirectory(assetsRoot);
string assetsExe = Path.Combine(assetsRoot, "game_scarlett_master.exe");
File.WriteAllBytes(assetsExe, [0]);

void MakeArchives(string dir, params string[] names)
{
    Directory.CreateDirectory(dir);
    foreach (string name in names)
        File.WriteAllBytes(Path.Combine(dir, name), [0]);
}

try
{
    // 只有主程序、归档和随附 DLL 都不在：目录本身就残缺，不能再当「可能是别的游戏」放行。
    // 放行的后果是 larp 绑定不到标题 DLL（日志「0 title, N missing」），在 System Init
    // 触发 0x80000003（issue #65 的 +0x2237178），用户只看到「运行时不支持」。
    var bare = LauncherGameAssets.Inspect(assetsExe);
    Check(!bare.Ok && bare.Missing.Count == LauncherGameAssets.Archives.Length && bare.ArchiveDir.Length == 0,
        "a Scarlett executable with no archives at all is flagged as incomplete");
    Check(LauncherGameAssets.Inspect(string.Empty).Ok,
        "an unset game executable never blocks the launch");

    // 别的游戏（文件名不是本作）一个归档都没有时仍然不判断，免得把自定义仓库拦下来。
    string foreignDir = Path.Combine(assetsParent, "foreign");
    Directory.CreateDirectory(foreignDir);
    string foreignExe = Path.Combine(foreignDir, "some_other_game.exe");
    File.WriteAllBytes(foreignExe, [0]);
    Check(LauncherGameAssets.Inspect(foreignExe).Ok,
        "a folder that is not the Scarlett title is still not judged without archives");

    // 主程序与本体分成两个包、解到并排的文件夹：完整的一套在隔壁，要报出那一层。
    string besideSet = Path.Combine(assetsParent, "GTA6.Xbox.v1.0.2.1");
    MakeArchives(besideSet, LauncherGameAssets.Archives);
    var besideCheck = LauncherGameAssets.Inspect(assetsExe);
    Check(!besideCheck.Ok && besideCheck.ArchiveDir == besideSet
          && besideCheck.Missing.Count == LauncherGameAssets.Archives.Length,
        "a complete archive set in a sibling folder is reported as the actual location");
    Directory.Delete(besideSet, true);

    MakeArchives(assetsRoot, LauncherGameAssets.Archives);
    Check(LauncherGameAssets.Inspect(assetsExe).Ok,
        "archives next to the game executable pass the preflight");

    // 半套包：缺的那几个要点名，但不给「别处」目录（那是残缺，不是选错层）。
    File.Delete(Path.Combine(assetsRoot, "textures.rpf"));
    var partial = LauncherGameAssets.Inspect(assetsExe);
    Check(!partial.Ok && partial.Missing.Count == 1 && partial.Missing[0] == "textures.rpf"
          && partial.ArchiveDir.Length == 0,
        "a package missing one archive reports exactly that archive");
    File.WriteAllBytes(Path.Combine(assetsRoot, "textures.rpf"), [0]);

    // 解压多套了一层：exe 在外层，整套归档在子目录 —— 用户报告里的实际形状。
    string nested = Path.Combine(assetsRoot, "GTA6.Xbox.v1.0.2.1");
    foreach (string name in LauncherGameAssets.Archives)
        File.Delete(Path.Combine(assetsRoot, name));
    MakeArchives(nested, LauncherGameAssets.Archives);
    var elsewhere = LauncherGameAssets.Inspect(assetsExe);
    Check(!elsewhere.Ok && elsewhere.ArchiveDir == nested && elsewhere.Missing.Count == LauncherGameAssets.Archives.Length,
        "archives one folder down are reported as the actual location");

    // 再深一层（解压软件常见的双套目录）也要找得到。
    string deeper = Path.Combine(nested, "package");
    foreach (string name in LauncherGameAssets.Archives)
        File.Delete(Path.Combine(nested, name));
    MakeArchives(deeper, LauncherGameAssets.Archives);
    Check(LauncherGameAssets.Inspect(assetsExe).ArchiveDir == deeper,
        "archives two folders down are still located");
}
finally
{
    try
    {
        Directory.Delete(assetsParent, true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        // 临时目录删不掉不影响结论。
    }
}
// 端口日志摘录：真机上「选完用户就 0xC0000005」其实就是 levels.rpf 的压缩块解不开，
// 端口写在日志里的话要能原样翻到退出对话框上，而不是只剩一个通用错误码。
const string damagedPortLog =
    "2026-12-05T21:03:35.785884Z  WARN darner_hle::modules::dstorage: dstorage: request failed: zlib options=0x1 offset=18304720912 source_size=22018 destination_size=65536 path=\"G:\\\\levels.rpf\" hr=0x8007000d\n" +
    "2026-12-05T21:03:35.785896Z ERROR darner_hle::modules::dstorage: a game file looks damaged: a compressed part of it does not unpack (the same place fails every run). Check or replace your copy of this file; the game can crash or freeze after this file=\"G:\\\\levels.rpf\" offset=18304720912\n" +
    "2026-12-05T21:03:35.786419Z  WARN darner_hle::modules::dstorage: dstorage: request failed: zlib options=0x1 offset=18304742944 source_size=14144 destination_size=37648 path=\"G:\\\\levels.rpf\" hr=0x8007000d\n" +
    "Darner: first-chance exception 0xc0000005 at darner-image-b99f876b74d4a77f.dll+0x7b619c (read 0x0: nothing mapped there)\n";
string damagedReport = LauncherPortLog.Describe(damagedPortLog);
Check(damagedReport.Contains("游戏文件有损坏：levels.rpf", StringComparison.Ordinal),
    "port log damage names the archive without the virtual drive");
Check(damagedReport.Contains("18,304,720,912", StringComparison.Ordinal),
    "port log damage keeps the offset the port complained about");
Check(damagedReport.Contains("2 个压缩块解不开", StringComparison.Ordinal),
    "port log damage counts every failed read of that file");
Check(damagedReport.Contains("崩溃点：darner-image-b99f876b74d4a77f.dll+0x7b619c", StringComparison.Ordinal),
    "port log keeps the crash site when the log has one");
Check(!LauncherPortLog.Describe("2026-12-05T21:03:35Z  INFO darner: frame presented 121 frames").Contains("损坏", StringComparison.Ordinal),
    "a healthy port log yields no damage line");
Check(LauncherPortLog.Describe("Darner: first-chance exception 0xc0000005 at darner-image-abc.dll+0x10 (read 0x0)").StartsWith("崩溃点：darner-image-abc.dll+0x10", StringComparison.Ordinal),
    "a log with only a crash site does not invent a damaged file");
Check(LauncherPortLog.Describe(string.Empty).Length == 0,
    "an empty port log yields an empty report");

// 标题自带的转储：Breakpad 的 .dmp 落在端口的 data\<titleId>\temp 里，退出后要抄进
// logs\crashes\，否则那份唯一能说明「标题自己死在哪」的文件会随临时目录一起消失。
string dumpRoot = Path.Combine(Path.GetTempPath(), "vi-title-dumps-" + Guid.NewGuid().ToString("N"));
string dumpTemp = Path.Combine(dumpRoot, "data", "7952987A", "temp");
string dumpLogs = Path.Combine(dumpRoot, "logs");
Directory.CreateDirectory(dumpTemp);
File.WriteAllBytes(Path.Combine(dumpTemp, "01041624.dmp"), new byte[4096]);
File.WriteAllText(Path.Combine(dumpTemp, "darner-20261206.crash.log"), "crashcontext");
string staleDump = Path.Combine(dumpTemp, "stale.dmp");
File.WriteAllBytes(staleDump, new byte[16]);
File.SetLastWriteTimeUtc(staleDump, DateTime.UtcNow.AddHours(-2));

var dumps = LauncherTitleDumps.Collect(DateTime.UtcNow.AddMinutes(-5), dumpRoot, dumpLogs);
Check(dumps is { Count: 2 },
    "title dumps collect the minidump and the crash context of this run");
Check(dumps is { } kept && Directory.Exists(kept.Folder) && Directory.GetFiles(kept.Folder).Length == 2,
    "title dumps land in logs\\crashes\\<time>");
Check(dumps is { } prefix && Directory.GetFiles(prefix.Folder).All(p => Path.GetFileName(p).StartsWith("7952987A-", StringComparison.Ordinal)),
    "title dumps keep the title id so two crashes do not overwrite each other");
Check(dumps is { } skipped && Directory.GetFiles(skipped.Folder).All(p => !p.EndsWith("stale.dmp", StringComparison.Ordinal)),
    "a dump older than the run is left behind");
Check(dumps is { } report && report.Report.Contains("2 个文件", StringComparison.Ordinal),
    "the exit dialog line counts the collected dumps");
Check(LauncherTitleDumps.Collect(DateTime.UtcNow.AddMinutes(5), dumpRoot, dumpLogs) is null,
    "a run that wrote no dump adds nothing to the exit dialog");
string directTemp = Path.Combine(dumpRoot, "0123ABCD", "temp");
Directory.CreateDirectory(directTemp);
File.WriteAllText(Path.Combine(directTemp, "current.dmp"), "direct dump");
File.WriteAllText(Path.Combine(directTemp, "current.crash.log"), "synthetic crash context");
File.WriteAllText(Path.Combine(directTemp, "notes.txt"), "not a crash artifact");
string directStale = Path.Combine(directTemp, "old.dmp");
File.WriteAllText(directStale, "old dump");
File.SetLastWriteTimeUtc(directStale, DateTime.UtcNow.AddHours(-2));
string unrelatedTemp = Path.Combine(dumpRoot, "unrelated", "temp");
Directory.CreateDirectory(unrelatedTemp);
File.WriteAllText(Path.Combine(unrelatedTemp, "ignore.dmp"), "unrelated");
string directOnlyRoot = Path.Combine(dumpRoot, "direct-only");
string directOnlyTemp = Path.Combine(directOnlyRoot, "0123ABCD", "temp");
Directory.CreateDirectory(directOnlyTemp);
File.WriteAllText(Path.Combine(directOnlyTemp, "only.dmp"), "only direct layout exists");
Check(LauncherTitleDumps.Find(DateTime.UtcNow.AddMinutes(-5), directOnlyRoot).Count == 1,
    "larp dumps are found even when the legacy data directory does not exist");
var mixedFiles = LauncherTitleDumps.Find(DateTime.UtcNow.AddMinutes(-5), dumpRoot);
Check(mixedFiles.Count == 4 && mixedFiles.Count(file => file.DirectoryName == directTemp) == 2,
    "both layouts are scanned, excluding stale dumps, unrelated directories and non-crash files");
string collisionTemp = Path.Combine(dumpRoot, "data", "0123ABCD", "temp");
Directory.CreateDirectory(collisionTemp);
File.WriteAllText(Path.Combine(collisionTemp, "current.dmp"), "legacy dump");
var mixedDumps = LauncherTitleDumps.Collect(DateTime.UtcNow.AddMinutes(-5), dumpRoot,
    Path.Combine(dumpRoot, "mixed-logs"));
Check(mixedDumps is { Count: 5 } mixed && Directory.GetFiles(mixed.Folder).Length == 5
    && Directory.GetFiles(mixed.Folder).Select(File.ReadAllText).Contains("direct dump")
    && Directory.GetFiles(mixed.Folder).Select(File.ReadAllText).Contains("legacy dump"),
    "collecting both layouts preserves same-named dumps from the same title");
try
{
    Directory.Delete(dumpRoot, recursive: true);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    // 临时目录删不掉不影响结论。
}

string recoveryRoot = Path.Combine(Path.GetTempPath(), $"launcher-recovery-{Guid.NewGuid():N}");
Directory.CreateDirectory(recoveryRoot);
try
{
    string gameDir = Path.Combine(recoveryRoot, "unpacked", "game");
    Directory.CreateDirectory(gameDir);
    string titleExe = Path.Combine(gameDir, LauncherGameAssets.ScarlettExecutable);
    File.WriteAllText(titleExe, string.Empty);
    MakeArchives(gameDir, LauncherGameAssets.Archives);
    Check(LauncherGameAssets.FindNestedGameDirectory(recoveryRoot) == gameDir,
        "a unique complete nested game is repaired without moving its files");
    Check(LauncherGameAssets.FindNestedGameDirectory(gameDir).Length == 0,
        "an already complete game directory is kept");
    string otherGameDir = Path.Combine(recoveryRoot, "other");
    Directory.CreateDirectory(otherGameDir);
    MakeArchives(otherGameDir, LauncherGameAssets.Archives);
    Check(LauncherGameAssets.FindNestedGameDirectory(recoveryRoot) == gameDir,
        "an archive-only directory is not selected as the game executable's location");
    File.WriteAllText(Path.Combine(otherGameDir, LauncherGameAssets.ScarlettExecutable), string.Empty);
    Check(LauncherGameAssets.FindNestedGameDirectory(recoveryRoot).Length == 0,
        "two complete game copies require an explicit choice");

    string bin = Path.Combine(recoveryRoot, "Larp", "bin");
    Directory.CreateDirectory(Path.Combine(bin, "shader-replace"));
    Directory.CreateDirectory(Path.Combine(bin, "dlss"));
    Directory.CreateDirectory(Path.Combine(bin, "fsr"));
    Directory.CreateDirectory(Path.Combine(bin, "streamline"));
    File.WriteAllText(Path.Combine(bin, "dlss", "nvngx_dlss.dll"), string.Empty);
    File.WriteAllText(Path.Combine(bin, "fsr", "amd_fidelityfx_loader_dx12.dll"), string.Empty);
    File.WriteAllText(Path.Combine(bin, "fsr", "amd_fidelityfx_upscaler_dx12.dll"), string.Empty);
    File.WriteAllText(Path.Combine(bin, "streamline", "sl.interposer.dll"), string.Empty);
    var larp = new LaunchPlan { Exe = Path.Combine(bin, "larp.exe"), Workdir = bin };
    var recoveryNvidia = LauncherGpuInventory.Classify("NVIDIA GeForce RTX 3070 Laptop GPU") with { DedicatedMemoryMiB = 8192 };
    var recoveryAmd = LauncherGpuInventory.Classify("AMD Radeon RX 6650 XT") with { DedicatedMemoryMiB = 8192 };
    var integrated = LauncherGpuInventory.Classify("AMD Radeon Graphics") with { DedicatedMemoryMiB = 512 };
    var intel = LauncherGpuInventory.Classify("Intel Arc A770") with { DedicatedMemoryMiB = 16384 };
    Check(LauncherLarpLaunch.SelectGpu([integrated, recoveryNvidia]) == recoveryNvidia
        && LauncherLarpLaunch.SelectGpu([recoveryAmd, recoveryNvidia]) is null,
        "hybrid laptop is recognized without guessing between two discrete GPUs");
    Check(LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia) == 1024
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 12288 }) == 2048
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryAmd) == 0 && LauncherLarpLaunch.ShaderHeapMiB(intel) == 0,
        "NVIDIA shader heap policy is keyed to dedicated memory and vendor");
    Check(LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 8151 }) == 1024
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 12247 }) == 2048,
        "slightly underreported 8 and 12 GiB NVIDIA cards still receive shader heap preflight");
    Check(LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 7680 }) == 1024
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 7679 }) == 0
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 11776 }) == 2048
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 11775 }) == 1024,
        "shader heap tolerance has bounded inclusive thresholds");
    Check(LauncherLarpLaunch.ShaderHeapMiB(null) == 0
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 0 }) == 0
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 6144 }) == 0
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryNvidia with { DedicatedMemoryMiB = 10240 }) == 1024
        && LauncherLarpLaunch.ShaderHeapMiB(recoveryAmd with { DedicatedMemoryMiB = 8151 }) == 0,
        "tolerance preserves unknown, smaller-card and non-NVIDIA policies");

    var prepared = LauncherLarpLaunch.Prepare(larp, recoveryNvidia, titleExe, recoveryRoot);
    Check(prepared.Args.SequenceEqual(["run", titleExe, "--execute"])
        && !prepared.Env.ContainsKey("LARP_UPSCALER")
        && prepared.Env.GetValueOrDefault("LARP_DLSS_PATH") == Path.Combine(bin, "dlss")
        && prepared.Env.GetValueOrDefault("LARP_FSR_PATH") == Path.Combine(bin, "fsr")
        && prepared.Env.GetValueOrDefault("LARP_STREAMLINE_DIR") == Path.Combine(bin, "streamline"),
        "unconfigured RTX larp exposes bundled DLSS/FSR/Streamline paths without locking upscaler or console mode");
    Check(!LauncherLarpLaunch.Prepare(larp, recoveryAmd, titleExe, recoveryRoot).Env.ContainsKey("LARP_UPSCALER")
        && LauncherLarpLaunch.Prepare(larp, recoveryAmd, titleExe, recoveryRoot).Env.GetValueOrDefault("LARP_FSR_PATH") == Path.Combine(bin, "fsr"),
        "the AMD path exposes bundled FSR path without locking LARP_UPSCALER");
    Check(!LauncherLarpLaunch.Prepare(larp, intel, titleExe, recoveryRoot).Env.ContainsKey("LARP_UPSCALER"),
        "the Intel path leaves the port's upscaler selection in charge");
    var explicitPlan = new LaunchPlan
    {
        Exe = larp.Exe, Workdir = bin, Args = ["run", titleExe, "--console=series-x", "--stream-budget=1500"],
        Env = new() { ["LARP_UPSCALER"] = "off", ["LARP_UPSCALER_SCALE"] = "quality", ["LARP_FRAME_GENERATION"] = "mvfg" },
    };
    var explicitPrepared = LauncherLarpLaunch.Prepare(explicitPlan, recoveryNvidia, titleExe, recoveryRoot);
    Check(explicitPrepared.Args.SequenceEqual(explicitPlan.Args)
        && explicitPrepared.Env["LARP_UPSCALER"] == "off" && explicitPrepared.Env["LARP_UPSCALER_SCALE"] == "0.667",
        "explicit launch flags are respected and named scale values are normalized");
    File.Delete(Path.Combine(bin, "dlss", "nvngx_dlss.dll"));
    Check(!LauncherLarpLaunch.Prepare(larp, recoveryNvidia, titleExe, recoveryRoot).Env.ContainsKey("LARP_DLSS_PATH"),
        "absent DLSS dll does not set LARP_DLSS_PATH");
    File.Delete(Path.Combine(bin, "streamline", "sl.interposer.dll"));
    Check(!LauncherLarpLaunch.Prepare(larp, recoveryNvidia, titleExe, recoveryRoot).Env.ContainsKey("LARP_STREAMLINE_DIR"),
        "absent Streamline interposer does not set LARP_STREAMLINE_DIR");
    string vodkaRuntimeDir = Path.Combine(recoveryRoot, "VodkaRuntime");
    Directory.CreateDirectory(Path.Combine(vodkaRuntimeDir, "streamline"));
    Directory.CreateDirectory(Path.Combine(vodkaRuntimeDir, "shader-replace"));
    File.WriteAllText(Path.Combine(vodkaRuntimeDir, "streamline", "sl.interposer.dll"), string.Empty);
    string vodkaExe = Path.Combine(vodkaRuntimeDir, "vodka.exe");
    var vodkaLarp = new LaunchPlan { Exe = vodkaExe, Workdir = vodkaRuntimeDir, Args = ["run", titleExe] };
    string vodkaContinuedExe = Path.Combine(vodkaRuntimeDir, "vodka-continued.exe");
    string tequilaExe = Path.Combine(vodkaRuntimeDir, "tequila.exe");
    Check(LauncherLarpLaunch.IsVodkaPackage(vodkaExe)
          && LauncherLarpLaunch.IsVodkaPackage(vodkaContinuedExe)
          && LauncherLarpLaunch.IsVodkaPackage(tequilaExe)
          && LauncherLarpLaunch.Prepare(vodkaLarp, recoveryNvidia, titleExe, recoveryRoot)
              .Env.GetValueOrDefault("LARP_STREAMLINE_DIR") == Path.Combine(vodkaRuntimeDir, "streamline"),
        "VODKA launch receives Streamline path beside vodka.exe, vodka-continued.exe, and tequila.exe");
    string? previousStreamlineDir = Environment.GetEnvironmentVariable("LARP_STREAMLINE_DIR");
    try
    {
        Environment.SetEnvironmentVariable("LARP_STREAMLINE_DIR", @"D:\Old\Streamline");
        Check(LauncherLarpLaunch.Prepare(vodkaLarp, recoveryNvidia, titleExe, recoveryRoot)
                  .Env.GetValueOrDefault("LARP_STREAMLINE_DIR") == Path.Combine(vodkaRuntimeDir, "streamline"),
            "VODKA local Streamline path overrides a stale inherited environment value");
        var vodkaPrecompile = LauncherLarpLaunch.PreparePrecompile(new PrecompilePlan
        {
            Exe = vodkaExe, Workdir = vodkaRuntimeDir, CacheDir = recoveryRoot, Args = ["preload", titleExe],
        }, recoveryNvidia, titleExe, recoveryRoot, jobs: 2);
        Check(vodkaPrecompile.Env.GetValueOrDefault("LARP_STREAMLINE_DIR") == Path.Combine(vodkaRuntimeDir, "streamline"),
            "VODKA precompile also receives its bundled Streamline directory");
        const string explicitStreamlineDir = @"E:\Chosen\Streamline";
        var explicitVodka = new LaunchPlan
        {
            Exe = vodkaExe, Workdir = vodkaRuntimeDir, Args = ["run", titleExe],
            Env = new() { ["LARP_STREAMLINE_DIR"] = explicitStreamlineDir },
        };
        Check(LauncherLarpLaunch.Prepare(explicitVodka, recoveryNvidia, titleExe, recoveryRoot)
                  .Env.GetValueOrDefault("LARP_STREAMLINE_DIR") == explicitStreamlineDir,
            "VODKA preserves a launch-specific Streamline path");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LARP_STREAMLINE_DIR", previousStreamlineDir);
    }
    var output = new LauncherLarpLaunch.Output();
    output.Observe("[advisor] default shader heap can cause Device Removed (0x887A0005)");
    Check(output.Failures == LauncherLarpLaunch.Failure.None, "an advisory alone is not evidence of an actual crash");
    output.Observe("larp: host GPU failure: host GPU device removed (0x887A0005)");
    Check(output.Failures == LauncherLarpLaunch.Failure.DeviceLost,
        "generic DXGI device removal is separated from an allocation failure");
    var recovery = LauncherLarpLaunch.RecoveryPlan(explicitPrepared, recoveryNvidia, 1, output.Failures, false);
    Check(recovery is not null && recovery.Args.Contains("--stream-budget=1500")
        && recovery.Env["LARP_FRAME_GENERATION"] == "off" && recovery.Env["LARP_D3D12_DRED"] == "1"
        && explicitPrepared.Env["LARP_FRAME_GENERATION"] == "mvfg", "recovery is transient and never increases a smaller budget");
    Check(LauncherLarpLaunch.RecoveryPlan(prepared, recoveryNvidia, unchecked((int)0x887A0005),
        LauncherLarpLaunch.Failure.None, false)?.Args.Last() == "2000", "a DXGI exit code triggers one lower-budget restart");
    Check(LauncherLarpLaunch.RecoveryPlan(prepared, recoveryNvidia, 0, output.Failures, false) is null
        && LauncherLarpLaunch.RecoveryPlan(prepared, recoveryNvidia, 1, output.Failures, true) is null,
        "a clean exit and a failed retry never restart again");
    output.Observe("this port requires enhanced barriers; the GPU driver does not support them");
    Check(LauncherLarpLaunch.RecoveryPlan(prepared, recoveryNvidia, 1, output.Failures, false) is null,
        "unsupported driver capabilities do not cause repeated launches");
    Check(LauncherLarpLaunch.Classify("E_OUTOFMEMORY (0x8007000E)") == LauncherLarpLaunch.Failure.OutOfMemory,
        "explicit out-of-memory evidence is detected");

    // Windows 提交内存（RAM + 页面文件）耗尽：退出码常是 0xC0000409（abort）或 0xC0000005，
    // 但根因既不是显存也不是安全 Cookie；识别出来后不能再拿「降低 stream-budget」重试。
    Check(LauncherLarpLaunch.Classify(
              "ERROR larp_gpu::pager: streamed memory: the host refused to commit pages of the arena; "
              + "the hand-out is refused at=0x137c680000 len=0x10000 error=\"页面文件太小，无法完成操作。 (os error 1455)\"")
          == LauncherLarpLaunch.Failure.CommitExhausted,
        "a commit-limit failure is classified as system memory exhaustion");
    Check(LauncherLarpLaunch.Classify(
              "WARN larp_gpu::pipeline::make: pipelines: Windows commit headroom fell below 4 GiB; "
              + "pausing drawn-pipeline and quad mask variant retention to avoid OOM used_mib=25562 limit_mib=27668")
          == LauncherLarpLaunch.Failure.CommitExhausted,
        "falling commit headroom is classified as system memory exhaustion");
    Check(LauncherLarpLaunch.Classify(
              "WARN larp_hle::modules::dstorage: dstorage: request failed: reading the source ... hr=0x800705aa")
          == LauncherLarpLaunch.Failure.CommitExhausted,
        "ERROR_NO_SYSTEM_RESOURCES from the port is classified as system memory exhaustion");
    Check(LauncherLarpLaunch.Classify(
              "WARN larp_gpu::host: host buffers: no upload buffer error=内存资源不足，无法完成此操作。 (0x8007000E) size=33554432")
          == LauncherLarpLaunch.Failure.OutOfMemory,
        "a plain E_OUTOFMEMORY stays an allocation failure, not a commit failure");
    Check(LauncherLarpLaunch.RecoveryPlan(prepared, recoveryNvidia, unchecked((int)0xC0000409),
              LauncherLarpLaunch.Failure.CommitExhausted, false) is null,
        "a system memory exhaustion crash does not restart with a lower stream budget");

    // ---- AMD RDNA 4（RX 9000 系）崩溃诊断、管线哈希提取、0x887A0020 识别与 LARP_UPSCALER=off 规避 ----
    var rdna4Gpu = LauncherGpuInventory.Classify("AMD Radeon RX 9070 XT") with
    {
        DedicatedMemoryMiB = 16384,
        DriverVersion = "32.0.32029.2010",
    };
    Check(rdna4Gpu.Architecture == "RDNA 4"
          && LauncherGpuInventory.DescribeDetailed([rdna4Gpu]) == "Radeon RX 9070 XT · RDNA 4 (32.0.32029.2010)",
        "RDNA 4 GPU classification and detailed diagnostic summary include driver version");

    var rdna4Out = new LauncherLarpLaunch.Output();
    rdna4Out.Observe("compiling pipeline [vertex 58d926085fca4999, pixel edc1cad8ffb79bc9]");
    rdna4Out.Observe("DXGI_ERROR_DEVICE_REMOVED 0x887A0005 reason=0x887A0020");
    Check(rdna4Out.Failures.HasFlag(LauncherLarpLaunch.Failure.DriverInternalError)
          && rdna4Out.Failures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost)
          && rdna4Out.LastPipelineHash == "[vertex 58d926085fca4999, pixel edc1cad8ffb79bc9]",
        "larp output captures 0x887A0020 DriverInternalError and crashing pipeline hash");
    Check(LauncherLarpLaunch.RecoveryPlan(prepared, rdna4Gpu, unchecked((int)0x887A0005),
              rdna4Out.Failures, false) is null,
        "driver internal error (0x887A0020) does not trigger futile lower-budget auto-retry");

    Check(LauncherLarpLaunch.DiagnoseRdna4Crash(
              "skuza-oss/vodka", @"D:\repo\vodka.exe", unchecked((int)0x80000003),
              LauncherLarpLaunch.Failure.None, "crashes.log: 0x80000003 at larp-image.dll+0x19f4f58",
              new Dictionary<string, string>(), startupExit: true, adapters: [rdna4Gpu])
          == LauncherLarpLaunch.Rdna4CrashKind.UpscalerInitBreakpoint,
        "VODKA 0x80000003 on RDNA 4 without LARP_UPSCALER=off is diagnosed as UpscalerInitBreakpoint");
    Check(LauncherLarpLaunch.DiagnoseRdna4Crash(
              "skuza-oss/vodka", @"D:\repo\vodka.exe", unchecked((int)0x80000003),
              LauncherLarpLaunch.Failure.None, "crashes.log: 0x80000003",
              new Dictionary<string, string> { ["LARP_UPSCALER"] = "off" }, startupExit: true, adapters: [rdna4Gpu])
          == LauncherLarpLaunch.Rdna4CrashKind.None,
        "VODKA 0x80000003 with LARP_UPSCALER=off already set does not suggest the same workaround again");
    Check(LauncherLarpLaunch.DiagnoseRdna4Crash(
              "Androtim/MiniXS", @"D:\repo\minixs.exe", unchecked((int)0x887A0005),
              rdna4Out.Failures, "DXGI_ERROR_DEVICE_REMOVED 0x887A0005 (0x887A0020)",
              new Dictionary<string, string>(), startupExit: false, adapters: [rdna4Gpu])
          == LauncherLarpLaunch.Rdna4CrashKind.MiniXsDriverInternalError,
        "MiniXS 0x887A0005/0x887A0020 on RDNA 4 is diagnosed as MiniXsDriverInternalError");
    Check(LauncherLarpLaunch.DiagnoseRdna4Crash(
              "skuza-oss/vodka", @"D:\repo\vodka.exe", unchecked((int)0x80000003),
              LauncherLarpLaunch.Failure.None, "0x80000003",
              new Dictionary<string, string>(), startupExit: true, adapters: [recoveryNvidia])
          == LauncherLarpLaunch.Rdna4CrashKind.None,
        "non-RDNA 4 GPUs never trigger RDNA 4 crash advisories");
    Check(LauncherLarpLaunch.DiagnoseRdna4Crash("skuza-oss/vodka", "vodka.exe",
              unchecked((int)0x80000003), LauncherLarpLaunch.Failure.None,
              "crashes.log: 0x80000003 at larp-image.dll+0x22106e0", null, startupExit: false, adapters: [rdna4Gpu])
          == LauncherLarpLaunch.Rdna4CrashKind.None,
        "A gameplay breakpoint must not suggest an upscaler initialization workaround");
    foreach (var failure in new[] { LauncherLarpLaunch.Failure.OutOfMemory, LauncherLarpLaunch.Failure.CommitExhausted,
                 LauncherLarpLaunch.Failure.DriverCapability, LauncherLarpLaunch.Failure.DeviceLost })
        Check(LauncherLarpLaunch.DiagnoseRdna4Crash("skuza-oss/vodka", "vodka.exe",
                  unchecked((int)0x80000003), failure, null, null, startupExit: true, adapters: [rdna4Gpu])
              == LauncherLarpLaunch.Rdna4CrashKind.None,
            $"Keep the specific {failure} diagnosis on early exit");
    Check(LauncherLarpLaunch.DiagnoseRdna4Crash("skuza-oss/vodka", "vodka.exe",
              unchecked((int)0x80000003), LauncherLarpLaunch.Failure.None, null, null, startupExit: true,
              adapters: [rdna4Gpu, recoveryNvidia with { DedicatedMemoryMiB = 8192 }])
          == LauncherLarpLaunch.Rdna4CrashKind.None,
        "Two possible discrete GPUs do not identify the active GPU as RDNA 4");

    var rdna4Profiles = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    var rdna4FallbackRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    Check(LauncherLarpLaunch.EnableUpscalerOffWorkaround(rdna4Profiles, rdna4FallbackRepos, "Androtim/MiniXS", profile: null)
          && rdna4FallbackRepos.Contains("Androtim/MiniXS"),
        "non-profile repo workaround persists in fallback repo set");
    var rdna4Applied = LauncherLarpLaunch.ApplyRdna4Workaround(larp, "Androtim/MiniXS", rdna4FallbackRepos);
    Check(rdna4Applied.Env.GetValueOrDefault("LARP_UPSCALER") == "off",
        "ApplyRdna4Workaround injects LARP_UPSCALER=off for recorded repos");

    // ---- larp 预编译计划、管线索引/产物判据与 drawn-pipelines.txt 非破坏性合并 ----
    Check(LauncherPipelineWarmup.IsLarpRepo("gamingwithhomie/larp")
        && LauncherPipelineWarmup.IsLarpRepo("larpcity/larp")
        && LauncherPipelineWarmup.IsLarpRepo("iceboerg00/larp-amd")
        && LauncherPipelineWarmup.IsLarpRepo("gimzzy/GimzzyLarp")
        && LauncherPipelineWarmup.IsLarpRepo("larpcity/larpcity-neo")
        && LauncherPipelineWarmup.IsLarpRepo("ByBogdy/victory-bogdy")
        && !LauncherPipelineWarmup.IsLarpRepo("TrustNo1/Darner"),
        "larp family repo detection covers larp forks, GimzzyLarp, larpcity-neo, and victory-bogdy");

    string larpWarmCache = Path.Combine(recoveryRoot, "larp-cache");
    Directory.CreateDirectory(larpWarmCache);
    var larpPrecompile = LauncherLarpLaunch.PreparePrecompile(new PrecompilePlan
    {
        Exe = larp.Exe,
        Workdir = larp.Workdir,
        CacheDir = larpWarmCache,
        Args = ["--lang", "zh-CN", "run", titleExe, "--execute"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LARP_UPSCALER_SCALE"] = "quality",
        },
    }, recoveryNvidia, titleExe, recoveryRoot, jobs: 6);
    Check(larpPrecompile.Env.GetValueOrDefault("LARP_PRELOAD") == "1"
        && !larpPrecompile.Env.ContainsKey("LARP_PIPELINE_CACHE_DIR")
        && larpPrecompile.Env.GetValueOrDefault("LARP_CACHE_DIR") == larpWarmCache
        && larpPrecompile.Env.GetValueOrDefault("LARP_PRELOAD_THREADS") == "6"
        && larpPrecompile.Env.GetValueOrDefault("LARP_UPSCALER_SCALE") == "0.667"
        && !larpPrecompile.Args.Contains("series-s"),
        "larp precompile sets LARP_PRELOAD=1, keeps native pipeline layout when unset, normalizes upscaler scale, and forwards jobs");

    string explicitPipelineDir = Path.Combine(larpWarmCache, "pipelines");
    var larpPrecompileExplicitPipe = LauncherLarpLaunch.PreparePrecompile(new PrecompilePlan
    {
        Exe = larp.Exe,
        Workdir = larp.Workdir,
        CacheDir = larpWarmCache,
        Args = ["--lang", "zh-CN", "run", titleExe, "--execute"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LARP_PIPELINE_CACHE_DIR"] = explicitPipelineDir,
        },
    }, recoveryNvidia, titleExe, recoveryRoot, jobs: 0);
    Check(larpPrecompileExplicitPipe.Env.GetValueOrDefault("LARP_PIPELINE_CACHE_DIR") == explicitPipelineDir,
        "larp precompile preserves explicit/inherited LARP_PIPELINE_CACHE_DIR instead of flattening it");

    Check(!LauncherPipelineWarmup.IndexStamp.Read(larpWarmCache, isLarp: true).Exists,
        "empty larp cache dir reports missing pipeline index");
    string drawnPath = Path.Combine(larpWarmCache, LauncherPipelineWarmup.LarpDrawnPipelinesFile);
    string seedPath = Path.Combine(recoveryRoot, "seed-drawn.txt");
    File.WriteAllText(drawnPath, "pipe-a\npipe-b\n");
    File.WriteAllText(seedPath, "pipe-b\npipe-c\npipe-d\n");
    var (existingLines, addedLines) = LauncherLarpLaunch.MergePipelineListFile(drawnPath, seedPath);
    Check(existingLines == 2 && addedLines == 2
        && File.ReadAllLines(drawnPath).SequenceEqual(["pipe-a", "pipe-b", "pipe-c", "pipe-d"]),
        "merging community drawn-pipelines.txt seed keeps local entries and appends deduplicated new lines");

    var larpIndexBefore = LauncherPipelineWarmup.IndexStamp.Read(larpWarmCache, isLarp: true);
    Check(larpIndexBefore.Exists && larpIndexBefore.Size > 0,
        "larp pipeline index reads drawn-pipelines.txt");
    Check(!LauncherPipelineWarmup.OutputLarp(larpWarmCache, null).Produced,
        "having only drawn-pipelines.txt does not count as larp warmup output");

    DateTime warmStart = DateTime.UtcNow.AddSeconds(-2);
    string blobsDir = Path.Combine(larpWarmCache, LauncherPipelineWarmup.LarpBlobsDir);
    Directory.CreateDirectory(blobsDir);
    File.WriteAllBytes(Path.Combine(blobsDir, "0001.blob"), [1, 2, 3, 4]);
    var blobOut = LauncherPipelineWarmup.OutputLarp(larpWarmCache, warmStart);
    Check(blobOut.Produced && blobOut.Evidence == LauncherPipelineWarmup.LarpBlobsDir,
        "fresh blobs/ output counts as larp warmup evidence (covers v1.2.3+)");

    File.WriteAllBytes(Path.Combine(larpWarmCache, LauncherPipelineWarmup.LarpWarmManifestFile), [9, 8, 7]);
    var manifestOut = LauncherPipelineWarmup.OutputLarp(larpWarmCache, warmStart);
    Check(manifestOut.Produced && manifestOut.Evidence == LauncherPipelineWarmup.LarpWarmManifestFile,
        "fresh warm-manifest-v1.bin counts as larp warmup evidence (v1.2.4+)");

    // 真实机布局：blobs-windows-v1-<hash>-plain\warm-manifest-v1.bin
    string scopedCache = Path.Combine(recoveryRoot, "larp-scoped-cache");
    string scopedBlobs = Path.Combine(scopedCache, "blobs-windows-v1-deadbeef-plain");
    Directory.CreateDirectory(scopedBlobs);
    File.WriteAllBytes(Path.Combine(scopedBlobs, LauncherPipelineWarmup.LarpWarmManifestFile), [1, 2, 3, 4]);
    var scopedOut = LauncherPipelineWarmup.OutputLarp(scopedCache, warmStart);
    Check(scopedOut.Produced && scopedOut.Evidence == LauncherPipelineWarmup.LarpWarmManifestFile,
        "warm-manifest-v1.bin inside blobs-windows-v1-* matches real larp cache layout");

    // 升级复用判定：仅有 drawn-pipelines.txt 不算已编译，有 blobs-* 或 shaders/ 才算可复用
    string seedOnlyCache = Path.Combine(recoveryRoot, "larp-seed-only");
    Directory.CreateDirectory(seedOnlyCache);
    File.WriteAllText(Path.Combine(seedOnlyCache, LauncherPipelineWarmup.LarpDrawnPipelinesFile), "pipe-a\n");
    Check(!LauncherPipelineWarmup.HasReusableCache(seedOnlyCache, isLarp: true),
        "drawn-pipelines.txt alone is not treated as reusable compiled shader cache");
    Check(LauncherPipelineWarmup.HasReusableCache(scopedCache, isLarp: true),
        "existing blobs-windows-v1-* cache is recognized as reusable across larp version upgrades");
    string darnerReusable = Path.Combine(recoveryRoot, "darner-reusable");
    Directory.CreateDirectory(Path.Combine(darnerReusable, "shaders"));
    Directory.CreateDirectory(Path.Combine(darnerReusable, "shaders", "empty"));
    File.WriteAllText(Path.Combine(darnerReusable, "shaders", "trace.log"), "log");
    File.WriteAllBytes(Path.Combine(darnerReusable, "shaders", "empty.dxil"), []);
    Directory.CreateDirectory(Path.Combine(darnerReusable, "pipelines", "blobs"));
    File.WriteAllText(Path.Combine(darnerReusable, "pipelines", "blobs", "readme.txt"), "notes");
    File.WriteAllBytes(Path.Combine(darnerReusable, "pipelines", "blobs", "empty.bin"), []);
    Check(!LauncherPipelineWarmup.HasReusableCache(darnerReusable, isLarp: true),
        "empty directories, zero-byte caches, logs and notes do not count as shader or pipeline outputs");
    File.WriteAllBytes(Path.Combine(darnerReusable, "shaders", "s1.dxil"), [1, 2]);
    Check(LauncherPipelineWarmup.HasReusableCache(darnerReusable, isLarp: false),
        "non-empty shaders/ folder is recognized as reusable local shader cache");

    // 中途取消/失败防护：存在未完成标记时，半成品缓存不可当成已就绪
    LauncherPipelineWarmup.MarkIncomplete(darnerReusable, shaders: true, pipelines: true);
    Check(!LauncherPipelineWarmup.HasReusableCache(darnerReusable, isLarp: false),
        "interrupted shader compile marker blocks treating partial shaders/ as reusable");
    Check(LauncherPipelineWarmup.HasPipelineIncompleteMarker(darnerReusable),
        "interrupted pipeline marker is persisted when precompile exits halfway");
    LauncherPipelineWarmup.ClearIncomplete(darnerReusable);
    Check(LauncherPipelineWarmup.HasReusableCache(darnerReusable, isLarp: false),
        "clearing incomplete markers restores reusable cache detection");

    // 仅管线预热中断（着色器此前已完成）：着色器仍可复用，但管线标记保留以续跑剩余管线
    LauncherPipelineWarmup.MarkIncomplete(darnerReusable, shaders: false, pipelines: true);
    Check(LauncherPipelineWarmup.HasReusableCache(darnerReusable, isLarp: false),
        "pipeline-only interruption does not invalidate already-completed shaders");
    Check(LauncherPipelineWarmup.HasPipelineIncompleteMarker(darnerReusable),
        "pipeline-only interruption keeps pipeline incomplete marker for resume");
    LauncherPipelineWarmup.ClearIncomplete(darnerReusable);
    Check(!LauncherPipelineWarmup.HasPipelineIncompleteMarker(darnerReusable),
        "ClearIncomplete removes pipeline incomplete marker after clean finish");

    // DelusionFix / VODKA / CNF-Larp / Larp-D / MiniXS / Larp-nerr 纳入 larp 家族识别
    Check(LauncherPipelineWarmup.IsLarpRepo("DelusionalWizard/DelusionFix")
        && LauncherPipelineWarmup.IsLarpRepo("skuza-oss/vodka")
        && LauncherPipelineWarmup.IsLarpRepo("recklessfish/CNF-Larp")
        && LauncherPipelineWarmup.IsLarpRepo("Decbuan/Larp-D")
        && LauncherPipelineWarmup.IsLarpRepo("Androtim/MiniXS")
        && LauncherPipelineWarmup.IsLarpRepo("kodachromez/nerr-kodachrome")
        && !LauncherPipelineWarmup.IsLarpRepo("ReTerryDavis/ReVIctory")
        && !LauncherPipelineWarmup.IsLarpRepo("ProjectLeonida/mandy"),
        "larp family repo detection covers DelusionFix, VODKA, CNF-Larp, Larp-D, MiniXS, and Larp-nerr without matching Darner/ReVIctory/mandy");

    string vodkaCache = Path.Combine(recoveryRoot, "vodka-cache");
    string vodkaPipelines = Path.Combine(vodkaCache, "pipelines");
    Directory.CreateDirectory(vodkaPipelines);
    File.WriteAllBytes(Path.Combine(vodkaPipelines, LauncherPipelineWarmup.LarpCreatedPipelinesFile), [1, 2, 3, 4, 5, 6, 7, 8]);
    var vodkaIndex = LauncherPipelineWarmup.IndexStamp.Read(vodkaCache, LauncherPipelineWarmup.IsLarpRepo("skuza-oss/vodka"));
    Check(vodkaIndex.Exists && vodkaIndex.Size == 8,
        "VODKA pipeline index reads <cacheDir>/pipelines/created-pipelines.bin instead of reporting missing known-pipelines.bin");

    // 需求 2 & 3：requireBeforeLaunch 解析与退出码人话翻译
    string reqJson = """
        {
          "repos": [
            {
              "repo": "Test/Port",
              "versions": [
                {
                  "name": "20261208_1",
                  "executable": { "assetId": "t1", "fileName": "port.exe", "entryPoint": "port.exe", "sizeBytes": 1024 },
                  "builds": [{ "id": "universal", "executable": { "assetId": "t1", "fileName": "port.exe", "entryPoint": "port.exe", "sizeBytes": 1024 } }],
                  "shaderCache": {
                    "supported": true,
                    "precompile": {
                      "arguments": ["precompile"],
                      "workingDirectory": "{installDir}",
                      "requireBeforeLaunch": true
                    }
                  }
                },
                {
                  "name": "20261208_2",
                  "executable": { "assetId": "t2", "fileName": "port.exe", "entryPoint": "port.exe", "sizeBytes": 1024 },
                  "builds": [{ "id": "universal", "executable": { "assetId": "t2", "fileName": "port.exe", "entryPoint": "port.exe", "sizeBytes": 1024 } }],
                  "shaderCache": {
                    "supported": true,
                    "precompile": {
                      "arguments": ["precompile"],
                      "workingDirectory": "{installDir}"
                    }
                  }
                }
              ]
            }
          ]
        }
        """;
    var reqCatalog = RepositoryCatalog.Parse(reqJson);
    var reqVersions = reqCatalog.Find("Test/Port")!.Versions;
    Check(reqVersions[0].ShaderCache.Precompile?.RequireBeforeLaunch == true,
        "requireBeforeLaunch=true is parsed from shaderCache.precompile");
    Check(reqVersions[1].ShaderCache.Precompile?.RequireBeforeLaunch == false,
        "requireBeforeLaunch defaults to false when omitted");

    // 随附标题 DLL + 孤立可执行文件目录判定（不误伤空测试夹具，同时抓出已带标题 DLL 但缺 .rpf 的目录）。
    string dllCheckDir = Path.Combine(recoveryRoot, "dll-partial");
    Directory.CreateDirectory(dllCheckDir);
    string dllExe = Path.Combine(dllCheckDir, LauncherGameAssets.ScarlettExecutable);
    File.WriteAllBytes(dllExe, [0]);
    File.WriteAllBytes(Path.Combine(dllCheckDir, "XboxBvhBuilder.dll"), [0]);
    var dllOnlyCheck = LauncherGameAssets.Inspect(dllExe);
    Check(!dllOnlyCheck.Ok && dllOnlyCheck.Missing.Count == LauncherGameAssets.Archives.Length,
        "Scarlett folder with title DLLs present but zero .rpf archives is flagged as incomplete");
    Check(LauncherGameAssets.MissingTitleDlls(dllCheckDir).Count == LauncherGameAssets.TitleDlls.Length - 1,
        "MissingTitleDlls lists the remaining missing Scarlett title DLLs");

    // crashes.log 追加多条历史崩溃时，必须提取最后一条崩溃及其对应的 #0 栈帧。
    const string multiCrashLog =
        "larp: unhandled exception 0x80000003 at larp-image-b99f876b74d4a77f.dll+0x2237178\n" +
        "  #0  larp-image-b99f876b74d4a77f.dll+0x2237178\n" +
        "  #1  KERNEL32.DLL+0x2dda7\n" +
        "larp: unhandled exception 0x80000003 at larp-image-b99f876b74d4a77f.dll+0x1dac734\n" +
        "  #0  larp-image-b99f876b74d4a77f.dll+0x1dac734\n" +
        "  #1  KERNEL32.DLL+0x2dda7\n";
    var (latestEx, latestFrame) = LauncherPortLog.ParseGameCrashEvidence(multiCrashLog);
    Check(latestEx == "0x80000003 at larp-image-b99f876b74d4a77f.dll+0x1dac734"
          && latestFrame == "larp-image-b99f876b74d4a77f.dll+0x1dac734",
        "ParseGameCrashEvidence extracts the newest crash block from an appended crashes.log");

    // 最新一条只有「host GPU failure」时，不能把上一次运行的 #0 偏移顶上来；
    // 只有时间戳晚于本次启动的记录才算本次证据。
    const string gpuOnlyCrashLog =
        "unix time 1796797391, process 14012\n" +
        "larp: unhandled exception 0x80000003 at larp-image-b99f876b74d4a77f.dll+0x4da6315\n" +
        "  #0  larp-image-b99f876b74d4a77f.dll+0x4da6315\n" +
        "unix time 1796798338, process 32760\n" +
        "larp: host GPU failure: a host command list did not close (0x8007000E)\n";
    DateTime afterGpuFailure = DateTimeOffset.FromUnixTimeSeconds(1796798338 - 60).LocalDateTime;
    var (staleEx, staleFrame) = LauncherPortLog.ParseGameCrashEvidence(gpuOnlyCrashLog, afterGpuFailure);
    Check(staleEx.Length == 0 && staleFrame.Length == 0,
        "a newest block without an exception does not inherit an older block's frame");

    var (freshEx, freshFrame) = LauncherPortLog.ParseGameCrashEvidence(
        gpuOnlyCrashLog + "unix time 1796798400, process 999\n" +
        "larp: unhandled exception 0x80000003 at larp-image-b99f876b74d4a77f.dll+0x2222222\n" +
        "  #0  larp-image-b99f876b74d4a77f.dll+0x2222222\n",
        afterGpuFailure);
    Check(freshEx.EndsWith("+0x2222222", StringComparison.Ordinal)
          && freshFrame.EndsWith("+0x2222222", StringComparison.Ordinal),
        "the newest block after the run start is reported with its own frame");
}
finally
{
    Directory.Delete(recoveryRoot, recursive: true);
}

// P1-5 版本列表按显卡厂商过滤：不同版本分别承载不同显卡构建时（arc / amd / nvidia），
// 只保留与本机显卡兼容的版本（以及已安装版本或无构建列表的旧版条目）。
RepositoryVersion MakeVendorVersion(string name, string buildId, string vendor) => new()
{
    Name = name,
    BuiltAt = "2026-12-09T00:00:00Z",
    Builds =
    [
        new RepositoryBuild
        {
            Id = buildId,
            Vendors = string.IsNullOrEmpty(vendor) ? [] : [vendor],
        },
    ],
};

IReadOnlyList<RepositoryVersion> multiVendorVersions =
[
    MakeVendorVersion("20261209_4", "arc", "Intel"),
    MakeVendorVersion("20261209_3", "amd", "AMD"),
    MakeVendorVersion("20261209_2", "nvidia", "Nvidia"),
    MakeVendorVersion("20261209_1", "nvidia", "Nvidia"),
];

var intelMachine = new[] { new GpuAdapter("Intel", "Intel(R) Arc(TM) A770 Graphics", "Arc A770", "Alchemist") };
var amdMachine = new[] { new GpuAdapter("AMD", "AMD Radeon RX 7900 XTX", "Radeon RX 7900", "RDNA3") };
var nvidiaMachine = new[] { new GpuAdapter("Nvidia", "NVIDIA GeForce RTX 4080", "GeForce RTX 4080", "Ada") };

var intelVersions = RepositoryBuildMatcher.FilterCompatibleVersions(multiVendorVersions, intelMachine);
Check(intelVersions.Select(v => v.Name).SequenceEqual(["20261209_4"]),
    "Intel machine only lists Arc version 20261209_4");

var amdVersions = RepositoryBuildMatcher.FilterCompatibleVersions(multiVendorVersions, amdMachine);
Check(amdVersions.Select(v => v.Name).SequenceEqual(["20261209_3"]),
    "AMD machine only lists AMD version 20261209_3");

var nvidiaVersions = RepositoryBuildMatcher.FilterCompatibleVersions(multiVendorVersions, nvidiaMachine);
Check(nvidiaVersions.Select(v => v.Name).SequenceEqual(["20261209_2", "20261209_1"]),
    "Nvidia machine lists all Nvidia versions 20261209_2 and 20261209_1");

var unknownMachine = Array.Empty<GpuAdapter>();
Check(RepositoryBuildMatcher.FilterCompatibleVersions(multiVendorVersions, unknownMachine).Count == 0,
    "unknown GPU returns empty list when all versions are vendor-restricted");

var keptInstalled = RepositoryBuildMatcher.FilterCompatibleVersions(
    multiVendorVersions, intelMachine, v => v.Name == "20261209_2");
Check(keptInstalled.Select(v => v.Name).SequenceEqual(["20261209_4", "20261209_2"]),
    "already installed version remains visible even if vendor differs");

var legacyOrUniversal = new[]
{
    new RepositoryVersion { Name = "legacy", Builds = [] },
    MakeVendorVersion("universal", "uni", ""),
};
Check(RepositoryBuildMatcher.FilterCompatibleVersions(legacyOrUniversal, unknownMachine).Count == 2,
    "legacy empty-builds and universal builds stay compatible");

// 牌子筛选（仓库页右上角那个下拉）取代本机实测适配器：选 NVIDIA 就只留 NVIDIA 版本，
// 核显的 Arc 版本不再因为「本机也有 Intel 适配器」而留下。
var selectedNvidia = RepositoryBuildMatcher.FilterVersionsByVendors(multiVendorVersions, ["nvidia"]);
Check(selectedNvidia.Select(v => v.Name).SequenceEqual(["20261209_2", "20261209_1"]),
    "selected Nvidia brand keeps only Nvidia versions");

var selectedNvidiaIntel = RepositoryBuildMatcher.FilterVersionsByVendors(multiVendorVersions, ["nvidia", "intel"]);
Check(selectedNvidiaIntel.Select(v => v.Name).SequenceEqual(["20261209_4", "20261209_2", "20261209_1"]),
    "selected Nvidia + Intel keeps both Arc and Nvidia versions");

Check(RepositoryBuildMatcher.FilterVersionsByVendors(multiVendorVersions, []).Count == 4,
    "no selected brand means no filtering");

var selectedKeepInstalled = RepositoryBuildMatcher.FilterVersionsByVendors(
    multiVendorVersions, ["nvidia"], v => v.Name == "20261209_3");
Check(selectedKeepInstalled.Select(v => v.Name).SequenceEqual(["20261209_3", "20261209_2", "20261209_1"]),
    "installed AMD version stays visible under the Nvidia brand");

Check(RepositoryBuildMatcher.FilterVersionsByVendors(legacyOrUniversal, ["amd"]).Count == 2,
    "universal and empty-build versions stay visible under any brand");

Check(!RepositoryBuildMatcher.MatchesSelectedVendors(
        new RepositoryBuild { Id = "nvidia", Vendors = ["Nvidia"] }, ["amd"]),
    "Nvidia build is rejected when only AMD is selected");
Check(RepositoryBuildMatcher.MatchesSelectedVendors(new RepositoryBuild { Id = "uni" }, ["amd"]),
    "unrestricted build matches any selected brand");

var mixedBuilds = new[]
{
    new RepositoryBuild { Id = "arc", Vendors = ["Intel"] },
    new RepositoryBuild { Id = "amd", Vendors = ["AMD"] },
    new RepositoryBuild { Id = "nvidia", Vendors = ["Nvidia"] },
};
Check(RepositoryBuildMatcher.SelectByVendors(mixedBuilds, ["amd"])?.Id == "amd",
    "default build follows the selected brand");
Check(RepositoryBuildMatcher.SelectByVendors(mixedBuilds, ["intel", "nvidia"])?.Id == "arc",
    "default build prefers the first selected brand that matches");
Check(RepositoryBuildMatcher.SelectByVendors(
        [new RepositoryBuild { Id = "uni" }, new RepositoryBuild { Id = "nvidia", Vendors = ["Nvidia"] }],
        ["amd"])?.Id == "uni",
    "default build falls back to an unrestricted build");

// 补发的 AMD / Arc 版本：序号 20261209_8 比 20261209_3 大，但它的自定义版本号是更旧的 1.3.0，
// 排序必须以版本号为准，否则列表看着像正序。
RepositoryVersion MakeLabelledVersion(string name, string builtAt, string label) => new()
{
    Name = name,
    BuiltAt = builtAt,
    Label = label,
    Builds = [new RepositoryBuild { Id = "x", Vendors = ["AMD"] }],
};

var backfilled = new[]
{
    MakeLabelledVersion("20261209_8", "2026-12-09T16:00:50Z", "v1.3.0-amd-rc.2 (RC, AMD)"),
    MakeLabelledVersion("20261209_6", "2026-12-09T16:00:50Z", "v1.3.1-amd-rc.1 (RC, AMD)"),
    MakeLabelledVersion("20261209_3", "2026-12-09T15:47:18Z", "v1.3.1-amd-rc.2 (RC, AMD)"),
};
Check(LauncherVersionOrder.Sort(backfilled).Select(v => v.Name).SequenceEqual(["20261209_3", "20261209_6", "20261209_8"]),
    "backfilled versions sort by release label, newest (1.3.1-rc.2) first");

var labelVersusTime = new[]
{
    MakeLabelledVersion("20261210_1", "2026-12-09T17:52:07Z", "v1.3.1-rc.2 (RC)"),
    MakeLabelledVersion("20261210_2", "2026-12-09T17:52:07Z", "v1.3.1-rc.3-test1 (test)"),
};
Check(LauncherVersionOrder.Sort(labelVersusTime).Select(v => v.Name).SequenceEqual(["20261210_2", "20261210_1"]),
    "same-timestamp versions still order by release label");

var noLabels = new[]
{
    MakeLabelledVersion("20261208_1", "2026-12-08T04:33:25Z", "main 35006bc3"),
    MakeLabelledVersion("20261209_1", "2026-12-09T02:29:39Z", "main 8f2b058b"),
};
Check(LauncherVersionOrder.Sort(noLabels).Select(v => v.Name).SequenceEqual(["20261209_1", "20261208_1"]),
    "labels that are not version numbers fall back to build time");

Check(!LauncherVersionNames.TryParseReleaseLabel("main 35006bc3", out _),
    "commit-only label is not treated as a version number");
Check(LauncherVersionNames.TryParseReleaseLabel("v1.3.1-rc.3-test1 (test)", out long[] parsedLabel)
      && parsedLabel.SequenceEqual([1, 3, 1, 3, 1]),
    "release label digits are extracted in order");
Check(LauncherVersionNames.CompareReleaseDigits([1, 3, 1], [1, 3, 1, 2]) > 0,
    "plain release ranks above its pre-releases");

// ---- NVIDIA 着色器缓存配置（P1：双协议 nvprofile / nv-profile 分类与 0x887A0005 崩溃判定） ----
var nvApplied = LauncherNvidiaProfile.ClassifyNvProfileOutput(0,
    "NVIDIA driver profile: the shader heap setting is set for vodka.exe (0x001abc0f = 0x40000000)", 1024);
Check(nvApplied is { Status: NvidiaProfileStatus.Applied, Protocol: NvidiaProfileProtocol.NvProfile },
    "nvprofile exit 0 classifies as Applied");
var nvNeedsAdmin = LauncherNvidiaProfile.ClassifyNvProfileOutput(2,
    "NVIDIA driver profile: writing the shader heap setting needs administrator rights (NVAPI_INVALID_USER_PRIVILEGE)", 1024);
Check(nvNeedsAdmin is { Status: NvidiaProfileStatus.NeedsApply, Protocol: NvidiaProfileProtocol.NvProfile },
    "nvprofile exit 2 with NVIDIA admin text classifies as NeedsApply");
var nvClapError = LauncherNvidiaProfile.ClassifyNvProfileOutput(2,
    "error: unrecognized subcommand 'nvprofile'\nUsage: larp.exe <COMMAND>", 1024);
Check(nvClapError is null,
    "clap unrecognized subcommand exit 2 must return null to fall back to nv-profile");
var nvNonNvidia = LauncherNvidiaProfile.ClassifyNvProfileOutput(3,
    "NVIDIA driver profile: nothing to set here (no NVAPI)", 1024);
Check(nvNonNvidia is { Status: NvidiaProfileStatus.NotApplicable },
    "nvprofile exit 3 classifies as NotApplicable");
var hyphenNeeds = LauncherNvidiaProfile.ClassifyHyphenProfileOutput(0,
    "larp: shader heap not set for larp.exe", 2048);
Check(hyphenNeeds is { Status: NvidiaProfileStatus.NeedsApply, Protocol: NvidiaProfileProtocol.NvProfileHyphen, TargetMiB: 2048 },
    "nv-profile --lang en 'shader heap not set' classifies as NeedsApply");
var hyphenApplied = LauncherNvidiaProfile.ClassifyHyphenProfileOutput(0,
    "larp: shader heap already configured (2048 MiB)", 2048);
Check(hyphenApplied is { Status: NvidiaProfileStatus.Applied, Protocol: NvidiaProfileProtocol.NvProfileHyphen },
    "nv-profile --lang en already configured classifies as Applied");
var hyphenUnsupported = LauncherNvidiaProfile.ClassifyHyphenProfileOutput(2,
    "error: unrecognized subcommand 'nv-profile'", 1024);
Check(hyphenUnsupported is { Status: NvidiaProfileStatus.Unsupported },
    "unsupported binary returns Unsupported cleanly");
Check(LauncherNvidiaProfile.IsDeviceRemovedCrash(unchecked((int)0x887A0005), LauncherLarpLaunch.Failure.None, null),
    "exit code 0x887A0005 detected as device-removed crash");
Check(LauncherNvidiaProfile.IsDeviceRemovedCrash(1, LauncherLarpLaunch.Failure.DeviceLost, null),
    "DeviceLost failure flag detected as device-removed crash");
Check(LauncherNvidiaProfile.IsDeviceRemovedCrash(1, LauncherLarpLaunch.Failure.None, "DXGI_ERROR_DEVICE_HUNG (0x887A0006)"),
    "detail mentioning 0x887A0006 detected as device-removed crash");
Check(!LauncherNvidiaProfile.IsDeviceRemovedCrash(unchecked((int)0xC0000005), LauncherLarpLaunch.Failure.None, "Access violation"),
    "unrelated access violation is not misclassified as device-removed");
Check(LauncherNvidiaProfile.ResolveTargetMiB([new GpuAdapter("Nvidia", "RTX 5060", "Blackwell", "RTX 5060") { DedicatedMemoryMiB = 8151 }]) == 1024,
    "8 GB NVIDIA GPU targets 1024 MiB shader heap");
Check(LauncherNvidiaProfile.ResolveTargetMiB([new GpuAdapter("Nvidia", "RTX 5080", "Blackwell", "RTX 5080") { DedicatedMemoryMiB = 16303 }]) == 2048,
    "16 GB NVIDIA GPU targets 2048 MiB shader heap");
Check(LauncherNvidiaProfile.ResolveTargetMiB([new GpuAdapter("AMD", "RX 7900 XTX", "RDNA 3", "RX 7900 XTX") { DedicatedMemoryMiB = 24576 }]) == 0,
    "AMD-only system returns 0 target MiB");

// ---- 专项端口启动配置档：INI 无损往返、controls.ini、JSON 匹配/覆盖与启动合成 ----
string portProfileTestRoot = Path.Combine(Path.GetTempPath(), "launcher-port-profile-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(portProfileTestRoot);
try
{
    // 1. PortIniDocument：BOM 容错读取、无 BOM 原子写回、保留注释/行内注释/未知节、default 省略。
    string settingsIniPath = Path.Combine(portProfileTestRoot, "7952987A", "settings.ini");
    Directory.CreateDirectory(Path.GetDirectoryName(settingsIniPath)!);
    byte[] bomBytes = [0xEF, 0xBB, 0xBF];
    string seedIni =
        "; Header comment\n"
        + "[picture]\n"
        + "upscaler = dlss ; keep inline\n"
        + "fps_cap = 120\n"
        + "\n"
        + "[untested]\n"
        + "# keep hash comment\n"
        + "shadow_res = 2048\n"
        + "\n"
        + "[custom_unknown]\n"
        + "hex_accent = #ff8800\n";
    File.WriteAllBytes(settingsIniPath, [.. bomBytes, .. Encoding.UTF8.GetBytes(seedIni)]);

    PortIniDocument iniDoc = PortIniDocument.Load(settingsIniPath);
    Check(iniDoc.Get("picture", "upscaler") == "dlss", "INI parses BOM file and strips inline comment from value");
    Check(iniDoc.Get("custom_unknown", "hex_accent") == "#ff8800", "INI preserves #RRGGBB values without treating # as comment");
    Check(iniDoc.Set("picture", "upscaler", "fsr"), "INI updates existing key");
    Check(iniDoc.Set("picture", "sharpness", "0.5"), "INI inserts new key inside existing section");
    Check(iniDoc.SetOrElide("picture", "fps_cap", "default", "default", elideDefault: true), "INI elides default key");
    Check(iniDoc.Set("new_sec", "flag", "on"), "INI appends new section cleanly");
    Check(iniDoc.TrySaveAtomic(settingsIniPath, out string iniSaveErr), "INI saves atomically (" + iniSaveErr + ")");

    byte[] savedBytes = File.ReadAllBytes(settingsIniPath);
    Check(!(savedBytes.Length >= 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF),
        "INI saves UTF-8 without BOM");
    string savedText = Encoding.UTF8.GetString(savedBytes);
    Check(savedText.Contains("; Header comment", StringComparison.Ordinal)
          && savedText.Contains("upscaler = fsr ; keep inline", StringComparison.Ordinal)
          && savedText.Contains("# keep hash comment", StringComparison.Ordinal)
          && savedText.Contains("[custom_unknown]", StringComparison.Ordinal)
          && savedText.Contains("hex_accent = #ff8800", StringComparison.Ordinal)
          && !savedText.Contains("fps_cap", StringComparison.Ordinal),
        "INI roundtrip preserves comments, inline comments, unknown sections, and elides default keys");

    PortIniDocument reloadedIni = PortIniDocument.Load(settingsIniPath);
    Check(reloadedIni.Get("picture", "upscaler") == "fsr"
          && reloadedIni.Get("picture", "sharpness") == "0.5"
          && reloadedIni.Get("picture", "fps_cap") is null
          && reloadedIni.Get("untested", "shadow_res") == "2048"
          && reloadedIni.Get("new_sec", "flag") == "on",
        "reloaded INI matches every edited/elided value");

    // 2. ControlsIniDocument：键鼠设置 + 键位映射 + VirtualKey/鼠标标识 + writeNoneWhenEmpty (= none)。
    string controlsIniPath = Path.Combine(portProfileTestRoot, "7952987A", "controls.ini");
    File.WriteAllText(controlsIniPath, "# user controls\nSensitivity = 0.135\nMoveUp = W\nSprint = Shift\n", new UTF8Encoding(false));
    ControlsIniDocument ctrlDoc = LauncherControlsIni.LoadFile(controlsIniPath, keysSection: "", writeNoneKeys: ["Sprint"]);
    Check(ctrlDoc.GetSetting("Sensitivity") == "0.135" && ctrlDoc.GetBinding("MoveUp") == "W",
        "controls.ini loads settings and bindings");
    Check(ctrlDoc.SetSetting("Sensitivity", "0.25") && ctrlDoc.SetBinding("RT", "Mouse1") && ctrlDoc.SetBinding("X", "Space"),
        "controls.ini updates settings and key bindings");
    Check(ctrlDoc.ClearBinding("Sprint") && ctrlDoc.ClearBinding("MoveUp"),
        "controls.ini clears bindings (writeNoneWhenEmpty vs remove)");
    Check(ctrlDoc.TrySaveAtomic(out string ctrlErr), "controls.ini saves atomically (" + ctrlErr + ")");
    string ctrlRaw = File.ReadAllText(controlsIniPath);
    Check(ctrlRaw.Contains("# user controls", StringComparison.Ordinal)
          && ctrlRaw.Contains("Sprint = none", StringComparison.Ordinal)
          && !ctrlRaw.Contains("MoveUp =", StringComparison.Ordinal),
        "controls.ini preserves comments, writes '= none' for writeNoneWhenEmpty actions, and removes standard cleared keys");
    ControlsIniDocument ctrlReload = LauncherControlsIni.LoadFile(controlsIniPath, keysSection: "", writeNoneKeys: ["Sprint"]);
    Check(ctrlReload.GetSetting("Sensitivity") == "0.25"
          && ctrlReload.GetBinding("RT") == "Mouse1"
          && ctrlReload.GetBinding("X") == "Space"
          && ctrlReload.GetBinding("Sprint") == string.Empty,
        "controls.ini roundtrips cleanly and normalizes 'none' to empty string");
    Check(LauncherControlsIni.TokenFromVirtualKey(0x57) == "W"
          && LauncherControlsIni.TokenFromVirtualKey(0x20) == "Space"
          && LauncherControlsIni.TokenFromVirtualKey(0x1B) == "Esc"
          && LauncherControlsIni.TokenFromVirtualKey(0x64) == "Num4"
          && LauncherControlsIni.TokenFromVirtualKey(0x70) == "F1"
          && LauncherControlsIni.TokenFromVirtualKey(0xBD) == "0xBD"
          && LauncherControlsIni.TokenFromMouseButton("left") == "Mouse1"
          && LauncherControlsIni.TokenFromMouseButton("x2") == "Mouse5"
          && LauncherControlsIni.TokenFromMouseButton("wheel_up") == "WheelUp"
          && LauncherControlsIni.DisplayToken("Mouse1", "zh-CN") == "鼠标左键"
          && LauncherControlsIni.DisplayToken("Mouse1", "zh-Hant") == "滑鼠左鍵"
          && LauncherControlsIni.DisplayToken("Mouse1", "en") == "LMB"
          && LauncherControlsIni.DisplayToken("Mouse1", "ja") == "左クリック"
          && LauncherControlsIni.DisplayToken("Q, Mouse5", "zh-CN") == "Q, 侧键 5",
        "controls.ini VirtualKey / mouse token (bindings.rs parity) & 4-lang display formatting works");

    // 3. PortLaunchProfile JSON 解析、匹配、version.json launchProfile 覆盖/继承与 ApplyToLaunchPlan。
    const string SyntheticProfilesJson = """
    {
      "schemaVersion": 1,
      "profiles": [
        {
          "id": "demo-vodka",
          "matchRepos": ["skuza-oss/vodka"],
          "matchPatterns": ["(^|/)vodka-fork$"],
          "title": { "zh-CN": "VODKA 专项", "zh-Hant": "VODKA 專項", "en": "VODKA Profile", "ja": "VODKA 専用" },
          "storage": {
            "dataLayout": "direct",
            "titleId": "7952987A",
            "settingsIni": { "relativePath": "{titleId}\\settings.ini", "elideDefault": true },
            "controlsIni": { "relativePath": "{titleId}\\controls.ini", "keysSection": "keys" },
            "themeSync": { "envVar": "LARP_OVERLAY_THEME", "enabledByOption": "sync_theme", "map": { "dark": "dark-slate", "light": "light-paper" } },
            "sidecars": [
              { "id": "mfg-ui", "relativePath": "RTX40MFG-UI.ini", "baseDir": "installDir", "section": "Settings", "delimiter": "=", "enabledByOption": "mfg_unlocker" }
            ]
          },
          "pages": [
            {
              "id": "launch",
              "title": { "zh-CN": "启动", "en": "Launch" },
              "firstLaunch": true,
              "sections": [
                {
                  "id": "core",
                  "title": { "zh-CN": "核心", "en": "Core" },
                  "options": [
                    { "key": "console", "kind": "select", "default": "series-x", "target": "cli", "cliFlag": "--console", "emitWhen": "nonDefault", "firstLaunch": true },
                    { "key": "stream_budget", "kind": "number", "default": "", "nullable": true, "target": "cli", "cliFlag": "--stream-budget", "emitWhen": "nonEmpty" },
                    { "key": "dlss_int8", "kind": "toggle", "default": "false", "target": "env", "targetKey": "LARP_DLSS_INT8", "emitWhen": "truthy", "envTrueValue": "1" },
                    { "key": "mfg_unlocker", "kind": "toggle", "default": "false", "target": "env", "targetKey": "LARP_MFG_UNLOCKER", "emitWhen": "truthy", "envTrueValue": "1" },
                    { "key": "mfg_multiplier", "kind": "select", "default": "2", "target": "sidecar-ini", "sidecarId": "mfg-ui", "section": "Settings", "targetKey": "Multiplier", "emitWhen": "always", "dependsOn": { "key": "mfg_unlocker", "truthy": true } },
                    { "key": "sync_theme", "kind": "toggle", "default": "true", "target": "theme-sync", "targetKey": "LARP_OVERLAY_THEME", "emitWhen": "truthy" },
                    { "key": "upscaler", "kind": "select", "default": "default", "target": "ini", "section": "picture", "targetKey": "upscaler", "firstLaunch": true }
                  ]
                }
              ]
            }
          ]
        }
      ]
    }
    """;

    var parsedProfiles = LauncherPortProfiles.ParseCatalog(SyntheticProfilesJson);
    Check(parsedProfiles.Count == 1, "synthetic profile catalog parses");
    var exactMatched = LauncherPortProfiles.ResolveForRepo("SKUZA-OSS/VODKA", parsedProfiles);
    Check(exactMatched is { Id: "demo-vodka" }, "exact matchRepos resolves case-insensitively");
    Check(exactMatched!.Title("zh-Hant") == "VODKA 專項" && exactMatched.Title("ja") == "VODKA 専用",
        "4-language profile title resolves");
    Check(LauncherPortProfiles.ResolveForRepo("someone/vodka-fork", parsedProfiles) is { Id: "demo-vodka" },
        "regex matchPatterns resolves");
    Check(LauncherPortProfiles.ResolveForRepo("unmatched/plain-port", parsedProfiles) is null,
        "unmatched repo returns null (classic UI unchanged)");

    // repos.json / version.json launchProfile 支持：字符串 ID、"none" 禁用与 extends 覆盖。
    var lpCatalog = RepositoryCatalog.Parse("""
    {
      "repos": [
        {
          "repo": "custom/using-vodka",
          "launchProfile": "demo-vodka",
          "versions": [
            {
              "name": "v1",
              "builds": [{ "id": "u", "executable": { "assetId": "a", "fileName": "a.exe", "sizeBytes": 10 } }]
            },
            {
              "name": "v2",
              "launchProfile": "none",
              "builds": [{ "id": "u", "executable": { "assetId": "b", "fileName": "b.exe", "sizeBytes": 10 } }]
            },
            {
              "name": "v3",
              "launchProfile": { "extends": "demo-vodka", "removeOptions": ["dlss_int8"], "overrideOptions": { "console": { "default": "series-s" } } },
              "builds": [{ "id": "u", "executable": { "assetId": "c", "fileName": "c.exe", "sizeBytes": 10 } }]
            }
          ]
        }
      ]
    }
    """);
    var lpRepo = lpCatalog.Find("custom/using-vodka")!;
    Check(LauncherPortProfiles.ResolveForRepo(lpRepo.Repo, parsedProfiles, lpRepo.Versions[0], lpRepo) is { Id: "demo-vodka" },
        "repo-level launchProfile string ID selects built-in profile");
    Check(LauncherPortProfiles.ResolveForRepo(lpRepo.Repo, parsedProfiles, lpRepo.Versions[1], lpRepo) is null,
        "version-level launchProfile='none' disables dedicated profile");
    var extendedProfile = LauncherPortProfiles.ResolveForRepo(lpRepo.Repo, parsedProfiles, lpRepo.Versions[2], lpRepo);
    Check(extendedProfile is not null
          && extendedProfile.FindOption("dlss_int8") is null
          && extendedProfile.FindOption("console")?.DefaultValue == "series-s",
        "version-level launchProfile extends removes and overrides options cleanly");

    // ApplyToLaunchPlan：CLI / ENV / ThemeSync / Sidecar INI + 保护用户 ExtraSets + preview 模式不写盘。
    string fakeInstallDir = Path.Combine(portProfileTestRoot, "port-vodka");
    Directory.CreateDirectory(fakeInstallDir);
    var basePlan = new LaunchPlan
    {
        Exe = Path.Combine(fakeInstallDir, "larp.exe"),
        Args = ["run", @"D:\Games\GTA6\game.exe", "--execute", "--stream-budget", "1500"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["LARP_DATA_DIR"] = portProfileTestRoot },
        Workdir = fakeInstallDir,
    };
    var storedProfileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["console"] = "series-s",
        ["stream_budget"] = "2400",
        ["dlss_int8"] = "true",
        ["mfg_unlocker"] = "true",
        ["mfg_multiplier"] = "4",
        ["sync_theme"] = "true",
    };

    var previewPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        exactMatched, basePlan, storedProfileValues, fakeInstallDir, portProfileTestRoot, @"D:\Games\GTA6",
        new PortThemeContext(IsDark: false, AccentId: "", AccentHex: ""),
        applySidecars: false,
        protectedEnvKeys: new HashSet<string>(["LARP_DLSS_INT8"], StringComparer.OrdinalIgnoreCase));

    Check(previewPlan.Args.Contains("--console") && previewPlan.Args.Contains("series-s"),
        "profile CLI option appends --console series-s");
    Check(previewPlan.Args.Count(a => a == "--stream-budget") == 1 && previewPlan.Args.Contains("2400"),
        "profile CLI option replaces existing --stream-budget without duplication");
    Check(!previewPlan.Env.ContainsKey("LARP_DLSS_INT8"),
        "protected user ExtraSets env key is never overwritten by profile");
    Check(previewPlan.Env.TryGetValue("LARP_MFG_UNLOCKER", out string? mfgEnv) && mfgEnv == "1",
        "profile toggle env option emits LARP_MFG_UNLOCKER=1");
    Check(previewPlan.Env.TryGetValue("LARP_OVERLAY_THEME", out string? themeEnv) && themeEnv == "light-paper",
        "theme-sync maps light theme into LARP_OVERLAY_THEME");
    Check(!File.Exists(Path.Combine(fakeInstallDir, "RTX40MFG-UI.ini")),
        "preview mode (applySidecars=false) does not write sidecar INI to disk");

    var launchAppliedPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        exactMatched, basePlan, storedProfileValues, fakeInstallDir, portProfileTestRoot, @"D:\Games\GTA6",
        new PortThemeContext(IsDark: true, AccentId: "", AccentHex: ""),
        applySidecars: true);
    string sidecarPath = Path.Combine(fakeInstallDir, "RTX40MFG-UI.ini");
    Check(launchAppliedPlan.Env["LARP_OVERLAY_THEME"] == "dark-slate"
          && File.Exists(sidecarPath)
          && PortIniDocument.Load(sidecarPath).Get("Settings", "Multiplier") == "4",
        "launch mode writes sidecar RTX40MFG-UI.ini atomically and syncs dark theme");

    // 4. 真实内嵌 launch-profiles.json.gz：23 份自动匹配配置档和 2 份版本专用配置档。
    var builtIn = LauncherPortProfiles.BuiltInProfiles;
    WingVInChecks.Run(removalRoot, Check);
    Check(builtIn.Count == 25, $"embedded launch-profiles.json loads all 25 audited profiles (got {builtIn.Count})");
    Check(LauncherPortProfiles.ResolveForRepo("skuza-oss/vodka") is { Id: "vodka" }
          && LauncherPortProfiles.ResolveForRepo("Decbuan/Larp-D") is { Id: "larp-d" }
          && LauncherPortProfiles.ResolveForRepo("ReTerryDavis/ReVIctory") is { Id: "revictory" }
          && LauncherPortProfiles.ResolveForRepo("ProjectLeonida/mandy") is { Id: "mandy" }
          && LauncherPortProfiles.ResolveForRepo("Zelbrad/VIda") is { Id: "vida" }
          && LauncherPortProfiles.ResolveForRepo("gamingwithhomie/larp") is { Id: "larp-upstream" }
          && LauncherPortProfiles.ResolveForRepo("larpcity/larp") is { Id: "larp-upstream" }
          && LauncherPortProfiles.ResolveForRepo("ByBogdy/victory-bogdy") is { Id: "victory-bogdy" }
          && LauncherPortProfiles.ResolveForRepo("VGLALALA/vodka-rdna") is { Id: "vodka-rdna" }
          && LauncherPortProfiles.ResolveForRepo("SavageCore/EngineHook") is { Id: "enginehook" }
          && LauncherPortProfiles.ResolveForRepo("DKSus17/Suspect") is { Id: "suspect" }
          && LauncherPortProfiles.ResolveForRepo("ClemEsBot1/vodka-continued") is { Id: "vodka-continued" }
          && LauncherPortProfiles.ResolveForRepo("cgz12345/larp-nomesh-patch") is { Id: "vodka-continued" }
          && LauncherPortProfiles.ResolveForRepo("Beer-XOF/Beer") is { Id: "beer" }
          && LauncherPortProfiles.ResolveForRepo("larp-more-better/larp-more-better") is { Id: "larp-more-better" }
          && LauncherPortProfiles.ResolveForRepo("MishuMocha/LarpSandwich") is { Id: "larp-sandwich" }
          && LauncherPortProfiles.ResolveForRepo("gimzzy/GimzzyLarp") is { Id: "gimzzy-larp" }
          && LauncherPortProfiles.ResolveForRepo("kodachromez/nerr-kodachrome") is { Id: "nerr-6" }
          && LauncherPortProfiles.ResolveForRepo("ka1qux/clancy-larp") is { Id: "clancy" }
          && LauncherPortProfiles.ResolveForRepo("recompdev/tequila") is { Id: "tequila" }
          && LauncherPortProfiles.ResolveForRepo("TrustNo1/Darner") is { Id: "darner" }
          && LauncherPortProfiles.ResolveForRepo("RedLightDOWN/VIvidia") is { Id: "vividia" }
          && LauncherPortProfiles.ResolveForRepo("naixue2233/yukibare") is { Id: "yukibare" }
          && LauncherPortProfiles.ResolveForRepo("EternalEXE/coroq") is { Id: "coroq" }
          && LauncherPortProfiles.ResolveForRepo("wingvindev/WingVIn") is { Id: "wingvin" },
        "all 25 dedicated profiles match their exact repos");

    string[] untouchedRepos =
    [
        "iceboerg00/larp-amd", "DelusionalWizard/DelusionFix", "recklessfish/CNF-Larp",
        "Androtim/MiniXS",
    ];
    Check(untouchedRepos.All(repo => LauncherPortProfiles.ResolveForRepo(repo) is null),
        "all 4 legacy non-launcher repos resolve to null (classic UI unchanged)");

    // 四语完整检查：每个配置档的标题、页、节、选项、选项值均含 zh-CN / zh-Hant / en / ja。
    bool allFourLangsPresent = true;
    foreach (PortLaunchProfile p in builtIn)
    {
        foreach (string lang in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            if (!p.Titles.ContainsKey(lang))
            {
                allFourLangsPresent = false;
                Console.WriteLine($"MISSING PROFILE LANGUAGE {p.Id}.title {lang}");
            }
            foreach (PortProfilePage pg in p.Pages)
            {
                if (!pg.Titles.ContainsKey(lang))
                {
                    allFourLangsPresent = false;
                    Console.WriteLine($"MISSING PAGE LANGUAGE {p.Id}/{pg.Id}.title {lang}");
                }
                foreach (PortProfileSection sec in pg.Sections)
                {
                    if (!sec.Titles.ContainsKey(lang))
                    {
                        allFourLangsPresent = false;
                        Console.WriteLine($"MISSING SECTION LANGUAGE {p.Id}/{pg.Id}/{sec.Id}.title {lang}");
                    }
                    foreach (PortProfileOption opt in sec.Options)
                    {
                        if (!opt.Labels.ContainsKey(lang))
                        {
                            allFourLangsPresent = false;
                            Console.WriteLine($"MISSING OPTION LANGUAGE {p.Id}/{pg.Id}/{sec.Id}/{opt.Key}.label {lang}");
                        }
                        foreach (PortProfileChoice ch in opt.Choices)
                        {
                            if (!ch.Labels.ContainsKey(lang))
                            {
                                allFourLangsPresent = false;
                                Console.WriteLine($"MISSING CHOICE LANGUAGE {p.Id}/{pg.Id}/{sec.Id}/{opt.Key}/{ch.Value}.label {lang}");
                            }
                        }
                    }
                }
            }
        }
    }
    Check(allFourLangsPresent, "every embedded profile/page/section/option/choice carries all 4 languages (zh-CN/zh-Hant/en/ja)");

    // VODKA：Frame Warp 开关写入 [picture]，幅度和分辨率通过环境变量传递。
    var vodkaProfile = LauncherPortProfiles.FindById("vodka")!;
    var vodkaPictureKeys = vodkaProfile.AllOptions()
        .Where(o => o.Target == "ini" && o.Section == "picture")
        .Select(o => o.TargetKey).ToArray();
    int distinctPictureKeys = vodkaPictureKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count();
    Check(vodkaPictureKeys.Length == 29 && distinctPictureKeys == 29,
        $"VODKA expects 29 unique [picture] INI keys (got {vodkaPictureKeys.Length} options, {distinctPictureKeys} unique keys)");
    Check(vodkaProfile.FindOption("frame_warp") is
        { Target: "ini", Section: "picture", TargetKey: "frame_warp", DefaultValue: "off" },
        "VODKA frame_warp maps to [picture] frame_warp and defaults to off");
    Check(vodkaProfile.FindOption("frame_warp_reach") is
        { Target: "env", TargetKey: "LARP_FRAME_WARP_MAX_DEG", DefaultValue: "1.9" },
        "VODKA frame_warp_reach maps to LARP_FRAME_WARP_MAX_DEG and defaults to 1.9");
    Check(vodkaProfile.FindOption("resolution") is { Target: "env", TargetKey: "LARP_RESOLUTION" },
        "VODKA resolution maps to LARP_RESOLUTION");

    int vodkaUntIni = vodkaProfile.AllOptions().Count(o => o.Target == "ini" && o.Section == "untested");
    Check(vodkaUntIni == 81, $"VODKA expects 81 [untested] INI keys (got {vodkaUntIni})");
    int vodkaKbActions = vodkaProfile.KeybindSchema!.Groups.Sum(g => g.Actions.Count);
    Check(vodkaProfile.KeybindSchema.Settings.Count == 11 && vodkaKbActions == 35,
        $"VODKA expects 11 binding settings and 35 actions (got {vodkaProfile.KeybindSchema.Settings.Count} and {vodkaKbActions})");
    Check(vodkaProfile.FirstLaunchOptions().Count >= 5, "VODKA exposes at least 5 first-launch options");

    // Suspect：data-subdir 布局、SUSPECT_* 环境变量、CLI 参数、游戏内固定键与预编译环境继承。
    var suspectProfile = LauncherPortProfiles.FindById("suspect")!;
    Check(suspectProfile.Storage.DataLayout == "data-subdir"
          && suspectProfile.Storage.SettingsIni is { RelativePath: @"{titleId}\settings.ini" }
          && suspectProfile.FirstLaunchOptions().Count >= 8,
        "Suspect profile uses data-subdir settings.ini layout and exposes first-launch options");
    Check(GameSettingPins.EnvKey(suspectProfile, suspectProfile.FindOption("upscaler")!) == "SUSPECT_UPSCALER"
          && GameSettingPins.EnvKey(suspectProfile, suspectProfile.FindOption("vram_limit")!) == "SUSPECT_CARD_BUDGET_PERCENT"
          && GameSettingPins.EnvKey(suspectProfile, suspectProfile.FindOption("language")!) == "SUSPECT_LANGUAGE",
        "GameSettingPins maps Suspect [picture] options to SUSPECT_* variables");
    string suspectInstall = Path.Combine(portProfileTestRoot, "suspect-install");
    string suspectData = Path.Combine(portProfileTestRoot, "suspect-data");
    Directory.CreateDirectory(suspectInstall);
    Directory.CreateDirectory(Path.Combine(suspectData, "data", "7952987A"));
    var suspectBasePlan = new LaunchPlan
    {
        Exe = Path.Combine(suspectInstall, "suspect-classic.exe"),
        Args = ["run", @"D:\Games\GTA6\game_scarlett_master.exe", "--execute"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SUSPECT_DATA_DIR"] = Path.Combine(suspectData, "data") },
        Workdir = suspectInstall,
    };
    var suspectValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["console"] = "series-s",
        ["streamBudget"] = "4096",
        ["cardBudget"] = "8192",
        ["skipIntro"] = "true",
        ["display_mode"] = "borderless",
        ["prewarmTier"] = "essential",
        ["gamePin.upscaler"] = "dlss-rr",
    };
    var suspectPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        suspectProfile, suspectBasePlan, suspectValues, suspectInstall, suspectData, @"D:\Games\GTA6",
        applySidecars: false);
    Check(suspectPlan.Args.Contains("--console") && suspectPlan.Args.Contains("series-s")
          && suspectPlan.Args.Contains("--stream-budget") && suspectPlan.Args.Contains("4096")
          && suspectPlan.Args.Contains("--card-budget") && suspectPlan.Args.Contains("8192")
          && suspectPlan.Args.Contains("-skipToIIS")
          && suspectPlan.Env.GetValueOrDefault("SUSPECT_DISPLAY_MODE") == "borderless"
          && suspectPlan.Env.GetValueOrDefault("SUSPECT_PREWARM_TIER") == "essential"
          && suspectPlan.Env.GetValueOrDefault("SUSPECT_UPSCALER") == "dlss-rr",
        "Suspect launch profile applies CLI flags, SUSPECT_* env overrides, and pinned [picture] env");
    Check(LauncherPipelineWarmup.IsLarpRepo("DKSus17/Suspect")
          && !LauncherPortRegistry.IsLarpFamily("DKSus17/Suspect")
          && LauncherPipelineWarmup.IsLarpRepo("ClemEsBot1/vodka-continued")
          && LauncherPortRegistry.SaveHomeFor("DKSus17/Suspect") == "Suspect"
          && !LauncherPortRegistry.UsesDirectDataDir("DKSus17/Suspect")
          && LauncherPortRegistry.KnownProcessNames.Contains("suspect-classic", StringComparer.OrdinalIgnoreCase)
          && LauncherPortRegistry.KnownProcessNames.Contains("victory-suspect", StringComparer.OrdinalIgnoreCase),
        "Suspect shares LARP pipeline support but keeps independent launch, saves and process names");

    string vodkaInstall = Path.Combine(portProfileTestRoot, "vodka-real-install");
    string vodkaData = Path.Combine(portProfileTestRoot, "vodka-real-data");
    Directory.CreateDirectory(Path.Combine(vodkaInstall, "streamline"));
    Directory.CreateDirectory(Path.Combine(vodkaInstall, "mfg"));
    Directory.CreateDirectory(Path.Combine(vodkaData, "7952987A"));
    File.WriteAllBytes(Path.Combine(vodkaInstall, "streamline", "sl.interposer.dll"), [0]);
    File.WriteAllBytes(Path.Combine(vodkaInstall, "mfg", "MFGUnlocker.dll"), [0]);
    File.WriteAllText(Path.Combine(vodkaData, "bindings.ini"), "MoveUp = W\n", new UTF8Encoding(false));

    Check(vodkaProfile.SidecarRule is not null && vodkaProfile.SidecarRule.Kind == "mfg",
        $"VODKA profile 带 sidecarRule（kind={vodkaProfile.SidecarRule?.Kind ?? "(null)"}）");
    Check(vodkaProfile.FindOption("useMfgUnlocker")?.SpecialRule == "mfg",
        $"useMfgUnlocker 的 specialRule 指向规则 kind（实际={vodkaProfile.FindOption("useMfgUnlocker")?.SpecialRule ?? "(null)"}）");
    var vodkaBasePlan = new LaunchPlan
    {
        Exe = Path.Combine(vodkaInstall, "vodka.exe"),
        Args = ["run", @"D:\Games\GTA6\game.exe", "--execute"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["LARP_DATA_DIR"] = vodkaData },
        Workdir = vodkaInstall,
    };
    var vodkaValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["allowTearing"] = "false",
        ["dsTriggers"] = "false",
        ["dsHaptics"] = "true",
        ["asyncCompute"] = "false",
        ["ultimateEdition"] = "true",
        ["viceCityPack"] = "true",
        ["skipIntro"] = "true",
        ["useMfgUnlocker"] = "true",
    };
    var vodkaPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaProfile, vodkaBasePlan, vodkaValues, vodkaInstall, vodkaData, @"D:\Games\GTA6",
        new PortThemeContext(IsDark: true, AccentId: "", AccentHex: ""), applySidecars: true);
    Check(vodkaPlan.Args.Contains("--console") && vodkaPlan.Args.Contains("series-s")
          && vodkaPlan.Args.IndexOf("--") > 0 && vodkaPlan.Args[^1] == "-skipToIIS",
        "VODKA emits --console series-s before '-- -skipToIIS' passthrough");
    // 拆成逐条断言：这条以前是一个大 &&，失败时只知道「VODKA 那组全不对」，定位成本高。
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_NO_TEARING") == "1", "VODKA allowTearing=false -> LARP_NO_TEARING=1");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_DS_TRIGGERS") == "0", "VODKA dsTriggers=false -> LARP_DS_TRIGGERS=0");
    Check(!vodkaPlan.Env.ContainsKey("LARP_DS_HAPTICS"), "VODKA dsHaptics=true 走默认值不注入");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_ASYNC_COMPUTE") == "0", "VODKA asyncCompute=false -> LARP_ASYNC_COMPUTE=0");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_OWNED") == "9PN4LLBR8RCH,9PLVSSH8849X", "VODKA LARP_OWNED 逗号拼接");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_OVERLAY_THEME") == "ember", "VODKA theme-sync 映射到 ember");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_MNK_BINDINGS") == Path.Combine(vodkaData, "bindings.ini"),
        "VODKA MNK bindings 指向绑定的 ini");
    Check(vodkaPlan.Env.GetValueOrDefault("LARP_MFG_UNLOCKER") == Path.Combine(vodkaInstall, "mfg", "MFGUnlocker.dll"),
        $"VODKA MFG-Unlocker 指向内置 DLL（实际={vodkaPlan.Env.GetValueOrDefault("LARP_MFG_UNLOCKER") ?? "(缺失)"}）");
    Check(PortIniDocument.Load(Path.Combine(vodkaInstall, "RTX40MFG-UI.ini")).Get("Overlay", "FirstLaunchMenuShown") == "1",
        "VODKA RTX40MFG-UI.ini sidecar 已安装（FirstLaunchMenuShown=1）");

    Check(!vodkaPlan.Env.ContainsKey("LARP_UPSCALER"),
        "VODKA disableUpscalerEnv=false（默认）不注入 LARP_UPSCALER");
    var vodkaRdna4Profiles = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    var vodkaRdna4Fallback = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    Check(LauncherLarpLaunch.EnableUpscalerOffWorkaround(vodkaRdna4Profiles, vodkaRdna4Fallback, "skuza-oss/vodka", vodkaProfile)
          && vodkaRdna4Profiles["skuza-oss/vodka"]["disableUpscalerEnv"] == "true",
        "EnableUpscalerOffWorkaround writes disableUpscalerEnv=true into VODKA profile");
    var vodkaRdna4Plan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaProfile, vodkaBasePlan, vodkaRdna4Profiles["skuza-oss/vodka"],
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vodkaRdna4Plan.Env.GetValueOrDefault("LARP_UPSCALER") == "off",
        "VODKA disableUpscalerEnv=true emits LARP_UPSCALER=off");

    // VODKA DLSS INT8 与 MFG-Unlocker 互斥防崩；XeSS FG 切换至 LARP_XESS_FG。
    var vodkaInt8Values = new Dictionary<string, string>(vodkaValues, StringComparer.OrdinalIgnoreCase)
    {
        ["dlssInt8"] = "auto-precision",
    };
    var vodkaInt8Plan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaProfile, vodkaBasePlan, vodkaInt8Values, vodkaInstall, vodkaData, @"D:\Games\GTA6",
        applySidecars: false);
    Check(vodkaInt8Plan.Env.GetValueOrDefault("LARP_DLSS_INT8") == "auto-precision"
          && vodkaInt8Plan.Env.GetValueOrDefault("LARP_DLSS_INT8_DIR") == Path.Combine(vodkaInstall, "dlss-int8")
          && !vodkaInt8Plan.Env.ContainsKey("LARP_MFG_UNLOCKER"),
        "VODKA DLSS INT8 emits LARP_DLSS_INT8 + DIR and suppresses LARP_MFG_UNLOCKER to avoid crash");

    // 0.8.x 只通过版本级 launchProfile 启用，旧版 VODKA 不自动继承；RDNA 使用独立配置档。
    var vodka08Repo = RepositoryCatalog.Parse("""
    {"repos":[{"repo":"skuza-oss/vodka","versions":[
      {"name":"0.8.1.1","launchProfile":"vodka-08","builds":[
        {"id":"universal","executable":{"assetId":"v081zh","fileName":"vodka.exe","sizeBytes":10}}]}
    ]}]}
    """).Find("skuza-oss/vodka")!;
    var vodka08 = LauncherPortProfiles.ResolveForRepo(vodka08Repo.Repo, vodka08Repo.Versions[0], vodka08Repo)!;
    var vodkaRdna = LauncherPortProfiles.ResolveForRepo("VGLALALA/vodka-rdna")!;
    Check(vodka08.Id == "vodka-08"
          && vodkaRdna.Id == "vodka-rdna"
          && vodkaProfile.FindOption("dlssInt8Fg") is null
          && vodkaPlan.Env.GetValueOrDefault("LARP_SUBRENDER_WORKERS") == "8",
        "VODKA 0.8 profile is selected explicitly while Vodka-RDNA resolves to its dedicated AMD profile");
    Check(vodkaRdna.FindOption("resolution") is { Target: "env", TargetKey: "LARP_RESOLUTION" } rdnaRes
          && rdnaRes.Choices.Count == 15
          && rdnaRes.Choices.Any(c => c.Value == "3440x1440")
          && vodkaRdna.FindOption("fsr_version") is { Target: "ini", Section: "picture", TargetKey: "fsr_version" } rdnaFsr
          && vodkaRdna.FindOption("anti_lag") is { Target: "ini", Section: "picture", TargetKey: "anti_lag" } rdnaAntiLag
          && vodkaRdna.FindOption("upscaler")!.Choices.All(c => c.Value != "dlss")
          && vodkaRdna.FindOption("frame_generator")!.Choices.All(c => c.Value != "dlss")
          && vodkaRdna.FindOption("dlssPreset") is null
          && vodkaRdna.FindOption("useMfgUnlocker") is null
          && vodkaRdna.Storage.Sidecars.Count == 0
          && vodkaRdna.SidecarRule is null
          && GameSettingPins.EnvKey(vodkaRdna, rdnaFsr) == "LARP_FSR_VERSION"
          && GameSettingPins.EnvKey(vodkaRdna, rdnaAntiLag) == "LARP_ANTI_LAG",
        "Vodka-RDNA profile exposes 14 resolutions + AMD options, strips NVIDIA-only controls, and supports pin env mapping");
    var rdnaPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaRdna,
        new LaunchPlan { Args = ["run", "vodka.exe"], Env = { ["LARP_GAME_DIR"] = vodkaData, ["LARP_FSR_PATH"] = vodkaInstall } },
        new Dictionary<string, string>
        {
            ["console"] = "series-x", ["resolution"] = "2560x1440", ["ultrawide"] = "true",
            ["noLetterbox"] = "true", ["pipelineWorkers"] = "6",
        },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(rdnaPlan.Env.GetValueOrDefault("LARP_RESOLUTION") == "2560x1440"
          && rdnaPlan.Env.GetValueOrDefault("LARP_ULTRAWIDE") == "1"
          && rdnaPlan.Env.GetValueOrDefault("LARP_NO_LETTERBOX") == "1"
          && rdnaPlan.Env.GetValueOrDefault("LARP_PIPELINE_WORKERS") == "6"
          && rdnaPlan.Env.GetValueOrDefault("LARP_SKIP_INTRO") == "1"
          && rdnaPlan.Env.GetValueOrDefault("LARP_FSR_PATH") == vodkaInstall
          && !rdnaPlan.Env.ContainsKey("LARP_MFG_UNLOCKER"),
        "Vodka-RDNA launch plan emits LARP_RESOLUTION/ultrawide/letterbox/workers without NVIDIA overrides");
    var picture08 = vodka08.AllOptions().Where(o => o.Target == "ini" && o.Section == "picture").ToArray();
    Check(picture08.Length == 41 && picture08.Select(o => o.TargetKey).Distinct().Count() == 41
          && new[] { "panel_position", "panel_scale", "menu_scale", "overlay_opacity", "perf_alerts" }
              .All(key => picture08.Any(o => o.TargetKey == key && o.DefaultValue == "default")),
        "VODKA 0.8 exposes 41 distinct picture settings with editable overlay defaults");
    var vodka08Default = LauncherPortProfiles.ApplyToLaunchPlan(
        vodka08, vodkaBasePlan, vodkaValues, vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(!vodka08Default.Env.ContainsKey("LARP_SUBRENDER_WORKERS")
          && !vodka08Default.Env.ContainsKey("LARP_DLSS_INT8_FG")
          && vodka08Default.Env.ContainsKey("LARP_MFG_UNLOCKER"),
        "VODKA 0.8 leaves worker selection automatic and skips INT8 FG when INT8 is off");
    var vodka08Int8 = LauncherPortProfiles.ApplyToLaunchPlan(
        vodka08, vodkaBasePlan, vodkaInt8Values, vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vodka08Int8.Env.GetValueOrDefault("LARP_DLSS_INT8_FG") == "1"
          && !vodka08Int8.Env.ContainsKey("LARP_MFG_UNLOCKER"),
        "VODKA 0.8 INT8 provides frame generation without MFG Unlocker");
    var vodka08Custom = new Dictionary<string, string>(vodkaInt8Values)
    {
        ["dlssInt8Fg"] = "false", ["subrenderWorkers"] = "7", ["overlayTheme"] = "ocean",
    };
    var vodka08Manual = LauncherPortProfiles.ApplyToLaunchPlan(
        vodka08, vodkaBasePlan, vodka08Custom, vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vodka08Manual.Env.GetValueOrDefault("LARP_DLSS_INT8_FG") == "0"
          && vodka08Manual.Env.GetValueOrDefault("LARP_SUBRENDER_WORKERS") == "7"
          && vodka08Manual.Env.GetValueOrDefault("LARP_OVERLAY_THEME") == "ocean",
        "VODKA 0.8 supports manual workers, overlay themes and opting out of INT8 FG");

    File.WriteAllText(Path.Combine(vodkaData, "7952987A", "settings.ini"),
        "[picture]\nframe_generator = xess\nframe_generation = 3x\n", new UTF8Encoding(false));
    var vodkaXessPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaProfile, vodkaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["useMfgUnlocker"] = "true" },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vodkaXessPlan.Env.GetValueOrDefault("LARP_XESS_FG") == "3"
          && !vodkaXessPlan.Env.ContainsKey("LARP_MFG_UNLOCKER"),
        "VODKA XeSS frame generation emits LARP_XESS_FG=3 and suppresses MFG-Unlocker");

    // Larp-D 实测：3 节 settings.ini (35+5+80=120)、Low-VRAM 联动、mnkEnabled=false -> LARP_CONTROLS=pad 且不传 LARP_MNK_BINDINGS。
    var larpDProfile = LauncherPortProfiles.FindById("larp-d")!;
    Check(larpDProfile.AllOptions().Count(o => o.Target == "ini" && o.Section == "picture") == 35
          && larpDProfile.AllOptions().Count(o => o.Target == "ini" && o.Section == "hdr") == 5
          && larpDProfile.AllOptions().Count(o => o.Target == "ini" && o.Section == "untested") == 80,
        "Larp-D has exact 35 [picture] + 5 [hdr] + 80 [untested] INI keys");
    var larpDPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        larpDProfile, vodkaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["mnkEnabled"] = "false",
            ["lowVramEnabled"] = "true",
            ["lowVramKeptMib"] = "512",
        },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(larpDPlan.Env.GetValueOrDefault("LARP_CONTROLS") == "pad"
          && !larpDPlan.Env.ContainsKey("LARP_MNK_BINDINGS")
          && larpDPlan.Env.GetValueOrDefault("LARP_KEPT_CAP_MB") == "512"
          && larpDPlan.Env.GetValueOrDefault("LARP_TEX_BLOCK_MB") == "32"
          && larpDPlan.Env.GetValueOrDefault("LARP_LOW_VRAM") == "1"
          && !larpDPlan.Env.ContainsKey("LARP_MFG_UNLOCKER")
          && !larpDPlan.Env.ContainsKey("LARP_OVERLAY_THEME"),
        "Larp-D Low-VRAM group, pad mode, and zero VODKA-only env leakage verified");

    // VIda 严格仅覆盖检查：保留 version.json 约 95 项底层 VICTORY_* 变量不动。
    var vidaProfile = LauncherPortProfiles.FindById("vida")!;
    var vidaBasePlan = new LaunchPlan
    {
        Exe = @"C:\port\vida\victory.exe",
        Args = ["run", @"D:\Games\GTA6\game.exe", "--execute"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VICTORY_POOL_BLOCK_MB"] = "32",
            ["VICTORY_THIN_THREADS"] = "12",
            ["VICTORY_SHADER_OPT"] = "255",
            ["VICTORY_FSR_4K"] = "quality",
        },
        Workdir = @"C:\port\vida",
    };
    var vidaDefaultPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vidaProfile, vidaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        @"C:\port\vida", vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vidaDefaultPlan.Env.Count == 4 && vidaDefaultPlan.Env["VICTORY_POOL_BLOCK_MB"] == "32"
          && vidaDefaultPlan.Env["VICTORY_THIN_THREADS"] == "12" && vidaDefaultPlan.Env["VICTORY_FSR_4K"] == "quality",
        "VIda default values preserve all version.json low-level VICTORY_* env vars untouched");
    var vidaOverridePlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vidaProfile, vidaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["dlssFg"] = "3" },
        @"C:\port\vida", vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vidaOverridePlan.Env["VICTORY_POOL_BLOCK_MB"] == "32"
          && vidaOverridePlan.Env["VICTORY_DLSS_FG_MULT"] == "3"
          && vidaOverridePlan.Env["VICTORY_DLSS_FRAMEGEN"] == "1"
          && vidaOverridePlan.Env["VICTORY_FSR_FRAMEGEN"] == "0",
        "VIda overlay-only override emits DLSS FG vars while preserving version.json env vars");

    // ReVIctory overlay.txt 旁路同步（仅当文件存在时同步，不凭空创建）。
    var revictoryProfile = LauncherPortProfiles.FindById("revictory")!;
    string rvDataDir = Path.Combine(portProfileTestRoot, "revictory-data");
    Directory.CreateDirectory(rvDataDir);
    string rvOverlayPath = Path.Combine(rvDataDir, "overlay.txt");
    _ = LauncherPortProfiles.ApplyToLaunchPlan(
        revictoryProfile, vidaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fsr"] = "balanced" },
        @"C:\port\rv", rvDataDir, @"D:\Games\GTA6", applySidecars: true);
    Check(!File.Exists(rvOverlayPath), "ReVIctory overlay.txt (onlyIfExists=true) is not created when absent");
    File.WriteAllText(rvOverlayPath, "# existing overlay\nfsr_profile=off\nfsr_version=3\n", new UTF8Encoding(false));
    _ = LauncherPortProfiles.ApplyToLaunchPlan(
        revictoryProfile, vidaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fsr"] = "balanced", ["cap"] = "16.667" },
        @"C:\port\rv", rvDataDir, @"D:\Games\GTA6", applySidecars: true);
    var rvOverlayReloaded = PortIniDocument.Load(rvOverlayPath, "=");
    Check(rvOverlayReloaded.Get("", "fsr_profile") == "balanced"
          && rvOverlayReloaded.Get("", "fsr_version") == "4"
          && rvOverlayReloaded.Get("", "frame_interval_ms") == "16.667"
          && File.ReadAllText(rvOverlayPath).Contains("# existing overlay", StringComparison.Ordinal),
        "ReVIctory overlay.txt sync updates existing file losslessly");

    // 5. 全仓库专项适配修复回归断言：larp-upstream / revictory / mandy / larp-d / vodka。
    var larpUpstreamProfile = LauncherPortProfiles.FindById("larp-upstream")!;
    Check(larpUpstreamProfile.FindOption("console") is { CliFlag: "--console", FirstLaunch: true, DefaultValue: "default" },
        "larp-upstream exposes --console (XSX/XSS) option with firstLaunch=true and default=default");
    var luDefaultPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        larpUpstreamProfile, vodkaBasePlan, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(!luDefaultPlan.Args.Contains("--console") && !luDefaultPlan.Env.ContainsKey("LARP_AMD_GLASS_PREPASS"),
        "larp-upstream default values omit --console (preserve F10 choice) and LARP_AMD_GLASS_PREPASS");
    var luOverridePlan = LauncherPortProfiles.ApplyToLaunchPlan(
        larpUpstreamProfile, vodkaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["console"] = "series-s",
            ["amdGlassPrepass"] = "1",
        },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(luOverridePlan.Args.Contains("--console") && luOverridePlan.Args.Contains("series-s")
          && luOverridePlan.Env.GetValueOrDefault("LARP_AMD_GLASS_PREPASS") == "1",
        "larp-upstream emits --console series-s and LARP_AMD_GLASS_PREPASS=1");

    Check(revictoryProfile.FindOption("seriesS") is null
          && revictoryProfile.FindOption("console") is { CliFlag: "--console", DefaultValue: "series-x" },
        "revictory replaces invalid --series-s with binary-verified --console");
    var rvConsolePlan = LauncherPortProfiles.ApplyToLaunchPlan(
        revictoryProfile, vidaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["console"] = "series-s" },
        @"C:\port\rv", rvDataDir, @"D:\Games\GTA6", applySidecars: false);
    Check(rvConsolePlan.Args.Contains("--console") && rvConsolePlan.Args.Contains("series-s")
          && !rvConsolePlan.Args.Contains("--series-s"),
        "revictory emits --console series-s and never invalid --series-s");

    var mandyProfile = LauncherPortProfiles.FindById("mandy")!;
    Check(mandyProfile.FindOption("console") is { CliFlag: "--console", FirstLaunch: true, DefaultValue: "series-x" },
        "mandy exposes binary-verified --console selector");
    var mandyConsolePlan = LauncherPortProfiles.ApplyToLaunchPlan(
        mandyProfile, vidaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["console"] = "series-s" },
        @"C:\port\mandy", rvDataDir, @"D:\Games\GTA6", applySidecars: false);
    Check(mandyConsolePlan.Args.Contains("--console") && mandyConsolePlan.Args.Contains("series-s"),
        "mandy emits --console series-s");

    var larpDExtraPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        larpDProfile, vodkaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cardBudget"] = "8192",
            ["gameLanguage"] = "zh-CN",
        },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(larpDExtraPlan.Args.Contains("--card-budget") && larpDExtraPlan.Args.Contains("8192")
          && larpDExtraPlan.Env.GetValueOrDefault("LARP_GAME_LANGUAGE") == "zh-CN",
        "larp-d emits --card-budget and LARP_GAME_LANGUAGE");

    var vodkaGlassPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        vodkaProfile, vodkaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["amdGlassPrepass"] = "0" },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(vodkaGlassPlan.Env.GetValueOrDefault("LARP_AMD_GLASS_PREPASS") == "0",
        "vodka emits LARP_AMD_GLASS_PREPASS=0 when overridden");

    // 6. checkbox / radio 控件类型与 extends addOptions / removePages / SidecarRule 继承。
    const string ControlKindsProfileJson = """
    {
      "schemaVersion": 1,
      "profiles": [
        {
          "id": "cloud-demo",
          "matchRepos": ["cloud/demo-port"],
          "title": { "zh-CN": "云端演示配置", "zh-Hant": "雲端演示設定", "en": "Cloud Demo", "ja": "クラウドデモ" },
          "pages": [
            {
              "id": "main",
              "title": { "zh-CN": "核心选项", "zh-Hant": "核心選項", "en": "Core", "ja": "コア" },
              "iconGlyph": "\uE7F4",
              "sections": [
                {
                  "id": "sec-main",
                  "title": { "zh-CN": "控件测试", "zh-Hant": "控制項測試", "en": "Controls", "ja": "コントロール" },
                  "options": [
                    {
                      "key": "useStrict",
                      "kind": "checkbox",
                      "label": { "zh-CN": "严格模式", "zh-Hant": "嚴格模式", "en": "Strict Mode", "ja": "厳格モード" },
                      "default": "false",
                      "target": "cli",
                      "cliFlag": "--strict",
                      "emitWhen": "truthy"
                    },
                    {
                      "key": "useHdrFlag",
                      "kind": "checkbox",
                      "label": { "zh-CN": "HDR 标志", "zh-Hant": "HDR 標誌", "en": "HDR Flag", "ja": "HDR フラグ" },
                      "default": "false",
                      "target": "env",
                      "targetKey": "DEMO_HDR",
                      "emitWhen": "truthy",
                      "envTrueValue": "yes",
                      "envFalseValue": "no"
                    },
                    {
                      "key": "consoleRadio",
                      "kind": "radio",
                      "layout": "horizontal",
                      "label": { "zh-CN": "主机型号", "zh-Hant": "主機型號", "en": "Console", "ja": "コンソール" },
                      "default": "series-x",
                      "target": "cli",
                      "cliFlag": "--console",
                      "emitWhen": "nonDefault",
                      "choices": [
                        { "value": "series-x", "label": { "zh-CN": "XSX", "zh-Hant": "XSX", "en": "XSX", "ja": "XSX" } },
                        { "value": "series-s", "label": { "zh-CN": "XSS", "zh-Hant": "XSS", "en": "XSS", "ja": "XSS" } }
                      ]
                    }
                  ]
                }
              ]
            },
            {
              "id": "extra-removable",
              "title": { "zh-CN": "附加页", "zh-Hant": "附加頁", "en": "Extra", "ja": "追加" },
              "sections": [
                {
                  "id": "sec-extra",
                  "title": { "zh-CN": "附加节", "zh-Hant": "附加節", "en": "Extra Sec", "ja": "追加節" },
                  "options": [
                    { "key": "extraNote", "kind": "text", "label": { "zh-CN": "备注", "zh-Hant": "備註", "en": "Note", "ja": "メモ" }, "default": "", "target": "none" }
                  ]
                }
              ]
            }
          ]
        }
      ]
    }
    """;
    var controlCatalog = LauncherPortProfiles.ParseCatalog(ControlKindsProfileJson);
    var cloudDemo = LauncherPortProfiles.FindById("cloud-demo", controlCatalog)!;
    Check(LauncherPortProfiles.IsBooleanKind("checkbox") && LauncherPortProfiles.IsBooleanKind("toggle")
          && cloudDemo.FindOption("consoleRadio")?.Layout == "horizontal",
        "checkbox recognized as boolean kind and radio layout parsed from JSON");
    var controlPlan = LauncherPortProfiles.ApplyToLaunchPlan(
        cloudDemo, vodkaBasePlan,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["useStrict"] = "true",
            ["useHdrFlag"] = "true",
            ["consoleRadio"] = "series-s",
        },
        vodkaInstall, vodkaData, @"D:\Games\GTA6", applySidecars: false);
    Check(controlPlan.Args.Contains("--strict")
          && controlPlan.Args.Contains("--console") && controlPlan.Args.Contains("series-s")
          && controlPlan.Env.GetValueOrDefault("DEMO_HDR") == "yes",
        "checkbox and radio options emit CLI flags and env vars identically to native kinds");

    var addPatchRepo = RepositoryCatalog.Parse("""
    {
      "repos": [
        {
          "repo": "cloud/demo-patched",
          "launchProfile": {
            "extends": "cloud-demo",
            "removePages": ["extra-removable"],
            "addOptions": [
              {
                "pageId": "main",
                "sectionId": "sec-main",
                "position": "start",
                "option": {
                  "key": "injectedFirst",
                  "kind": "text",
                  "label": { "zh-CN": "注入项", "zh-Hant": "注入項", "en": "Injected", "ja": "注入" },
                  "default": "",
                  "target": "env",
                  "targetKey": "DEMO_INJECTED",
                  "emitWhen": "nonEmpty"
                }
              }
            ]
          },
          "versions": [
            {
              "name": "v1",
              "builds": [{ "id": "u", "executable": { "assetId": "a", "fileName": "a.exe", "sizeBytes": 10 } }]
            }
          ]
        }
      ]
    }
    """).Find("cloud/demo-patched")!;
    var patchedDemo = LauncherPortProfiles.ResolveForRepo(addPatchRepo.Repo, controlCatalog, null, addPatchRepo);
    Check(patchedDemo is not null
          && patchedDemo.Pages.Count == 1
          && patchedDemo.Pages[0].Sections[0].Options[0].Key == "injectedFirst",
        "extends patch supports removePages and addOptions(position=start)");

    // 7. 云端 launch-profiles.json 条件同步、磁盘持久化、ETag 304、哈希去重、404/超时/畸形回退、升级基线覆盖。
    string cloudCacheDir = Path.Combine(portProfileTestRoot, "cloud-profiles-cache");
    Directory.CreateDirectory(cloudCacheDir);
    try
    {
        LauncherPortProfiles.ResetCatalogStateForTesting(cloudCacheDir);
        Check(LauncherPortProfiles.BuiltInProfiles.Count == builtIn.Count,
            "initial state loads all embedded profiles when cloud cache absent");

        int cloudUpdatedEvents = 0;
        EventHandler onCloudUpdated = (_, _) => cloudUpdatedEvents++;
        EventHandler brokenObserver = (_, _) => throw new InvalidOperationException("observer failure");
        LauncherPortProfiles.CloudCatalogUpdated += brokenObserver;
        LauncherPortProfiles.CloudCatalogUpdated += onCloudUpdated;
        try
        {
            int serverMode = 0;
            string? capturedIfNoneMatch = null;
            using var mockClient = new HttpClient(new FixtureHttpHandler(async (req, ct) =>
            {
                capturedIfNoneMatch = req.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
                if (serverMode == 0)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(ControlKindsProfileJson, Encoding.UTF8, "application/json"),
                    };
                    resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1-cloud\"");
                    return resp;
                }
                if (serverMode == 1)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.NotModified);
                    resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1-cloud\"");
                    return resp;
                }
                if (serverMode == 2)
                {
                    // Same body without ETag -> ContentHash deduplicates.
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(ControlKindsProfileJson, Encoding.UTF8, "application/json"),
                    };
                }
                if (serverMode == 3)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
                }
                if (serverMode == 4)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent("{ invalid json", Encoding.UTF8, "application/json"),
                    };
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }));

            var r1 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            Check(r1.Updated && !r1.NotModified && !r1.UsedFallback && r1.ProfileCount == 1
                  && cloudUpdatedEvents == 1
                  && LauncherPortProfiles.ResolveForRepo("cloud/demo-port") is { Id: "cloud-demo" },
                "cloud 200 OK hot-swaps BuiltInProfiles, fires CloudCatalogUpdated, and writes cache");

            // Simulate process restart reading from persisted cloud cache.
            LauncherPortProfiles.ResetCatalogStateForTesting(cloudCacheDir);
            Check(LauncherPortProfiles.ResolveForRepo("cloud/demo-port") is { Id: "cloud-demo" },
                "persisted launch-profiles-cache.json loads immediately on next startup");

            serverMode = 1;
            var r2 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            Check(!r2.Updated && r2.NotModified && !r2.UsedFallback && capturedIfNoneMatch == "\"v1-cloud\"",
                "conditional GET sends persisted ETag via If-None-Match and handles 304 Not Modified");

            serverMode = 2;
            var r3 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            Check(!r3.Updated && r3.NotModified && !r3.UsedFallback && cloudUpdatedEvents == 1,
                "identical 200 OK body deduplicates via SHA-256 ContentHash without spurious reload");

            serverMode = 3;
            var r4 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            Check(!r4.Updated && r4.UsedFallback && LauncherPortProfiles.ResolveForRepo("cloud/demo-port") is { Id: "cloud-demo" },
                "404 falls back cleanly without clobbering active cached profiles");

            serverMode = 4;
            var r5 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            Check(!r5.Updated && r5.UsedFallback && LauncherPortProfiles.ResolveForRepo("cloud/demo-port") is { Id: "cloud-demo" },
                "malformed cloud JSON falls back cleanly without clobbering active profiles");

            serverMode = 5;
            var r6 = await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                mockClient, CancellationToken.None, TimeSpan.FromMilliseconds(120), "https://test.local/launch-profiles.json");
            Check(!r6.Updated && r6.UsedFallback && r6.Error == "请求超时",
                "short timeout falls back cleanly");

            using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            bool callerCanceled = false;
            try
            {
                await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
                    mockClient, callerCts.Token, TimeSpan.FromSeconds(4), "https://test.local/launch-profiles.json");
            }
            catch (OperationCanceledException)
            {
                callerCanceled = true;
            }
            Check(callerCanceled, "explicit caller cancellation propagates OperationCanceledException");

            // Simulate newer launcher version with changed bundledHash -> stale cache must not shadow embedded JSON.
            string metaPath = Path.Combine(cloudCacheDir, "launch-profiles-cache.meta.json");
            File.WriteAllText(metaPath, """{"etag":"\"old\"","contentHash":"abc","bundledHash":"OUTDATED_BUNDLED_HASH"}""", new UTF8Encoding(false));
            LauncherPortProfiles.ResetCatalogStateForTesting(cloudCacheDir);
            Check(LauncherPortProfiles.BuiltInProfiles.Count == builtIn.Count
                  && LauncherPortProfiles.ResolveForRepo("cloud/demo-port") is null
                  && LauncherPortProfiles.ResolveForRepo("skuza-oss/vodka") is { Id: "vodka" },
                "stale cloud cache from older bundledHash never shadows newer embedded launch-profiles.json");
        }
        finally
        {
            LauncherPortProfiles.CloudCatalogUpdated -= brokenObserver;
            LauncherPortProfiles.CloudCatalogUpdated -= onCloudUpdated;
        }
    }
    finally
    {
        LauncherPortProfiles.ResetCatalogStateForTesting(null);
    }
}
finally
{
    try { if (Directory.Exists(portProfileTestRoot)) Directory.Delete(portProfileTestRoot, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

// -----------------------------------------------------------------------------
// LauncherCrashReporter：PII/密钥脱敏、<=32KB 硬上限、原子队列、旧文件清理与 HTTP 202/400/503/回退上报
// -----------------------------------------------------------------------------
string crashTestRoot = Path.Combine(removalRoot, "crash-reporter-checks");
string crashQueuePrimary = Path.Combine(crashTestRoot, "logs-queue");
string crashQueueRuntime = Path.Combine(crashTestRoot, "runtime-queue");
Directory.CreateDirectory(crashQueuePrimary);
Directory.CreateDirectory(crashQueueRuntime);
try
{
    // 1. PII & secret redaction.
    string dirtyText =
        @"Crash at C:\Users\Alice Smith\AppData\Local\LauncherVI\app\x.dll " +
        @"game=D:\SecretGames\GTAVI\game.exe " +
        "Authorization: Bearer abcdef1234567890 " +
        "jwt=eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ1c2VyIjoiYWxpY2UifQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c " +
        "Cookie: session=my_secret_cookie_val\n" +
        "apiKey=super_secret_key_99 password=hunter22 alice@example.com";
    string redacted = LauncherCrashReporter.Redact(dirtyText, [@"D:\SecretGames\GTAVI"]);
    Check(!redacted.Contains("Alice Smith", StringComparison.OrdinalIgnoreCase)
          && !redacted.Contains("SecretGames", StringComparison.OrdinalIgnoreCase)
          && !redacted.Contains("abcdef1234567890", StringComparison.Ordinal)
          && !redacted.Contains("SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", StringComparison.Ordinal)
          && !redacted.Contains("my_secret_cookie_val", StringComparison.Ordinal)
          && !redacted.Contains("super_secret_key_99", StringComparison.Ordinal)
          && !redacted.Contains("hunter22", StringComparison.Ordinal)
          && !redacted.Contains("alice@example.com", StringComparison.Ordinal)
          && redacted.Contains(@"C:\Users\<redacted>", StringComparison.Ordinal)
          && redacted.Contains("<redacted-dir>", StringComparison.Ordinal),
        "LauncherCrashReporter.Redact strips Windows usernames, private game dirs, Bearer/JWT/Cookie/apiKey/password/email");

    // 2. Hard 32 KB payload cap even with massive multi-byte Unicode input.
    string hugeChunk = new string('崩', 25_000) + "\n" + new string('X', 30_000);
    byte[] boundedPayload = LauncherCrashReporter.BuildSanitizedPayloadBytes(
        appVersion: "0.3.3.1",
        osVersion: "Microsoft Windows NT 10.0.22631.0",
        locale: "zh-CN",
        selectedRepo: "skuza-oss/vodka",
        source: "xaml",
        exceptionType: "System.InvalidOperationException",
        message: hugeChunk,
        stackTrace: hugeChunk,
        logTail: hugeChunk,
        updateHelperLog: hugeChunk,
        wasRollback: true,
        rollbackFromVersion: "0.3.3.1",
        rollbackToVersion: "0.3.2.0",
        timestampUtc: DateTimeOffset.UtcNow);
    Check(boundedPayload.Length <= LauncherCrashReporter.MaxPayloadBytes,
        $"LauncherCrashReporter payload must stay <= 32 KB (actual={boundedPayload.Length} bytes)");
    using (JsonDocument doc = JsonDocument.Parse(boundedPayload))
    {
        JsonElement rootEl = doc.RootElement;
        Check(rootEl.GetProperty("appVersion").GetString() == "0.3.3.1"
              && rootEl.GetProperty("exceptionType").GetString() == "System.InvalidOperationException"
              && rootEl.GetProperty("source").GetString() == "xaml"
              && rootEl.GetProperty("wasRollback").GetBoolean()
              && rootEl.GetProperty("rollbackFromVersion").GetString() == "0.3.3.1"
              && rootEl.GetProperty("rollbackToVersion").GetString() == "0.3.2.0",
            "LauncherCrashReporter serialized JSON fields match server contract");
    }

    // 3. Queue write + 10-file cap + >7 days pruning.
    string fakeLauncherLog = Path.Combine(crashTestRoot, "launcher.log");
    File.WriteAllLines(fakeLauncherLog, Enumerable.Range(1, 80).Select(i => $"2026-12-12 06:00:{i:00}.000 [INFO ] [test] C:\\Users\\Bob\\line-{i}"));
    string staleFile = Path.Combine(crashQueuePrimary, "pending-crash-20250101000000000-stale001.json");
    File.WriteAllText(staleFile, """{"appVersion":"0.3.0.0","exceptionType":"Stale"}""");
    File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddDays(-9));

    for (int i = 0; i < 12; i++)
    {
        string? written = LauncherCrashReporter.WriteCrashReceipt(
            appVersion: "0.3.3.1",
            source: "xaml",
            exception: new InvalidOperationException($"Boom #{i} at C:\\Users\\Bob\\secret.txt"),
            selectedRepo: "skuza-oss/vodka",
            locale: "zh-CN",
            launcherLogPath: fakeLauncherLog,
            queueDirectory: crashQueuePrimary,
            timestampUtc: DateTimeOffset.UtcNow.AddSeconds(i));
        Check(written is not null && File.Exists(written), $"WriteCrashReceipt #{i} wrote queued file");
        File.SetLastWriteTimeUtc(written!, DateTime.UtcNow.AddSeconds(-100 + i));
    }
    string[] remainingAfterCap = Directory.GetFiles(crashQueuePrimary, "pending-crash-*.json");
    Check(!File.Exists(staleFile) && remainingAfterCap.Length == LauncherCrashReporter.MaxQueuedFiles,
        $"crash queue prunes >7d files and caps at {LauncherCrashReporter.MaxQueuedFiles} (got {remainingAfterCap.Length})");
    string sampleReceiptJson = File.ReadAllText(remainingAfterCap[0]);
    Check(!sampleReceiptJson.Contains("\\Bob\\", StringComparison.OrdinalIgnoreCase)
          && sampleReceiptJson.Contains("<redacted>", StringComparison.Ordinal),
        "queued crash receipt redacts both exception message and launcher.log tail");

    // 4. HTTP 202 upload + delete across BOTH primary and runtime queues, 400 permanent delete, 503 retain + vix fallback.
    foreach (string f in remainingAfterCap) File.Delete(f);
    string q1 = LauncherCrashReporter.WriteCrashReceipt("0.3.3.1", "xaml",
        exception: new InvalidOperationException("primary-202"), queueDirectory: crashQueuePrimary)!;
    string q2 = LauncherCrashReporter.WriteCrashReceipt("0.3.3.1", "update-rollback",
        exceptionTypeOverride: "PostUpdateAutoRollback", messageOverride: "runtime-fallback",
        wasRollback: true, rollbackFromVersion: "0.3.3.1", rollbackToVersion: "0.3.2.0",
        queueDirectory: crashQueueRuntime)!;

    Uri epPrimary = new("https://vi.invalid/api/launcher/crash-report");
    Uri epFallback = new("https://vix.invalid/api/launcher/crash-report");
    var hitUris = new List<Uri>();
    using (var mockHandler = new FixtureHttpHandler(async (req, ct) =>
    {
        hitUris.Add(req.RequestUri!);
        string body = await req.Content!.ReadAsStringAsync(ct);
        Check(req.Method == HttpMethod.Post
              && req.Content.Headers.ContentType?.MediaType == "application/json"
              && req.Content.Headers.ContentEncoding.Count == 0,
            "crash upload sends uncompressed POST application/json");
        if (body.Contains("runtime-fallback", StringComparison.Ordinal) && req.RequestUri == epPrimary)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        return new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent("""{"ok":true,"fingerprint":"a1b2c3d4e5f6","count":1}""", Encoding.UTF8, "application/json")
        };
    }))
    using (var mockClient = new HttpClient(mockHandler))
    {
        CrashFlushResult flushOk = await LauncherCrashReporter.FlushPendingReportsAsync(
            [crashQueuePrimary, crashQueueRuntime], [epPrimary, epFallback], mockClient);
        Check(flushOk.Uploaded == 2 && flushOk.Discarded == 0 && flushOk.Retained == 0
              && !File.Exists(q1) && !File.Exists(q2)
              && flushOk.Fingerprints.Count == 2 && hitUris.Contains(epFallback),
            "FlushPendingReportsAsync scans both queues, falls back to vix on 503, and deletes files on HTTP 202");
    }

    // 400 permanent reject deletes file; 503 on all endpoints retains file for retry.
    string q400 = LauncherCrashReporter.WriteCrashReceipt("0.3.3.1", "appdomain",
        exception: new ArgumentException("bad-schema"), queueDirectory: crashQueuePrimary)!;
    string q503 = LauncherCrashReporter.WriteCrashReceipt("0.3.3.1", "appdomain",
        exception: new IOException("server-down"), queueDirectory: crashQueueRuntime)!;
    using (var rejectRetryHandler = new FixtureHttpHandler(async (req, ct) =>
    {
        string body = await req.Content!.ReadAsStringAsync(ct);
        if (body.Contains("bad-schema", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
    }))
    using (var rejectRetryClient = new HttpClient(rejectRetryHandler))
    {
        CrashFlushResult flushMixed = await LauncherCrashReporter.FlushPendingReportsAsync(
            [crashQueuePrimary, crashQueueRuntime], [epPrimary, epFallback], rejectRetryClient);
        Check(flushMixed.Uploaded == 0 && flushMixed.Discarded == 1 && flushMixed.Retained == 1
              && !File.Exists(q400) && File.Exists(q503),
            "FlushPendingReportsAsync deletes 4xx permanent rejects and retains 5xx failures for retry");
    }

    // Env override check.
    string? prevEnvUrl = Environment.GetEnvironmentVariable(LauncherCrashReporter.EndpointOverrideEnvVar);
    try
    {
        Environment.SetEnvironmentVariable(LauncherCrashReporter.EndpointOverrideEnvVar, "http://127.0.0.1:18999/api/launcher/crash-report");
        IReadOnlyList<Uri> resolved = LauncherCrashReporter.ResolveEndpoints();
        Check(resolved.Count == 1 && resolved[0].AbsoluteUri == "http://127.0.0.1:18999/api/launcher/crash-report",
            "LAUNCHER_VI_CRASH_REPORT_URL overrides default crash-report endpoints");
    }
    finally
    {
        Environment.SetEnvironmentVariable(LauncherCrashReporter.EndpointOverrideEnvVar, prevEnvUrl);
    }
}
finally
{
    try { if (Directory.Exists(crashTestRoot)) Directory.Delete(crashTestRoot, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

// ---- LEONIDA 画面参数映射（无配置档的 leonida 家族端口走这条） -----------------------
// 这份映射与 mandy 配置档的 renderScale/upscale 档位是同一件事的两份实现，已经漂移过一次
// （这里曾把 balanced 写成 0.6，配置档是 DLSS 官方的 0.58）。现在映射表搬到
// LauncherLaunchMerge 的纯函数里，每个档位都钉住；谁改了一边，这里先红。
Check(LauncherLaunchMerge.LeonidaOutput("1440") == "2560x1440", "1440 档映射到 2560x1440");
Check(LauncherLaunchMerge.LeonidaOutput("1080to1440") == "2560x1440", "1080to1440 档映射到 2560x1440");
Check(LauncherLaunchMerge.LeonidaOutput("4k") == "3840x2160", "4k 档映射到 3840x2160");
Check(LauncherLaunchMerge.LeonidaOutput("1920x1080") == "1920x1080", "显式分辨率原样透传");
Check(LauncherLaunchMerge.LeonidaOutput("weird") == string.Empty, "未知档位不生成 LEONIDA_OUTPUT");

Check(LauncherLaunchMerge.LeonidaRenderScale("quality", "1440") == "0.6667", "quality 渲染比例 0.6667");
Check(LauncherLaunchMerge.LeonidaRenderScale("balanced", "1440") == "0.58",
    "balanced 渲染比例 0.58（与 mandy 配置档一致，曾漂移成 0.6）");
Check(LauncherLaunchMerge.LeonidaRenderScale("performance", "1440") == "0.5", "performance 渲染比例 0.5");
Check(LauncherLaunchMerge.LeonidaRenderScale("ultraperformance", "1440") == "0.3333",
    "ultraperformance 渲染比例 0.3333");
Check(LauncherLaunchMerge.LeonidaRenderScale("dlaa", "1440") == "1", "DLAA 渲染比例 1");
Check(LauncherLaunchMerge.LeonidaRenderScale("off", "1080to1440") == "0.75",
    "1080to1440 + 关闭超分时渲染比例 0.75");
Check(LauncherLaunchMerge.LeonidaRenderScale("off", "1440") == string.Empty, "普通档位关闭超分时不设渲染比例");
Check(LauncherLaunchMerge.LeonidaRenderScale("auto", "1440") == string.Empty, "未知超分档位不设渲染比例");

Check(LauncherLaunchMerge.LeonidaFpsCap(1000) == "0" && LauncherLaunchMerge.LeonidaFpsCap(0) == "0",
    "fps 0/1000 表示不封顶");
Check(LauncherLaunchMerge.LeonidaFpsCap(120) == "120", "fps 上限传递");

Check(LauncherLaunchMerge.LeonidaTearing("off") == "1", "VSync=off 映射到允许撕裂");
Check(LauncherLaunchMerge.LeonidaTearing("on") == "0", "VSync=on 映射到禁止撕裂");
Check(LauncherLaunchMerge.LeonidaTearing("adaptive") is null, "其它 VSync 值不设置撕裂开关");

Check(LauncherLaunchMerge.LeonidaRayTracingEnabled("high"), "光追非关闭时打开硬件光追");
Check(!LauncherLaunchMerge.LeonidaRayTracingEnabled("off"), "光追关闭时不打开");
Check(!LauncherLaunchMerge.LeonidaRayTracingEnabled(string.Empty), "光追空值时不打开");

// ---- 端口 registry：四张表合并后不能丢项 -------------------------------------------
// 这四张表以前分散在四个文件里，新增端口要同时命中才算「完整支持」。
// 合并时最容易出的事故是漏项——而且不会报错，只是某个功能静默失效。
Check(LauncherPortRegistry.KnownProcessNames.Length == 23, "端口进程名表 23 项");
Check(LauncherPortRegistry.KnownProcessNames.Contains("victory-amd"), "进程名表包含 victory-amd");
Check(LauncherPortRegistry.KnownProcessNames.Contains("foxhound"), "进程名表保留 foxhound");
Check(LauncherPortRegistry.KnownProcessNames.Contains("suspect-classic"), "进程名表包含 suspect-classic");
Check(LauncherPortRegistry.KnownProcessNames.Contains("victory-suspect"), "进程名表包含 victory-suspect");
Check(LauncherPortRegistry.KnownProcessNames.Contains("vodka-continued"), "进程名表包含 vodka-continued");
Check(LauncherPortRegistry.KnownProcessNames.Contains("tequila"), "进程名表包含 tequila");
Check(LauncherPortRegistry.KnownProcessNames.Contains("clancy"), "进程名表包含 clancy");
Check(LauncherPortRegistry.KnownProcessNames.Contains("beer"), "进程名表包含 beer");
Check(LauncherPortRegistry.KnownProcessNames.Contains("coroq-engine"), "进程名表包含 coroq-engine");
Check(LauncherPortRegistry.KnownProcessNames.Contains("yukibare"), "进程名表包含 yukibare");
Check(LauncherPortRegistry.KnownProcessNames.Contains("game_scarlett_master"), "进程名表保留 game_scarlett_master");
Check(LauncherPortRegistry.KnownSaveHomes.Length == 14, "存档 home 表 14 项");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("enginehook"), "存档 home 表包含 enginehook");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("KLBF Lab"), "存档 home 表保留带空格的 KLBF Lab");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("Suspect"), "存档 home 表包含 Suspect");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("beer"), "存档 home 表包含 beer");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("Coroq"), "存档 home 表包含 Coroq");
Check(LauncherPortRegistry.KnownSaveHomes.Contains("yukibare"), "存档 home 表包含 yukibare");

Check(LauncherPortRegistry.IsLarpFamily("gamingwithhomie/larp"), "larp 家族：gamingwithhomie/larp");
Check(LauncherPortRegistry.IsLarpFamily("skuza-oss/vodka"), "larp 家族：vodka");
Check(LauncherPortRegistry.IsLarpFamily("Decbuan/Larp-D"), "larp 家族：Larp-D");
Check(LauncherPortRegistry.IsLarpFamily("recklessfish/CNF-Larp"), "larp 家族：CNF-Larp");
Check(LauncherPortRegistry.IsLarpFamily("MishuMocha/LarpSandwich"), "larp 家族：LarpSandwich");
Check(LauncherPortRegistry.IsLarpFamily("recompdev/tequila"), "larp 家族：tequila");
Check(!LauncherPortRegistry.IsLarpFamily("Zelbrad/VIda"), "非 larp 家族：VIda");
Check(!LauncherPortRegistry.IsLarpFamily("Beer-XOF/Beer") && LauncherPortRegistry.UsesLarpPipeline("Beer-XOF/Beer"),
    "Beer 独立环境变量前缀但复用 larp 管线检测");

Check(LauncherPortRegistry.SaveHomeFor("gamingwithhomie/larp") == "larp", "larp 仓库落在 larp home");
Check(LauncherPortRegistry.SaveHomeFor("Decbuan/Larp-D") == "larp", "Larp-D 落在 larp home");
Check(LauncherPortRegistry.SaveHomeFor("recompdev/tequila") == "larp", "tequila 落在 larp home");
Check(LauncherPortRegistry.SaveHomeFor("Beer-XOF/Beer") == "beer", "Beer 落在 beer home");
Check(LauncherPortRegistry.SaveHomeFor("EternalEXE/coroq") == "Coroq", "Coroq 落在 Coroq home");
Check(LauncherPortRegistry.SaveHomeFor("naixue2233/yukibare") == "yukibare", "yukibare 落在 yukibare home");
Check(LauncherPortRegistry.SaveHomeFor("RedLightDOWN/VIvidia") == "victory", "VIvidia 落在 victory home");
Check(LauncherPortRegistry.SaveHomeFor("some/mandy") == "leonida", "mandy 落在 leonida home");
Check(LauncherPortRegistry.SaveHomeFor("unknown/repo") == string.Empty, "未知仓库没有 home 提示");
Check(LauncherPortRegistry.UsesDirectDataDir("gamingwithhomie/larp"), "larp 直接用 <dataDir>/<titleId>");
Check(LauncherPortRegistry.UsesDirectDataDir("Beer-XOF/Beer"), "Beer 直接用 <dataDir>/<titleId>");
Check(LauncherPortRegistry.UsesDirectDataDir("EternalEXE/coroq"), "Coroq 直接用 <dataDir>/<titleId>");
Check(!LauncherPortRegistry.UsesDirectDataDir("Zelbrad/VIda"), "victory 家族不套用直接布局");

Check(LauncherPortRegistry.HeadlessCandidates.Length == 6, "无窗口入口表 6 项");
Check(LauncherPortRegistry.HeadlessCandidates.Any(c => c.Relative == "victory.exe"), "无窗口入口表保留 victory.exe");
Check(LauncherPortRegistry.HeadlessCandidates.Any(c => c.Relative == "XSEmu.exe"), "无窗口入口表保留 XSEmu.exe");

// ---- 设置收根（步 1）：读新位置、回退旧位置 ------------------------------------------
// 外观与连接设置要搬到 DataDir 下。步 1 只改读：新位置存在就用新的，否则回退旧的；
// 写入位置不动，所以这一步不碰任何用户数据。
{
    Directory.CreateDirectory(root);
    string legacyAppearance = Path.Combine(root, "legacy-appearance.json");
    File.WriteAllText(legacyAppearance, "{}");

    Check(LauncherSettingsPaths.ForRead("appearance.json", "C:/override", () => legacyAppearance) == legacyAppearance,
        "环境变量覆盖时不做新位置回退（隔离运行不能被搬到真实目录）");

    Check(LauncherSettingsPaths.ForRead("appearance.json", null, () => legacyAppearance) == legacyAppearance,
        "新位置缺失时回退旧位置");

    string currentAppearance = LauncherSettingsPaths.Current("appearance.json");
    Directory.CreateDirectory(Path.GetDirectoryName(currentAppearance)!);
    File.WriteAllText(currentAppearance, "{}");
    Check(LauncherSettingsPaths.ForRead("appearance.json", null, () => legacyAppearance) == currentAppearance,
        "新位置存在时优先读新位置");

    Check(LauncherSettingsPaths.Current("connection.json") == Path.Combine(LauncherPaths.DataDir, "connection.json"),
        "统一位置就在数据目录下");
}

// ---- 设置收根（步 2）：迁移器的状态机与留档 ------------------------------------------
// 这段搬的是用户文件，所以每一条「失败时怎么办」都要有断言。
{
    string migRoot = Path.Combine(root, "mig");
    string migData = Path.Combine(migRoot, "data");
    string migLegacy = Path.Combine(migRoot, "legacy");
    Directory.CreateDirectory(migData);
    Directory.CreateDirectory(migLegacy);

    // 全新用户：没有旧文件，直接写状态、不搬东西。
    var first = SettingsLayoutMigrator.EnsureCurrentLayout(migData, migLegacy);
    Check(first.Moved.Count == 0 && first.KeptStale.Count == 0, "全新用户不搬任何文件");
    Check(File.Exists(Path.Combine(migData, "migration-state.json")), "全新用户写入迁移状态");
    var again = SettingsLayoutMigrator.EnsureCurrentLayout(migData, migLegacy);
    Check(again.Moved.Count == 0, "状态已是目标版本时是 no-op");

    // 旧存在、新不存在：搬到新位置，旧文件改名留档。
    string migData2 = Path.Combine(migRoot, "data2");
    string migLegacy2 = Path.Combine(migRoot, "legacy2");
    Directory.CreateDirectory(migData2);
    Directory.CreateDirectory(migLegacy2);
    File.WriteAllText(Path.Combine(migLegacy2, "appearance.json"), "{\"theme\":1}");
    var moved = SettingsLayoutMigrator.EnsureCurrentLayout(migData2, migLegacy2);
    Check(moved.Moved.Contains("appearance.json"), "旧文件被搬到新位置");
    Check(File.Exists(Path.Combine(migData2, "appearance.json")), "新位置有文件");
    Check(!File.Exists(Path.Combine(migLegacy2, "appearance.json")), "旧位置的原文件已改名");
    Check(Directory.GetFiles(migLegacy2, "appearance.json.stale-*").Length == 1, "旧文件留档为 .stale-*");

    // 两边都在：新位置权威，旧文件改名留档，不覆盖。
    string migData3 = Path.Combine(migRoot, "data3");
    string migLegacy3 = Path.Combine(migRoot, "legacy3");
    Directory.CreateDirectory(migData3);
    Directory.CreateDirectory(migLegacy3);
    File.WriteAllText(Path.Combine(migData3, "connection.json"), "{\"keep\":true}");
    File.WriteAllText(Path.Combine(migLegacy3, "connection.json"), "{\"keep\":false}");
    var both = SettingsLayoutMigrator.EnsureCurrentLayout(migData3, migLegacy3);
    Check(both.KeptStale.Contains("connection.json"), "两边都存在时记为 keptStale");
    Check(File.ReadAllText(Path.Combine(migData3, "connection.json")).Contains("true"), "新位置内容未被旧文件覆盖");
    Check(Directory.GetFiles(migLegacy3, "connection.json.stale-*").Length == 1, "旧文件同样留档");

    // 旧文件损坏：这一份不搬、其它照常、状态仍然写。
    string migData4 = Path.Combine(migRoot, "data4");
    string migLegacy4 = Path.Combine(migRoot, "legacy4");
    Directory.CreateDirectory(migData4);
    Directory.CreateDirectory(migLegacy4);
    File.WriteAllText(Path.Combine(migLegacy4, "appearance.json"), "{ not json");
    File.WriteAllText(Path.Combine(migLegacy4, "dashboard-cards.json"), "{\"ok\":1}");
    var broken = SettingsLayoutMigrator.EnsureCurrentLayout(migData4, migLegacy4);
    Check(broken.KeptStale.Contains("appearance.json"), "损坏的旧文件不搬");
    Check(broken.Moved.Contains("dashboard-cards.json"), "同批其它文件照常搬");
    Check(File.Exists(Path.Combine(migData4, "migration-state.json")), "损坏文件不阻止状态写入");

    // 状态文件损坏：视为未迁移，重跑（幂等）。
    string migData5 = Path.Combine(migRoot, "data5");
    string migLegacy5 = Path.Combine(migRoot, "legacy5");
    Directory.CreateDirectory(migData5);
    Directory.CreateDirectory(migLegacy5);
    File.WriteAllText(Path.Combine(migData5, "migration-state.json"), "{ broken");
    File.WriteAllText(Path.Combine(migLegacy5, "appearance.json"), "{\"theme\":2}");
    var recovered = SettingsLayoutMigrator.EnsureCurrentLayout(migData5, migLegacy5);
    Check(recovered.Moved.Contains("appearance.json"), "状态文件损坏时重跑迁移");
}

// ---- .bak 回退链：新用户也有退路 ----------------------------------------------------
// 迁移只对存量用户有意义；新用户第一次装就是新布局，唯一的退路是每次保存滚动出来的 .bak。
{
    const string bakFile = "appearance.json";
    string bakCurrent = LauncherSettingsPaths.Current(bakFile);
    string bakCopy = LauncherSettingsPaths.Backup(bakFile);
    if (File.Exists(bakCurrent)) File.Delete(bakCurrent);
    if (File.Exists(bakCopy)) File.Delete(bakCopy);

    LauncherSettingsPaths.RollBeforeWrite(bakFile);
    Check(!File.Exists(bakCopy), "没有现有文件时不产生备份");

    Directory.CreateDirectory(Path.GetDirectoryName(bakCurrent)!);
    File.WriteAllText(bakCurrent, "{\"v\":1}");
    LauncherSettingsPaths.RollBeforeWrite(bakFile);
    Check(File.Exists(bakCopy) && File.ReadAllText(bakCopy).Contains("v"),
        "写前把现有文件滚进 .bak");

    File.Delete(bakCurrent);
    Check(LauncherSettingsPaths.ForRead(bakFile, null, () => "legacy") == bakCopy,
        "current 缺失时回退 .bak");

    File.Delete(bakCopy);
    Check(LauncherSettingsPaths.ForRead(bakFile, null, () => "legacy") == "legacy",
        "current 与 .bak 都没有时回退旧位置");

    File.WriteAllText(bakCurrent, "{\"v\":2}");
    Check(LauncherSettingsPaths.ForRead(bakFile, "override", () => "legacy") == "legacy",
        "环境变量覆盖时仍然优先（隔离运行不受 .bak 影响）");

    Func<string, bool> validJson = path =>
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    };
    File.WriteAllText(bakCopy, "{\"v\":3}");
    File.WriteAllText(bakCurrent, "{ broken");
    Check(LauncherSettingsPaths.ForRead(bakFile, null, () => "legacy", validJson) == bakCopy,
        "损坏的 current 会回退到可解析的 .bak");
    LauncherSettingsPaths.RollBeforeWrite(bakFile, validJson);
    Check(File.ReadAllText(bakCopy).Contains("\"v\":3"),
        "损坏的 current 不会覆盖可用的 .bak");
    File.Delete(bakCurrent);
}

// 迁移状态文件要记下旧根：人工排查时能直接找到旧文件在哪。
{
    string stateData = Path.Combine(root, "state-with-legacy", "data");
    string stateLegacy = Path.Combine(root, "state-with-legacy", "legacy");
    Directory.CreateDirectory(stateData);
    Directory.CreateDirectory(stateLegacy);
    SettingsLayoutMigrator.EnsureCurrentLayout(stateData, stateLegacy);
    string statePath = Path.Combine(stateData, "migration-state.json");
    Check(File.Exists(statePath) && File.ReadAllText(statePath).Contains("legacyRoot"),
        "迁移状态记录 legacyRoot（手动回退的凭证）");
}

// ---- Mod 合并与冲突（阶段 0 冻结 + 阶段 1 依赖/冲突） --------------------------------
// 合并逻辑从 LauncherPluginHost 抽到 LauncherModMerge 才可测；这里先冻结原有行为
// （参数整串去重、环境覆盖），再覆盖新加的依赖/冲突校验。
{
    var defA = new ModDefinition { Id = "a", Name = "A" };
    var defB = new ModDefinition { Id = "b", Name = "B", DependsOn = ["a"] };
    var defC = new ModDefinition { Id = "c", Name = "C", ConflictsWith = ["a"] };

    // 冻结：没有 ActiveMods 的贡献直接应用；参数整串去重、环境覆盖/新增。
    var plan = new LaunchPlan { Exe = "x.exe", Args = ["--base"], Env = new(StringComparer.Ordinal) { ["A"] = "1" } };
    var plain = new ModContribution();
    plain.Arguments.Add("--base");
    plain.Arguments.Add("--extra");
    plain.Environment["A"] = "2";
    plain.Environment["B"] = "new";
    var merged = LauncherModMerge.Apply(plan, [new LauncherModMerge.Contribution("p1", plain, [defA])]);
    Check(merged.Applied.Count == 1 && merged.Refusals.Count == 0, "没有 ActiveMods 的贡献直接应用");
    Check(plan.Args.Count(a => a == "--base") == 1, "参数按整串去重");
    Check(plan.Args.Contains("--extra"), "新参数被追加");
    Check(plan.Env["A"] == "2" && plan.Env["B"] == "new", "环境变量覆盖与新增");

    // 依赖满足 → 通过。
    var okContribution = new ModContribution();
    okContribution.ActiveMods.Add("a");
    okContribution.ActiveMods.Add("b");
    var okResult = LauncherModMerge.Apply(new LaunchPlan(), [new LauncherModMerge.Contribution("p2", okContribution, [defA, defB])]);
    Check(okResult.Applied.Count == 1, "依赖满足时整份应用");

    // 缺依赖 → 整份拒绝，原因进备注。
    var missing = new ModContribution();
    missing.ActiveMods.Add("b");
    var missingResult = LauncherModMerge.Apply(new LaunchPlan(), [new LauncherModMerge.Contribution("p3", missing, [defA, defB])]);
    Check(missingResult.Refusals.Count == 1 && missingResult.Applied.Count == 0, "缺依赖时整份拒绝（不应用一半）");
    Check(missingResult.Notes.Any(note => note.Contains("需要")), "缺依赖原因写进启动备注");

    // 冲突对 → 拒绝。
    var clash = new ModContribution();
    clash.ActiveMods.Add("a");
    clash.ActiveMods.Add("c");
    var clashResult = LauncherModMerge.Apply(new LaunchPlan(), [new LauncherModMerge.Contribution("p4", clash, [defA, defC])]);
    Check(clashResult.Refusals.Count == 1 && clashResult.Applied.Count == 0, "互相冲突的两个 Mod 整份拒绝");

    // 加载了未声明的 Mod → 拒绝（插件两处说法不一致）。
    var unknown = new ModContribution();
    unknown.ActiveMods.Add("nope");
    var unknownResult = LauncherModMerge.Apply(new LaunchPlan(), [new LauncherModMerge.Contribution("p5", unknown, [])]);
    Check(unknownResult.Refusals.Count == 1, "加载未声明 Mod 被拒绝");

    // 被拒绝的贡献不能污染 plan。
    var polluted = new LaunchPlan { Exe = "x.exe" };
    var bad = new ModContribution();
    bad.ActiveMods.Add("nope");
    bad.Arguments.Add("--should-not-appear");
    LauncherModMerge.Apply(polluted, [new LauncherModMerge.Contribution("p6", bad, [])]);
    Check(!polluted.Args.Contains("--should-not-appear"), "被拒绝的贡献不写入任何参数");
    foreach (bool reverse in new[] { false, true })
    {
        var target = new LaunchPlan();
        LauncherModMerge.Contribution[] inputs =
        [
            new("broken", new() { Arguments = { "--partial", null! } }, []),
            new("duplicate", new() { ActiveMods = { defA.Id } }, [defA, defA]),
            new("files", new() { Files = { null! }, Arguments = { "--bad" } }, []),
            new("good", new() { Arguments = { "--healthy" } }, [])
        ];
        if (reverse) Array.Reverse(inputs);
        var isolatedMerge = LauncherModMerge.Apply(target, inputs);
        Check(isolatedMerge.Refusals.Count == 3 && isolatedMerge.Applied.Count == 1
            && target.Args.SequenceEqual(["--healthy"]), $"invalid mod isolated before merge reverse={reverse}");
    }
}

// ---- Mod 文件操作：备份与还原（阶段 2） --------------------------------------------
// Copy 以前是 overwrite:true，卸载后玩家的原文件就永久变成 Mod 版本了。
{
    string gameDir = Path.Combine(root, "mod-files-game");
    string pluginDir = Path.Combine(root, "mod-files-plugin");
    Directory.CreateDirectory(gameDir);
    Directory.CreateDirectory(pluginDir);
    string target = Path.Combine(gameDir, "settings.ini");
    string source = Path.Combine(pluginDir, "settings.ini");
    File.WriteAllText(target, "original");
    File.WriteAllText(source, "modded");

    var copy = new ModFileAction
    {
        Kind = ModFileActionKind.Copy,
        SourcePath = source,
        RelativeTarget = "settings.ini",
    };
    string err = LauncherModFiles.Apply(gameDir, copy, pluginDir, null);
    Check(err.Length == 0, "覆盖复制成功");
    Check(File.ReadAllText(target) == "modded", "目标变成 mod 内容");
    Check(File.Exists(LauncherModFiles.BackupPathFor(target)), "首次覆盖产生 .pre-mod 备份");
    Check(File.ReadAllText(LauncherModFiles.BackupPathFor(target)) == "original", "备份保存的是原文件内容");

    File.WriteAllText(source, "modded2");
    LauncherModFiles.Apply(gameDir, copy, pluginDir, null);
    Check(File.ReadAllText(LauncherModFiles.BackupPathFor(target)) == "original",
        "二次覆盖不覆盖备份（备份永远是原件）");

    var restore = new ModFileAction { Kind = ModFileActionKind.Restore, RelativeTarget = "settings.ini" };
    string restoreErr = LauncherModFiles.Apply(gameDir, restore, pluginDir, null);
    Check(restoreErr.Length == 0 && File.ReadAllText(target) == "original", "Restore 还原原文件");
    Check(!File.Exists(LauncherModFiles.BackupPathFor(target)), "还原后删除备份");

    string noBackup = LauncherModFiles.Apply(gameDir,
        new ModFileAction { Kind = ModFileActionKind.Restore, RelativeTarget = "nope.ini" });
    Check(noBackup.Length > 0, "没有备份时 Restore 返回错误");

    string escape = LauncherModFiles.Apply(gameDir,
        new ModFileAction { Kind = ModFileActionKind.Copy, SourcePath = source, RelativeTarget = "../escape.ini" },
        pluginDir, null);
    Check(escape.Contains("拒绝"), "越界写入仍被拒绝");

    string outside = LauncherModFiles.Apply(gameDir,
        new ModFileAction { Kind = ModFileActionKind.Copy, SourcePath = target, RelativeTarget = "x.ini" },
        pluginDir, null);
    Check(outside.Contains("拒绝"), "插件目录之外的复制源仍被拒绝");
}

// ---- Mod 参数冲突检测（阶段 3） ----------------------------------------------------
// argv 顺序不改（端口怎么解析我们不知道），但两个 Mod 给同一个开关设了不同值时要让玩家看见。
{
    Check(LauncherModMerge.SwitchNameOf("--res") == "--res", "识别 --name");
    Check(LauncherModMerge.SwitchNameOf("-n") == "-n", "识别 -n");
    Check(LauncherModMerge.SwitchNameOf("--res=1440") == "--res", "识别 --name=value");
    Check(LauncherModMerge.SwitchNameOf("1440") is null, "裸值不算开关");

    ModContribution ContributionWith(params string[] args)
    {
        var contribution = new ModContribution();
        foreach (string arg in args)
            contribution.Arguments.Add(arg);
        return contribution;
    }

    var plan = new LaunchPlan { Exe = "x.exe" };
    var result = LauncherModMerge.Apply(plan,
    [
        new LauncherModMerge.Contribution("p1", ContributionWith("--res=1080"), []),
        new LauncherModMerge.Contribution("p2", ContributionWith("--res=1440"), []),
    ]);
    Check(result.Notes.Any(note => note.Contains("--res") && note.Contains("取值不同")),
        "同开关不同值给出冲突提示");
    Check(plan.Args.Count(arg => arg.StartsWith("--res", StringComparison.Ordinal)) == 2,
        "argv 顺序与数量不被改写");

    var quiet = LauncherModMerge.Apply(new LaunchPlan(),
    [
        new LauncherModMerge.Contribution("p1", ContributionWith("--res=1080"), []),
        new LauncherModMerge.Contribution("p2", ContributionWith("--vsync=0"), []),
    ]);
    Check(!quiet.Notes.Any(note => note.Contains("取值不同")), "不同开关不提示");

    var same = LauncherModMerge.Apply(new LaunchPlan(),
    [
        new LauncherModMerge.Contribution("p1", ContributionWith("--res=1080"), []),
        new LauncherModMerge.Contribution("p2", ContributionWith("--res=1080"), []),
    ]);
    Check(!same.Notes.Any(note => note.Contains("取值不同")), "相同取值不提示（整串去重先命中）");
}

// ---- 启动参数「三源合并」的优先级策略 ---------------------------------------------
Check(LauncherLaunchMerge.AppliesContractPresets(hasPortProfile: false, overrideGameSettings: true),
    "没有配置档且玩家开启覆盖时，才叠加契约预设");
Check(!LauncherLaunchMerge.AppliesContractPresets(hasPortProfile: true, overrideGameSettings: true),
    "有配置档时不叠加契约预设（避免同一设置被推两次）");
Check(!LauncherLaunchMerge.AppliesContractPresets(hasPortProfile: false, overrideGameSettings: false),
    "玩家关掉覆盖时不叠加契约预设");
Check(LauncherLaunchMerge.ExtraIdForFramegenType("dlss") == "streamline"
      && LauncherLaunchMerge.ExtraIdForFramegenType("fsr") == "fsr"
      && LauncherLaunchMerge.ExtraIdForFramegenType("fsr4") == "fsr"
      && LauncherLaunchMerge.ExtraIdForFramegenType("auto") is null,
    "classic DLSS frame generation checks Streamline while FSR retains its runtime mapping");
Check(LauncherLaunchMerge.ProtectedEnvKeysFor(supportsSet: true, ["FOO", "BAR"]) is null,
    "端口接受 --set 时不需要环境变量保护");
var protectedKeys = LauncherLaunchMerge.ProtectedEnvKeysFor(supportsSet: false, ["foo", "BAR"]);
Check(protectedKeys is not null && protectedKeys.Contains("Foo") && protectedKeys.Contains("bar"),
    "不支持 --set 时按大小写不敏感保护 --set 键");
Check(LauncherLaunchMerge.ProtectedEnvKeysFor(supportsSet: false, []) is null,
    "没有 --set 时不产生空保护集");
Check(LauncherLaunchMerge.DescribePrecedence().StartsWith("端口配置档"),
    "优先级说明可读（端口配置档在最前）");

// ---- 启动参数「三源合并」的优先级 -------------------------------------------------
// version.json 的契约 / adapters.json / launch-profiles.json 三方会给同一环境变量赋值。
// 现在的行为是：配置档（玩家在设置页选的值）覆盖契约，但契约里「玩家显式启用的 --set」
// 通过 protectedEnvKeys 反过来被保护。这条优先级之前只写在代码里，没有测试盯着；
// 这里用内置真实配置档（vodka）把它冻结下来，改合成顺序的改动必须让这几条跟着动。
{
    PortLaunchProfile? vodka = LauncherPortProfiles.BuiltInProfiles
        .FirstOrDefault(profile => string.Equals(profile.Id, "vodka", StringComparison.OrdinalIgnoreCase));
    Check(vodka is not null, "内置配置档包含 vodka");

    if (vodka is not null)
    {
        string mergeRoot = Path.Combine(Path.GetTempPath(), "launcher-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mergeRoot);
        try
        {
            LaunchPlan BasePlan() => new()
            {
                Exe = "darner.exe",
                Workdir = mergeRoot,
                Args = ["--res", "1920x1080"],
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["LARP_VSYNC"] = "contract-value",
                },
                Notes = [],
            };

            var playerValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["vsync"] = "true",
            };

            LaunchPlan merged = LauncherPortProfiles.ApplyToLaunchPlan(vodka, BasePlan(), playerValues,
                mergeRoot, mergeRoot, mergeRoot, theme: null, applySidecars: false);
            bool overridden = merged.Env.TryGetValue("LARP_VSYNC", out string? mergedValue)
                              && mergedValue != "contract-value";
            Check(overridden, "配置档 env 覆盖契约 env");
            if (!overridden)
                Console.Error.WriteLine($"  契约值仍是 {merged.Env.GetValueOrDefault("LARP_VSYNC") ?? "(缺失)"}");

            LaunchPlan guarded = LauncherPortProfiles.ApplyToLaunchPlan(vodka, BasePlan(), playerValues,
                mergeRoot, mergeRoot, mergeRoot, theme: null, applySidecars: false,
                protectedEnvKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LARP_VSYNC" });
            bool protectedValue = guarded.Env.TryGetValue("LARP_VSYNC", out string? guardedValue)
                                  && guardedValue == "contract-value";
            Check(protectedValue, "protectedEnvKeys 保护契约值不被配置档覆盖");
            if (!protectedValue)
                Console.Error.WriteLine($"  受保护键被改成 {guarded.Env.GetValueOrDefault("LARP_VSYNC") ?? "(缺失)"}");

            Check(merged.Args.Count >= 2 && merged.Args[0] == "--res",
                "配置档合成后保留契约 argv 前缀");
            Check(merged.Exe == "darner.exe" && merged.Workdir == mergeRoot,
                "配置档合成不改 exe 与工作目录");
        }
        finally
        {
            try { Directory.Delete(mergeRoot, recursive: true); } catch { }
        }
    }
}

// ---- 启动契约本地快照：目录裁掉 / 仓库下架 / 目录不可用时，已装版本仍能启动且仍在列表里 ----
await CheckRepositoryContractsAsync();

async Task CheckRepositoryContractsAsync()
{
    const string Sha = "59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b";
    static string VersionNode(string name, string arg, string? sha = null) => $$"""
        {
          "name": "{{name}}",
          "builds": [ { "id": "universal", "executable": { "assetId": "{{name}}-exe", "fileName": "x.exe",
            "sizeBytes": 10, "sha256": "{{sha ?? Sha}}", "entryPoint": "x.exe" } } ],
          "launch": { "workingDirectory": "{installDir}", "executable": "{installDir}/x.exe", "arguments": ["{{arg}}"] }
        }
        """;
    static string RepoJson(string repo, params string[] versions) => $$"""
        { "repo": "{{repo}}", "gpuVendor": "Nvidia", "title": { "zh-CN": "测试仓库" },
          "versions": [ {{string.Join(",", versions)}} ] }
        """;
    static string CatalogOf(params string[] repos) => "[" + string.Join(",", repos) + "]";
    static bool IsBoth(string repo, string version) =>
        repo == "owner/keep" && (version == "v1" || version == "v2");
    static ILookup<string, InstalledBuild> InstalledOf(params InstalledBuild[] records) =>
        records.ToLookup(record => record.Repo, StringComparer.OrdinalIgnoreCase);
    static InstalledBuild MatchingBuild(string repo, string version, string sha = Sha, string buildId = "universal") => new()
    {
        Repo = repo, Version = version, BuildId = buildId, Directory = "/installed/" + version,
        FileName = "x.exe", SizeBytes = 10, Sha256 = sha,
    };

    string liveAll = CatalogOf(RepoJson("owner/keep", VersionNode("v1", "--old"), VersionNode("v2", "--new")));
    var bothInstalled = InstalledOf(MatchingBuild("owner/keep", "v1"), MatchingBuild("owner/keep", "v2"));
    var entries = LauncherRepositoryContractCache.Refresh([], RepositoryCatalog.Parse(liveAll), bothInstalled);
    Check(entries.Count == 2, "快照只保存本机已装的版本（两个都装了）");

    const string previewJson = """
        { "repo":"stellarrstudio/kelvaroq", "previewOnly":true, "versions":[],
          "icon":"https://vi.ramirinko.top/assets/repo-icons/kelvaroq.png",
          "title":{"en":"Kelvaroq"}, "description":{"zh-CN":"内测中 · kelvaroq.eu"},
          "launchProfile":{"id":"ignored"} }
        """;
    var previewCatalog = RepositoryCatalog.Parse(CatalogOf(previewJson, previewJson,
        RepoJson("owner/empty"), RepoJson("owner/broken", "{}"),
        """{ "repo":"owner/string", "previewOnly":"true", "versions":[] }""",
        """{ "repo":"owner/number", "previewOnly":1, "versions":[] }""",
        """{ "repo":"owner/false", "previewOnly":false, "versions":[] }""",
        """{ "repo":"owner/missing", "previewOnly":true }""",
        """{ "repo":"owner/null", "previewOnly":true, "versions":null }""",
        """{ "repo":"owner/damaged", "previewOnly":true, "versions":[{}] }""",
        $$"""{ "repo":"owner/invalid", "previewOnly":true, "versions":[{{VersionNode("v1", "--x")}}] }"""));
    Check(previewCatalog.Previews is [{ Repo: "stellarrstudio/kelvaroq", Versions.Count: 0, LaunchProfileJson: null } preview]
        && preview.Title("en") == "Kelvaroq" && preview.Description("zh-CN").Contains("kelvaroq.eu")
        && preview.Icon == "https://vi.ramirinko.top/assets/repo-icons/kelvaroq.png",
        "严格布尔预告只接受原始空数组，去重且只保留展示信息");
    Check(previewCatalog.Repositories.Count == 0 && !previewCatalog.Builds().Any()
        && previewCatalog.Find("stellarrstudio/kelvaroq") is null,
        "预告、普通空仓库、损坏条目和携带构建的预告均不能选版或安装");
    var previewMerged = LauncherRepositoryContractCache.Merge(previewCatalog, entries, IsBoth);
    Check(previewMerged.Previews.Count == 1 && previewMerged.Repositories is [{ Repo: "owner/keep" }]
        && previewMerged.Builds().All(item => item.Version.Retired),
        "合并其他仓库的本地快照时保留独立预告");
    var demoted = RepositoryCatalog.Parse(CatalogOf(previewJson.Replace("stellarrstudio/kelvaroq", "owner/keep")));
    var installedBeforePreview = LauncherRepositoryContractCache.Merge(demoted, entries, IsBoth);
    Check(installedBeforePreview.Previews.Count == 0 &&
        installedBeforePreview.Find("owner/keep")?.Versions is [{ Retired: true }, { Retired: true }],
        "同名预告不遮住已安装的退役仓库");
    Check(LauncherRepositoryContractCache.Refresh([], demoted, bothInstalled).Count == 0,
        "预告不产生离线契约");
    var released = RepositoryCatalog.Parse(CatalogOf(previewJson,
        RepoJson("StellarrStudio/Kelvaroq", VersionNode("v1", "--x"))));
    Check(released.Previews.Count == 0 && released.Builds().Count() == 1,
        "上线后的有效仓库优先于同名预告");

    var onlyV2 = LauncherRepositoryContractCache.Refresh([], RepositoryCatalog.Parse(liveAll),
        InstalledOf(MatchingBuild("owner/keep", "v2")));
    Check(onlyV2.Count == 1 && onlyV2[0].Version == "v2", "未安装的版本不进快照");

    // 线上裁掉 v1：v1 从快照补回、标已下架；v2 仍以线上为准。
    var trimmed = RepositoryCatalog.Parse($$"""
        [{"repo":"owner/keep","gpuVendor":"Nvidia","recommendedFor":["nvidia"],
          "versions":[{{VersionNode("v2", "--newer")}}]}]
        """);
    var refreshedTrimmed = LauncherRepositoryContractCache.Refresh(entries, trimmed, bothInstalled);
    var mergedTrimmed = LauncherRepositoryContractCache.Merge(trimmed, refreshedTrimmed, IsBoth);
    var keepRepo = mergedTrimmed.Find("owner/keep");
    Check(RepositoryRecommendations.Select(mergedTrimmed.Repositories, ["nvidia"]).Contains("owner/keep"),
        "合并已下架版本保留当前目录的推荐");
    var restoredV1 = keepRepo?.Versions.FirstOrDefault(version => version.Name == "v1");
    var liveV2 = keepRepo?.Versions.FirstOrDefault(version => version.Name == "v2");
    Check(restoredV1 is { Retired: true } && restoredV1.Launch.Arguments.SequenceEqual(["--old"]),
        "被目录裁掉的已装版本从快照补回，契约原样保留并标已下架");
    Check(liveV2 is { Retired: false } && liveV2.Launch.Arguments.SequenceEqual(["--newer"]),
        "仓库还在线上的版本使用线上最新契约，不标已下架");
    Check(refreshedTrimmed.Single(entry => entry.Version == "v2").Item.ToJsonString().Contains("--newer", StringComparison.Ordinal)
          && refreshedTrimmed.Single(entry => entry.Version == "v1").Item.ToJsonString().Contains("--old", StringComparison.Ordinal),
        "线上有改动就刷新快照，线上没有的版本保留旧快照");

    // 同名版本重新打包：线上构建与已装登记不再匹配时，不能用新契约覆盖旧包的快照。
    const string RepackedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    string liveRepacked = CatalogOf(RepoJson("owner/keep",
        VersionNode("v1", "--repacked", RepackedSha), VersionNode("v2", "--newer")));
    var refreshedRepacked = LauncherRepositoryContractCache.Refresh(entries, RepositoryCatalog.Parse(liveRepacked), bothInstalled);
    Check(refreshedRepacked.Single(entry => entry.Version == "v1").Item.ToJsonString().Contains("--old", StringComparison.Ordinal)
          && refreshedRepacked.Single(entry => entry.Version == "v1").Item.ToJsonString().Contains(Sha, StringComparison.Ordinal),
        "同名版本重新打包不覆盖已装构建的旧快照");

    // 整个仓库被删：仓库仍在列表里，标题等仓库信息来自快照。
    var otherLive = RepositoryCatalog.Parse(CatalogOf(RepoJson("owner/other", VersionNode("o1", "--o"))));
    var wholeGone = LauncherRepositoryContractCache.Merge(otherLive, entries, IsBoth);
    var goneRepo = wholeGone.Find("owner/keep");
    Check(wholeGone.Repositories.Count == 2 && goneRepo is not null
          && goneRepo.Versions.Count == 2 && goneRepo.Versions.All(version => version.Retired)
          && goneRepo.Title("zh-CN") == "测试仓库",
        "整个仓库从目录消失后，已装版本仍在仓库列表里（标题与契约都在）");
    Check(wholeGone.Find("owner/other") is { Versions.Count: 1 } other && !other.Versions[0].Retired,
        "补回下架仓库不影响线上其它仓库");

    // 本机已卸载：不再补回。
    var pickerRows = mergedTrimmed.Repositories.ToList();
    LauncherRepositoryContractCache.PruneUninstalledVersions(pickerRows, (_, _) => false);
    Check(pickerRows.Single().Versions.Single() == liveV2 && keepRepo!.Versions.Count == 2,
        "选择器立即移除已卸载的下架版本，保留未安装的在线版本且不改原目录");
    pickerRows = wholeGone.Repositories.ToList();
    LauncherRepositoryContractCache.PruneUninstalledVersions(pickerRows, (_, version) => version == "v2");
    Check(pickerRows.Single(repo => repo.Repo == "owner/keep").Versions.Single().Name == "v2",
        "整仓已下架时只移除卸载的目标版本");
    LauncherRepositoryContractCache.PruneUninstalledVersions(pickerRows, (_, _) => false);
    Check(pickerRows.Single().Repo == "owner/other", "最后一个下架版本卸载后不留下空仓库");

    var uninstalled = LauncherRepositoryContractCache.Merge(otherLive, entries, (_, _) => false);
    Check(uninstalled.Repositories.Count == 1 && uninstalled.Find("owner/keep") is null,
        "本机已卸载的版本不会被快照补回");

    Check(LauncherRepositoryInstall.PickVersion(keepRepo!, "v3") is null
          && LauncherRepositoryInstall.PickVersion(keepRepo!, "v1") is null
          && LauncherRepositoryInstall.PickBuild(restoredV1!).Build is null,
        "明确目标缺失或已下架不能换版或取下载构建");
    Check(LauncherRepositoryInstall.PickVersion(keepRepo!, "V2") == liveV2
          && LauncherRepositoryInstall.PickVersion(keepRepo!, null) == liveV2,
        "明确目标大小写兼容，自动选择只考虑在线版本");

    byte[] payload = new byte[10];
    string installJson = CatalogOf(previewJson, RepoJson("owner/first", VersionNode("v1", "--first"), VersionNode("v2", "--next")))
        .Replace(Sha, Convert.ToHexString(SHA256.HashData(payload)))
        .Replace("\"gpuVendor\"", "\"futureRepo\":true,\"gpuVendor\"")
        .Replace("\"launch\"", "\"futureVersion\":42,\"launch\"");
    int downloads = 0;
    bool unchanged = false;
    using var installClient = new HttpClient(new FixtureHttpHandler((request, _) =>
    {
        if (request.RequestUri!.AbsolutePath == "/catalog")
            return Task.FromResult(unchanged ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(installJson) });
        downloads++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }));
    var installer = new RepositoryDownloader(installClient, "https://fixture.test", "https://fixture.test/catalog");
    var fresh = await installer.FetchCatalogAsync(CancellationToken.None, allowOffline: false);
    var deniedPreview = await LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, fresh, new LauncherSettings(), installer,
        "stellarrstudio/kelvaroq", null, null, null, CancellationToken.None);
    Check(fresh.Previews.Count == 1 && deniedPreview.Failure == RepositoryInstallFailure.NoRepository && downloads == 0,
        "首次拉取保留预告，直接指定预告仓库不能自动选版或下载");
    Task<RepositoryInstallResult> Install(RepositoryCatalog catalog, string version) =>
        LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, catalog, new LauncherSettings(), installer, "owner/first", version,
            null, null, CancellationToken.None);
    Check((await Install(fresh, "v3")).Failure == RepositoryInstallFailure.NoVersion && downloads == 0,
        "显式选择已消失的版本不发下载请求");
    var first = await Install(fresh, "v1");
    var cold = LauncherRepositoryContractCache.LoadOffline();
    Check(first.Ok && downloads == 1 && cold?.Find("owner/first")?.Versions.Single() is { Retired: true } local
          && local.Launch.Arguments.SequenceEqual(["--first"]) && local.ContractSource is { } raw
          && raw.Repository["futureRepo"]?.GetValue<bool>() == true && raw.Version["futureVersion"]?.GetValue<int>() == 42,
        "首装无需再次刷新即可离线启动，未知仓库与版本字段均保留");
    Check((await Install(cold!, "v1")).Failure == RepositoryInstallFailure.NoVersion && downloads == 1,
        "离线目录仅用于启动，不能重装已下架版本");
    Task<InstalledBuild?> Local(string wanted) => LauncherRepositoryInstall.FindVerifiedLocalAsync(
        cold, new LauncherSettings(), "owner/first", wanted, CancellationToken.None);
    Check((await Local("v1"))?.Directory == first.Build!.Directory && await Local("v2") is null && downloads == 1,
        "离线切换明确指定的本地已装版本，无下载且不换版");
    LauncherInstalledBuilds.Record(new InstalledBuild
    {
        Repo = "owner/first", Version = "v1", BuildId = "adopt", Source = "adopt",
        Directory = Path.Combine(Path.GetTempPath(), "missing-adoption-" + Guid.NewGuid().ToString("N")),
        FileName = "missing.exe", SizeBytes = first.Build.SizeBytes, Sha256 = first.Build.Sha256,
    });
    Check((await Local("v1"))?.Directory == first.Build.Directory,
        "a damaged adopted record does not hide a verified official build of the same version");
    LauncherInstalledBuilds.Forget("owner/first", "v1", "adopt");
    string external = Path.Combine(Path.GetTempPath(), "adopt-switch-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(external);
    string importedExe = Path.Combine(external, "port.exe");
    try
    {
        File.WriteAllBytes(importedExe, payload);
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "owner/first", Version = "v3", BuildId = "adopt", Source = "adopt",
            Directory = external, FileName = "port.exe", SizeBytes = payload.Length, Sha256 = first.Build!.Sha256,
        });
        Check((await Local("v3"))?.Directory == external && (await Local("v1"))?.Directory == first.Build.Directory
            && (await Local("v3"))?.Source == "adopt" && downloads == 1,
            "可离线切回外部纳管目录且不重复下载");
        File.WriteAllBytes(importedExe, Enumerable.Repeat((byte)1, payload.Length).ToArray());
        Check(await Local("v3") is null, "同尺寸替换的外部入口不能复用");
    }
    finally
    {
        LauncherInstalledBuilds.Forget("owner/first", "v3", "adopt");
        File.Delete(importedExe);
        Directory.Delete(external);
    }

    string firstExe = Path.Combine(first.Build!.Directory, first.Build.FileName);
    File.WriteAllBytes(firstExe, Enumerable.Repeat((byte)1, payload.Length).ToArray());
    Check(await Local("v1") is null, "本地同尺寸文件 SHA-256 不符时禁止复用");
    File.WriteAllBytes(firstExe, payload);
    var pulled = LauncherRepositoryContractCache.Apply(RepositoryCatalog.Parse("[]"));
    Check(pulled.Find("owner/first")?.Versions.Single() is { Retired: true },
        "首次安装后立即整仓下架也能补回");

    // 全空白摘要既不是空（未声明），也不是有效 SHA-256，不能绕过校验。
    string blankSha = new string(' ', 64);
    var blankCatalog = RepositoryCatalog.Parse(CatalogOf(
        RepoJson("owner/blank", VersionNode("v1", "--blank", blankSha))));
    var blankBuild = blankCatalog.Find("owner/blank")!.Versions.Single().Builds.Single();
    Check(blankBuild.Asset.Sha256.Length == 0, "全空白 SHA-256 在解析时被清空");
    var blankSettings = new LauncherSettings();
    string blankDir = blankSettings.RepoDirFor("owner/blank", "v1", "universal");
    string blankExe = Path.Combine(blankDir, "x.exe");
    try
    {
        Directory.CreateDirectory(blankDir);
        File.WriteAllBytes(blankExe, payload);
        Check(!await RepositoryDownloader.MatchesAsync(blankExe, blankSha, CancellationToken.None),
            "全空白摘要不能跳过哈希校验");
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "owner/blank", Version = "v1", BuildId = "universal", Directory = blankDir,
            FileName = "x.exe", SizeBytes = payload.Length, Sha256 = blankSha,
        });
        Check(await LauncherRepositoryInstall.FindVerifiedLocalAsync(blankCatalog, blankSettings, "owner/blank", "v1",
                  CancellationToken.None) is null,
            "全空白摘要不能通过退役版本的本地复用校验");
    }
    finally
    {
        LauncherInstalledBuilds.Forget("owner/blank", "v1", "universal");
        try { Directory.Delete(blankDir, recursive: true); } catch { }
    }

    // 已登记、没有快照的旧安装。304 和无 ETag 的同内容响应均须自愈。
    foreach (bool notModified in new[] { true, false })
    {
        File.Delete(LauncherRepositoryContractCache.StoreFile);
        unchanged = notModified;
        fresh.Etag = notModified ? "\"first\"" : null;
        var same = await installer.RefreshCatalogIfChangedAsync(fresh, CancellationToken.None);
        Check(same.Catalog?.Previews.Count == 1 && LauncherRepositoryContractCache.LoadOffline()?.Previews.Count == 0,
            $"预告在 {(notModified ? "304" : "同哈希")} 时保留在内存，离线快照不含预告");
        Check(same.NotModified && ReferenceEquals(same.Catalog, fresh)
              && LauncherRepositoryContractCache.LoadOffline()?.Find("owner/first")?.Versions.Single().Name == "v1",
            $"旧安装在 {(notModified ? "304" : "同哈希")} 时补存快照");
    }
    if (OperatingSystem.IsWindows())
    {
        using var locked = File.Open(LauncherRepositoryContractCache.StoreFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        var failedInstall = await Install(fresh, "v2");
        Check(failedInstall.Failure == RepositoryInstallFailure.Registration
              && !LauncherInstalledBuilds.IsVersionInstalled("owner/first", "v2")
              && LauncherRepositoryContractCache.LoadOffline()?.Find("owner/first")?.Versions.Single().Name == "v1",
            "快照无法原子替换时不登记新构建，已有快照可用");
    }
    LauncherInstalledBuilds.Forget("owner/first", "v1", "universal");

    // 端到端：真实已装记录 + 成功拉取落盘快照 + 目录不可用时 FetchCatalogAsync 改用快照。
    string cacheRoot = Path.Combine(Path.GetTempPath(), "launchervi-contract-cache-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(cacheRoot);
    try
    {
        File.WriteAllBytes(Path.Combine(cacheRoot, "x.exe"), new byte[10]);
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "owner/keep", Version = "v1", BuildId = "universal",
            Directory = cacheRoot, FileName = "x.exe", SizeBytes = 10, Sha256 = Sha,
        });
        var firstFetch = LauncherRepositoryContractCache.Apply(RepositoryCatalog.Parse(liveAll));
        Check(firstFetch.Find("owner/keep")?.Versions.All(version => !version.Retired) == true
              && File.Exists(LauncherRepositoryContractCache.StoreFile),
            "成功拉取目录后为已装版本落盘契约快照");

        using var offlineClient = new HttpClient(new FixtureHttpHandler((_, _) =>
            throw new HttpRequestException("Offline fixture")));
        var dead = new RepositoryDownloader(offlineClient, "https://fixture.test", "https://fixture.test/catalog");
        bool checkFailed = false;
        try { await dead.FetchCatalogAsync(CancellationToken.None, allowOffline: false); }
        catch (HttpRequestException) { checkFailed = true; }
        Check(checkFailed, "检查更新需要在线目录，不能用本地快照覆盖上一次成功结果");
        var offline = await dead.FetchCatalogAsync(CancellationToken.None);
        var offlineV1 = offline.Find("owner/keep")?.Versions.SingleOrDefault();
        Check(offlineV1 is { Name: "v1", Retired: true } && offlineV1.Launch.Arguments.SequenceEqual(["--old"]),
            "目录不可用时已装版本用本地快照照常有契约、照常在列表里");

        using var stalledClient = new HttpClient(new FixtureHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new DownloadRetryChecks.StalledBody() })))
            { Timeout = Timeout.InfiniteTimeSpan };
        var stalled = new RepositoryDownloader(stalledClient, catalogUrl: "https://fixture.test/catalog");
        var deadline = TimeSpan.FromMilliseconds(150);
        var guard = TimeSpan.FromSeconds(3);
        var cached = await stalled.FetchCatalogAsync(CancellationToken.None, timeout: deadline).WaitAsync(guard);
        Check(cached.Find("owner/keep")?.Versions.SingleOrDefault()?.Name == "v1",
            "收到响应头后正文停滞，目录请求限时回退到已装快照");
        bool timedOut = false;
        try { await stalled.FetchCatalogAsync(CancellationToken.None, allowOffline: false, timeout: deadline).WaitAsync(guard); }
        catch (TaskCanceledException) { timedOut = true; }
        Check(timedOut, "必须在线的目录查询超时后返回可重试的失败");
        using var caller = new CancellationTokenSource();
        var pending = stalled.FetchCatalogAsync(caller.Token);
        caller.Cancel();
        bool cancelled = false;
        try { await pending.WaitAsync(guard); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "调用方主动取消时不返回离线目录");

        LauncherInstalledBuilds.Forget("owner/keep", "v1", "universal");
        bool offlineThrew = false;
        try { await dead.FetchCatalogAsync(CancellationToken.None); }
        catch (HttpRequestException) { offlineThrew = true; }
        Check(offlineThrew, "没有任何已装快照可用时，目录不可用照常报错");
    }
    finally
    {
        try { Directory.Delete(cacheRoot, recursive: true); } catch { }
    }
}

// ---- 版本更新日志 notes 解析（数组 / 多行字符串 / 四语对象 / 缺省容错） ----
{
    const string NotesSha = "59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b";
    string notesJson = $$"""
        [
          {
            "repo": "owner/notes-demo",
            "gpuVendor": "Nvidia",
            "versions": [
              {
                "name": "v-array",
                "builtAt": "2026-12-12T10:00:00Z",
                "notes": ["第一条更新", "  第二条更新  ", "", "第三条\n第四条"],
                "builds": [ { "id": "u", "executable": { "assetId": "a1", "fileName": "a.exe", "sizeBytes": 10, "sha256": "{{NotesSha}}" } } ]
              },
              {
                "name": "v-localized",
                "builtAt": "2026-12-12T09:00:00Z",
                "notes": {
                  "zh-CN": ["中文条目一", "中文条目二"],
                  "en": ["English note 1"]
                },
                "builds": [ { "id": "u", "executable": { "assetId": "a2", "fileName": "a.exe", "sizeBytes": 10, "sha256": "{{NotesSha}}" } } ]
              },
              {
                "name": "v-string",
                "builtAt": "2026-12-12T08:00:00Z",
                "notes": "单段第一行\r\n单段第二行",
                "builds": [ { "id": "u", "executable": { "assetId": "a3", "fileName": "a.exe", "sizeBytes": 10, "sha256": "{{NotesSha}}" } } ]
              },
              {
                "name": "v-empty",
                "builtAt": "2026-12-12T07:00:00Z",
                "builds": [ { "id": "u", "executable": { "assetId": "a4", "fileName": "a.exe", "sizeBytes": 10, "sha256": "{{NotesSha}}" } } ]
              }
            ]
          }
        ]
        """;
    var parsedNotes = RepositoryCatalog.Parse(notesJson);
    var notesRepo = parsedNotes.Find("owner/notes-demo");
    Check(notesRepo is { Versions.Count: 4 }, "含 notes 的 4 个版本全部解析成功");
    var vArray = notesRepo!.Versions.Single(v => v.Name == "v-array");
    Check(vArray.NotesFor("zh-CN").SequenceEqual(["第一条更新", "第二条更新", "第三条", "第四条"]),
        "notes 字符串数组按行展开并跳过空白项");
    var vLoc = notesRepo.Versions.Single(v => v.Name == "v-localized");
    Check(vLoc.NotesFor("en").SequenceEqual(["English note 1"])
          && vLoc.NotesFor("zh-CN").SequenceEqual(["中文条目一", "中文条目二"])
          && vLoc.NotesFor("ja").SequenceEqual(["中文条目一", "中文条目二"]),
        "notes 四语对象按语言取值并在缺译时回退 zh-CN");
    var vStr = notesRepo.Versions.Single(v => v.Name == "v-string");
    Check(vStr.NotesFor("zh-CN").SequenceEqual(["单段第一行", "单段第二行"]),
        "notes 单段多行字符串按换行拆条");
    var vEmpty = notesRepo.Versions.Single(v => v.Name == "v-empty");
    Check(vEmpty.NotesFor("zh-CN").Count == 0, "缺省 notes 时返回空列表而不报错");
}

// ---- 启动前云端契约轻量对比（If-None-Match 304 / 契约更新 / 代理去 ETag 同内容 / 404 与超时回退） ----
{
    const string RefreshSha = "59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b";
    string vodkaPrecompileOn = $$"""
        [
          {
            "repo": "skuza-oss/vodka",
            "gpuVendor": "Nvidia, AMD",
            "versions": [
              {
                "name": "0.7.0.1",
                "label": "v0.7.0 中文版",
                "builds": [ { "id": "universal", "executable": { "assetId": "v0701", "fileName": "vodka.exe", "sizeBytes": 10, "sha256": "{{RefreshSha}}", "entryPoint": "vodka.exe" } } ],
                "shaderCache": {
                  "supported": true,
                  "environmentVariable": "LARP_CACHE_DIR",
                  "defaultPath": "{cacheDir}",
                  "precompile": { "arguments": ["prepare-shaders", "--prepare-mode", "balanced"], "workingDirectory": "{installDir}" }
                }
              }
            ]
          }
        ]
        """;
    string vodkaPrecompileOff = $$"""
        [
          {
            "repo": "skuza-oss/vodka",
            "gpuVendor": "Nvidia, AMD",
            "versions": [
              {
                "name": "0.7.0.1",
                "label": "v0.7.0 中文版",
                "builds": [ { "id": "universal", "executable": { "assetId": "v0701", "fileName": "vodka.exe", "sizeBytes": 10, "sha256": "{{RefreshSha}}", "entryPoint": "vodka.exe" } } ],
                "shaderCache": {
                  "supported": false,
                  "environmentVariable": "LARP_CACHE_DIR",
                  "defaultPath": "{cacheDir}",
                  "precompile": null
                }
              }
            ]
          }
        ]
        """;

    string refreshRoot = Path.Combine(Path.GetTempPath(), "launchervi-refresh-check-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(refreshRoot);
    try
    {
        File.WriteAllBytes(Path.Combine(refreshRoot, "vodka.exe"), new byte[10]);
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "skuza-oss/vodka", Version = "0.7.0.1", BuildId = "universal",
            Directory = refreshRoot, FileName = "vodka.exe", SizeBytes = 10, Sha256 = RefreshSha,
        });

        string activeJson = vodkaPrecompileOn;
        string? activeEtag = "\"etag-on\"";
        bool force404 = false;
        int delayMs = 0;
        var seenIfNoneMatch = new List<string?>();

        using var client = new HttpClient(new FixtureHttpHandler(async (req, ct) =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
            string? inm = req.Headers.TryGetValues("If-None-Match", out var vals) ? string.Join(",", vals) : null;
            seenIfNoneMatch.Add(inm);
            if (force404)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (activeEtag is not null && string.Equals(inm, activeEtag, StringComparison.Ordinal))
            {
                var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
                notModified.Headers.TryAddWithoutValidation("ETag", activeEtag);
                return notModified;
            }
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(activeJson, Encoding.UTF8, "application/json"),
            };
            if (activeEtag is not null)
                ok.Headers.TryAddWithoutValidation("ETag", activeEtag);
            return ok;
        }));
        var refreshDownloader = new RepositoryDownloader(client, "https://fixture.test", "https://fixture.test/repos");

        // 1) 首次拉取：拿到预编译开启的契约与 ETag，并落盘本地快照。
        var r1 = await refreshDownloader.RefreshCatalogIfChangedAsync(null, CancellationToken.None, TimeSpan.FromSeconds(2));
        Check(r1.Updated && !r1.NotModified && !r1.UsedFallback && r1.Catalog is not null
              && r1.Catalog.Etag == "\"etag-on\""
              && r1.Catalog.Find("skuza-oss/vodka")?.Versions[0].ShaderCache.Supported == true,
            "首次启动对比云端契约成功拉取并记录 ETag");

        // 2) 服务端未变更：携带 If-None-Match 收到 304，直接复用当前目录实例。
        var r2 = await refreshDownloader.RefreshCatalogIfChangedAsync(r1.Catalog, CancellationToken.None, TimeSpan.FromSeconds(2));
        Check(!r2.Updated && r2.NotModified && !r2.UsedFallback
              && ReferenceEquals(r2.Catalog, r1.Catalog)
              && seenIfNoneMatch.Last() == "\"etag-on\"",
            "云端契约未变更时发送 If-None-Match 命中 304，零解析复用当前目录");

        // 3) 服务端关闭预编译并换新 ETag：下次启动立刻拉回最新契约并刷新本地快照。
        activeJson = vodkaPrecompileOff;
        activeEtag = "\"etag-off\"";
        var r3 = await refreshDownloader.RefreshCatalogIfChangedAsync(r2.Catalog, CancellationToken.None, TimeSpan.FromSeconds(2));
        var updatedVodka = r3.Catalog?.Find("skuza-oss/vodka")?.Versions[0];
        Check(r3.Updated && !r3.NotModified && !r3.UsedFallback
              && r3.Catalog?.Etag == "\"etag-off\""
              && updatedVodka is { ShaderCache: { Supported: false, Precompile: null } },
            "云端关闭预编译后，下次启动立即更新到最新契约（无需重启启动器）");
        var snapshotAfterOff = LauncherRepositoryContractCache.LoadOffline();
        Check(snapshotAfterOff?.Find("skuza-oss/vodka")?.Versions[0].ShaderCache.Supported == false,
            "云端契约更新同步刷新了本地 repo-contract-cache.json 快照");

        // 4) 代理吞掉 ETag 仍返回相同正文：通过 ContentHash 识别为未变更，不误报更新。
        activeEtag = null;
        var r4 = await refreshDownloader.RefreshCatalogIfChangedAsync(r3.Catalog, CancellationToken.None, TimeSpan.FromSeconds(2));
        Check(!r4.Updated && r4.NotModified && !r4.UsedFallback && ReferenceEquals(r4.Catalog, r3.Catalog),
            "无 ETag 但正文哈希一致时识别为未变更，避免误报同步");

        // 5) 服务端返回 404：有内存目录沿用内存目录，无内存目录回退本地快照，绝不阻断启动。
        force404 = true;
        var r5WithMem = await refreshDownloader.RefreshCatalogIfChangedAsync(r4.Catalog, CancellationToken.None, TimeSpan.FromSeconds(2));
        Check(!r5WithMem.Updated && r5WithMem.UsedFallback && ReferenceEquals(r5WithMem.Catalog, r4.Catalog)
              && r5WithMem.Error?.Contains("404", StringComparison.Ordinal) == true,
            "云端返回 404 时优雅沿用已有内存契约而不阻断启动");
        var r5Offline = await refreshDownloader.RefreshCatalogIfChangedAsync(null, CancellationToken.None, TimeSpan.FromSeconds(2));
        Check(!r5Offline.Updated && r5Offline.UsedFallback
              && r5Offline.Catalog?.Find("skuza-oss/vodka")?.Versions[0].ShaderCache.Supported == false,
            "首次启动遇 404 时自动回退本地 repo-contract-cache.json 快照");

        // 6) 超时迅速回退本地；但调用方主动取消仍正常抛出 OperationCanceledException。
        force404 = false;
        delayMs = 400;
        var r6Timeout = await refreshDownloader.RefreshCatalogIfChangedAsync(r4.Catalog, CancellationToken.None, TimeSpan.FromMilliseconds(50));
        Check(r6Timeout.UsedFallback && ReferenceEquals(r6Timeout.Catalog, r4.Catalog) && r6Timeout.Error == "请求超时",
            "云端契约对比超时后迅速回退本地契约");
        using var cancelCts = new CancellationTokenSource(40);
        bool callerCanceled = false;
        try { await refreshDownloader.RefreshCatalogIfChangedAsync(r4.Catalog, cancelCts.Token, TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { callerCanceled = true; }
        Check(callerCanceled, "用户主动取消启动时不会吞掉 OperationCanceledException");
    }
    finally
    {
        LauncherInstalledBuilds.Forget("skuza-oss/vodka", "0.7.0.1", "universal");
        try { Directory.Delete(refreshRoot, recursive: true); } catch { }
    }
}

// 预编译与正式启动环境对齐：继承 launch 的 LARP_PIPELINE_CACHE_DIR / LARP_SHADER_REPLACE、
// 应用端口专项配置档中的 env 项并保护缓存/预编译关键键，以及 NVIDIA 候选端口覆盖新增 larp 系。
{
    var alignVersion = new RepositoryVersion
    {
        Name = "1.0.0",
        Executable = new RepositoryBuildAsset { EntryPoint = "larp.exe" },
        Launch = new RepositoryLaunchSpec
        {
            Environment = new Dictionary<string, string>
            {
                ["LARP_PIPELINE_CACHE_DIR"] = "{cacheDir}\\pipelines",
                ["LARP_SHADER_REPLACE"] = "{installDir}\\shader-replace",
                ["LARP_UNRELATED"] = "ignore-me",
            },
        },
        ShaderCache = new RepositoryShaderCache
        {
            Supported = true,
            EnvironmentVariable = "LARP_CACHE_DIR",
            Precompile = new RepositoryPrecompileSpec
            {
                Arguments = ["run", "{gameExe}", "--execute"],
                Environment = new Dictionary<string, string>
                {
                    ["LARP_PRELOAD"] = "1",
                },
            },
        },
    };
    var alignCtx = new VersionContractContext
    {
        InstallDir = @"G:\Fake\Port",
        CacheDir = @"G:\Fake\Cache\gimzzy-gimzzylarp",
        DataDir = @"G:\Fake\Data",
        GameDir = @"G:\Fake\Game",
        GameExe = @"G:\Fake\Game\game.exe",
    };
    var inheritedPlan = LauncherVersionContract.BuildPrecompilePlan(alignVersion, alignCtx, out string alignErr, applyPresets: false);
    Check(inheritedPlan is not null && alignErr.Length == 0
          && inheritedPlan.Env.GetValueOrDefault("LARP_PIPELINE_CACHE_DIR") == @"G:\Fake\Cache\gimzzy-gimzzylarp\pipelines"
          && inheritedPlan.Env.GetValueOrDefault("LARP_SHADER_REPLACE") == @"G:\Fake\Port\shader-replace"
          && !inheritedPlan.Env.ContainsKey("LARP_UNRELATED"),
        "BuildPrecompilePlan inherits LARP_PIPELINE_CACHE_DIR and LARP_SHADER_REPLACE from launch.environment");

    var profile = new PortLaunchProfile
    {
        Id = "test-larp-precompile",
        Pages =
        [
            new PortProfilePage
            {
                Id = "graphics",
                Sections =
                [
                    new PortProfileSection
                    {
                        Id = "graphics-main",
                        Options =
                        [
                            new PortProfileOption { Key = "upscaler", Target = "env", TargetKey = "LARP_UPSCALER", Kind = "select", DefaultValue = "fsr" },
                            new PortProfileOption { Key = "cache_override", Target = "env", TargetKey = "LARP_CACHE_DIR", Kind = "text", DefaultValue = string.Empty },
                            new PortProfileOption { Key = "cli_only", Target = "cli", TargetKey = "--foo", Kind = "bool", DefaultValue = "false" },
                        ],
                    },
                ],
            },
        ],
    };
    var mergedEnv = LauncherPortProfiles.ApplyEnvToPrecompile(
        profile,
        inheritedPlan!.Env,
        new Dictionary<string, string> { ["upscaler"] = "off", ["cache_override"] = @"C:\evil", ["cli_only"] = "true" },
        alignCtx.InstallDir,
        alignCtx.DataDir,
        alignCtx.GameDir,
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LARP_CACHE_DIR", "LARP_PRELOAD" });
    Check(mergedEnv.GetValueOrDefault("LARP_UPSCALER") == "off"
          && mergedEnv.GetValueOrDefault("LARP_CACHE_DIR") == alignCtx.CacheDir
          && !mergedEnv.ContainsKey("--foo"),
        "ApplyEnvToPrecompile merges env profile options while ignoring CLI options and honoring protected keys");

    CheckNvidiaCandidatePorts();
}

void CheckNvidiaCandidatePorts()
{
    string nvTempDir = Path.Combine(Path.GetTempPath(), $"nv-candidate-{Guid.NewGuid():N}");
    Directory.CreateDirectory(nvTempDir);
    try
    {
        string nvDummyExe = Path.Combine(nvTempDir, "port.exe");
        string clancyExe = Path.Combine(nvTempDir, "clancy.exe");
        string coroqExe = Path.Combine(nvTempDir, "coroq-engine.exe");
        string yukibareExe = Path.Combine(nvTempDir, "yukibare.exe");
        File.WriteAllText(nvDummyExe, "stub");
        File.WriteAllText(clancyExe, "stub");
        File.WriteAllText(coroqExe, "stub");
        File.WriteAllText(yukibareExe, "stub");
        const string yukibareRepo = "naixue2233/yukibare";
        Check(LauncherNvidiaProfile.CanProbeBeforeLaunch(yukibareRepo, yukibareExe, ["play", "game.exe"])
            && LauncherNvidiaProfile.CanProbeBeforeLaunch("gamingwithhomie/larp", nvDummyExe, ["--lang", "en", "run"])
            && !LauncherNvidiaProfile.CanProbeBeforeLaunch(yukibareRepo, yukibareExe, ["compile", "play"])
            && !LauncherNvidiaProfile.CanProbeBeforeLaunch(yukibareRepo, nvDummyExe, ["play"])
            && !LauncherNvidiaProfile.CanProbeBeforeLaunch("other/port", yukibareExe, ["play"])
            && !LauncherNvidiaProfile.CanProbeBeforeLaunch("EternalEXE/coroq", coroqExe, ["run"])
            && !LauncherNvidiaProfile.CanProbeBeforeLaunch(yukibareRepo, yukibareExe, []),
            "Only Yukibare launch commands extend NVIDIA preflight beyond the normal run verb");
        Check(LauncherNvidiaProfile.IsCandidatePort("gimzzy/GimzzyLarp", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("larpcity/larpcity-neo", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("ByBogdy/victory-bogdy", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("TrustNo1/Darner", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("Beer-XOF/Beer", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("DKSus17/Suspect", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("RedLightDOWN/VIvidia", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("naixue2233/yukibare", nvDummyExe)
              && LauncherNvidiaProfile.IsCandidatePort("recompdev/tequila", nvDummyExe)
              && !LauncherNvidiaProfile.IsCandidatePort("ka1qux/clancy-larp", clancyExe)
              && !LauncherNvidiaProfile.IsCandidatePort("EternalEXE/coroq", coroqExe),
            "NVIDIA shader heap candidate check covers all verified nv-profile ports and excludes clancy/coroq");
    }
    finally
    {
        try { Directory.Delete(nvTempDir, recursive: true); } catch { }
    }
}

Console.WriteLine($"PASS: {passed} repository build checks");
if (failures > 0)
{
    Console.Error.WriteLine($"FAILED: {failures}");
    return 1;
}
return 0;

internal sealed record TestRequest(string Path, long? RangeStart);
internal sealed record TestResponse(int Status, string ContentType, byte[] Body,
    (string Name, string Value)[] Headers)
{
    internal static TestResponse Bytes(int status, string contentType, byte[] body, params (string, string)[] headers) =>
        new(status, contentType, body, headers);

    internal static TestResponse Json(string json, int status = 200) =>
        new(status, "application/json", Encoding.UTF8.GetBytes(json), []);

    internal static TestResponse TooManyRequests() => new(429, "application/json",
        Encoding.UTF8.GetBytes("""{"error":"download_quota_exceeded","quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":52428000,"resetAt":"2026-12-03T07:00:00Z"},"retryAfterSeconds":30}"""),
        [("Retry-After", "30")]);

    internal static TestResponse Refused(int status) =>
        new(status, "application/json", Encoding.UTF8.GetBytes("""{"error":"test"}"""), []);
}

/// <summary>Minimal HTTP/1.1 server (no URL ACL, one request per connection).</summary>
internal sealed class TestEndpoint : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<TestRequest, TestResponse> _handler;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    internal TestEndpoint(Func<TestRequest, TestResponse> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    internal string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    internal int RangeRequests { get; private set; }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var header = new StringBuilder();
                byte[] buffer = new byte[4096];
                while (!header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read <= 0) return;
                    header.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                string text = header.ToString();
                string requestLine = text.Split("\r\n")[0];
                string path = requestLine.Split(' ').Length > 1 ? requestLine.Split(' ')[1] : "/";
                long? rangeStart = null;
                string? rangeHeader = text.Split("\r\n")
                    .FirstOrDefault(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                if (rangeHeader is not null)
                {
                    string value = rangeHeader["Range:".Length..].Trim();
                    if (value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        string number = value[6..].Split('-')[0];
                        if (long.TryParse(number, out long parsed))
                        {
                            rangeStart = parsed;
                            RangeRequests += 1;
                        }
                    }
                }

                TestResponse response = _handler(new TestRequest(path, rangeStart));
                var head = new StringBuilder()
                    .Append($"HTTP/1.1 {response.Status} {StatusText(response.Status)}\r\n")
                    .Append($"Content-Type: {response.ContentType}\r\n")
                    .Append($"Content-Length: {response.Body.Length}\r\n")
                    .Append("Connection: close\r\n");
                foreach ((string name, string value) in response.Headers)
                    head.Append($"{name}: {value}\r\n");
                head.Append("\r\n");
                byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                await stream.WriteAsync(headBytes);
                await stream.WriteAsync(response.Body);
                await stream.FlushAsync();
            }
            catch (IOException)
            {
                // Client went away; nothing to report in a check run.
            }
        }
    }

    private static string StatusText(int status) => status switch
    {
        200 => "OK",
        206 => "Partial Content",
        401 => "Unauthorized",
        429 => "Too Many Requests",
        _ => "Status",
    };

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}

/// <summary>同步上报的进度实现：Progress&lt;T&gt; 会 post 到线程池，检查里等不到。</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _report;

    internal InlineProgress(Action<T> report) => _report = report;

    public void Report(T value) => _report(value);
}

internal sealed class FixtureHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => responder(request, cancellationToken);
}
