using System.Diagnostics;
using System.Security.Cryptography;
using LauncherVI.Engine;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
    throw new ArgumentException("Pass an absolute temporary test directory on the project drive.");

string root = Path.Combine(Path.GetFullPath(args[0]), $"launcher-health-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(root, "launcher-data"));

int passed = 0;
void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"PASS  {name}");
        return;
    }
    throw new InvalidOperationException($"FAIL {name}{(detail is null ? "" : " :: " + detail)}");
}

string repo = "owner/health";
string BuildGame(string parent, bool full = true)
{
    string dir = Path.Combine(parent, "game");
    Directory.CreateDirectory(dir);
    File.WriteAllBytes(Path.Combine(dir, LauncherGameAssets.ScarlettExecutable), [1, 2, 3, 4]);
    foreach (string archive in LauncherGameAssets.Archives)
        File.WriteAllBytes(Path.Combine(dir, archive), [1]);
    foreach (string dll in LauncherGameAssets.TitleDlls)
        File.WriteAllBytes(Path.Combine(dir, dll), [1]);
    if (!full)
        File.Delete(Path.Combine(dir, LauncherGameAssets.Archives[^1]));
    return dir;
}

(LauncherSettings Settings, RepositoryCatalog Catalog, string PortDir, string GameDir, string Exe) BuildFixture(
    string parent, bool archivePresent = true, bool titleDllPresent = true,
    bool recordPresent = true, bool invalidRequiredExtras = false,
    bool mismatchedBuild = false, int exeSize = 0)
{
    string gameDir = BuildGame(parent, archivePresent);
    if (!titleDllPresent)
        File.Delete(Path.Combine(gameDir, LauncherGameAssets.TitleDlls[0]));
    string portDir = Path.Combine(parent, "port");
    Directory.CreateDirectory(portDir);
    byte[] exeBytes = exeSize > 0
        ? Enumerable.Range(0, exeSize).Select(i => (byte)((i % 251) + 1)).ToArray()
        : [4, 5, 6, 7, 8];
    string exeName = "port.exe";
    string exePath = Path.Combine(portDir, exeName);
    File.WriteAllBytes(exePath, exeBytes);
    string sha = Convert.ToHexString(SHA256.HashData(exeBytes));
    byte[] requiredBytes = [9, 8, 7];
    string requiredName = "required.dll";
    File.WriteAllBytes(Path.Combine(portDir, requiredName), requiredBytes);
    if (recordPresent)
    {
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = repo,
            Version = "v1",
            BuildId = "default",
            Directory = portDir,
            FileName = exeName,
            SizeBytes = exeBytes.Length,
            Sha256 = sha,
        });
    }
    var settings = new LauncherSettings
    {
        GameDir = gameDir,
        GameExe = Path.Combine(gameDir, LauncherGameAssets.ScarlettExecutable),
    };
    settings.Installed[repo] = new InstalledPort
    {
        Repo = repo,
        PortDir = portDir,
        Exe = exeName,
        Version = "v1",
    };
    var build = new RepositoryBuild
    {
        Id = "default",
        Asset = new RepositoryBuildAsset
        {
            AssetId = "asset-1",
            FileName = exeName,
            SizeBytes = exeBytes.Length,
            Sha256 = mismatchedBuild ? new string('0', 64) : sha,
            EntryPoint = exeName,
        },
    };
    var version = new RepositoryVersion
    {
        Name = "v1",
        Launch = new RepositoryLaunchSpec { Executable = exeName },
        InvalidRequiredExtras = invalidRequiredExtras,
        Builds = [build],
        Extras =
        [
            new RepositoryExtra
            {
                Id = "required-dll",
                Required = true,
                Target = "{installDir}",
                Source = new RepositoryExtraSource
                {
                    Kind = "files",
                    Files =
                    [
                        new RepositoryExtraFile
                        {
                            Url = "https://api.ramirinko.top/required.dll",
                            Name = requiredName,
                            Sha256 = Convert.ToHexString(SHA256.HashData(requiredBytes)),
                            SizeBytes = requiredBytes.Length,
                        },
                    ],
                },
            },
        ],
    };
    var catalog = new RepositoryCatalog
    {
        Repositories = [new RepositoryRecord { Repo = repo, Versions = [version] }],
    };
    return (settings, catalog, portDir, gameDir, exePath);
}

void VerifyShape(IReadOnlyList<LauncherHealthItem> items)
{
    Check("health: every item area is allowed",
        items.All(item => LauncherHealthAreas.All.Contains(item.Area)));
    Check("health: every item code is declared",
        items.All(item => LauncherHealthCheck.Codes.Contains(item.Code)));
    Check("health: codes contain no paths separators",
        items.All(item => !item.Code.Contains('\\') && !item.Code.Contains('/') && !item.Code.Contains(':')));
    Check("health: declared catalog has no duplicates",
        LauncherHealthCheck.Codes.Distinct(StringComparer.Ordinal).Count() == LauncherHealthCheck.Codes.Count);
}

bool TryMakeJunction(string link, string target)
{
    try
    {
        if (Directory.Exists(link) || File.Exists(link)) return false;
        var info = new ProcessStartInfo("cmd.exe",
            $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info);
        if (process is null) return false;
        if (!process.WaitForExit(10000)) return false;
        return process.ExitCode == 0 && Directory.Exists(link);
    }
    catch
    {
        return false;
    }
}

void RemoveJunction(string link)
{
    try
    {
        if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
    }
    catch
    {
    }
}

// 1. Normal synthetic fixture (read-only, all evidence present).
string normalRoot = Path.Combine(root, "normal");
var normal = BuildFixture(normalRoot);
var normalItems = await LauncherHealthCheck.RunAsync(
    normal.Settings, normal.Catalog, repo, CancellationToken.None);
VerifyShape(normalItems);
Check("normal: game ready", normalItems.Any(i => i.Code == LauncherHealthCodes.GameReady));
Check("normal: port ready", normalItems.Any(i => i.Code == LauncherHealthCodes.PortReady));
Check("normal: contract ready", normalItems.Any(i => i.Code == LauncherHealthCodes.ContractReady));
Check("normal: dependencies ready", normalItems.Any(i => i.Code == LauncherHealthCodes.DependenciesReady));
Check("normal: disk measured", normalItems.Any(i => i.Code == LauncherHealthCodes.StorageDiskOk));
Check("normal: no errors and only allowed environment warning",
    normalItems.All(i => i.Level is LauncherHealthLevel.Pass or LauncherHealthLevel.Unknown
        || (i.Level == LauncherHealthLevel.Warning && i.Code == LauncherHealthCodes.EnvironmentIntegrityLow)),
    string.Join(",", normalItems.Select(i => $"{i.Level}:{i.Code}")));
Check("normal: fixture files untouched",
    File.ReadAllBytes(normal.Exe).SequenceEqual(new byte[] { 4, 5, 6, 7, 8 }) &&
    File.Exists(Path.Combine(normal.GameDir, LauncherGameAssets.ScarlettExecutable)));

string requiredPath = Path.Combine(normal.PortDir, "required.dll");
File.Delete(requiredPath);
var missingDllItems = await LauncherHealthCheck.RunAsync(
    normal.Settings, normal.Catalog, repo, CancellationToken.None);
Check("normal: required DLL missing is reported",
    missingDllItems.Any(i => i.Code == LauncherHealthCodes.DependenciesRequiredMissing && i.Level == LauncherHealthLevel.Error));
Check("normal: required DLL missing is not green",
    !missingDllItems.Any(i => i.Code == LauncherHealthCodes.DependenciesReady));
File.WriteAllBytes(requiredPath, [1, 1, 1]);
var tamperedDllItems = await LauncherHealthCheck.RunAsync(
    normal.Settings, normal.Catalog, repo, CancellationToken.None);
Check("normal: required DLL integrity failure is reported",
    tamperedDllItems.Any(i => i.Code == LauncherHealthCodes.DependenciesRequiredIntegrity && i.Level == LauncherHealthLevel.Error));
File.WriteAllBytes(requiredPath, [9, 8, 7]);

// 2. Same-version contract snapshot is valid evidence when live catalog is unavailable.
string snapshotJson = $$"""
[
  {
    "repo": "{{repo}}",
    "versions": [
      {
        "name": "v1",
        "builds": [
          {
            "id": "default",
            "executable": {
              "assetId": "asset-1",
              "fileName": "port.exe",
              "sizeBytes": 5,
              "sha256": "{{Convert.ToHexString(SHA256.HashData(new byte[] { 4, 5, 6, 7, 8 }))}}"
            }
          }
        ],
        "launch": { "executable": "port.exe" }
      }
    ]
  }
]
""";
var snapshotCatalog = RepositoryCatalog.Parse(snapshotJson);
var snapshotVersion = snapshotCatalog.Find(repo)!.Versions[0];
LauncherRepositoryContractCache.RecordInstalled(snapshotVersion, new InstalledBuild
{
    Repo = repo,
    Version = "v1",
    BuildId = "default",
    Directory = normal.PortDir,
    FileName = "port.exe",
    SizeBytes = 5,
    Sha256 = Convert.ToHexString(SHA256.HashData(new byte[] { 4, 5, 6, 7, 8 })),
});
var snapshotItems = await LauncherHealthCheck.RunAsync(
    normal.Settings, null, repo, CancellationToken.None);
Check("snapshot: same-version contract snapshot is accepted",
    snapshotItems.Any(i => i.Code == LauncherHealthCodes.ContractSnapshotReady && i.Level == LauncherHealthLevel.Pass));

// 3. Incomplete game/port/dependency branches, still read-only.
string incompleteRoot = Path.Combine(root, "incomplete");
var incomplete = BuildFixture(incompleteRoot, archivePresent: false, titleDllPresent: false);
var incompleteItems = await LauncherHealthCheck.RunAsync(
    incomplete.Settings, null, repo, CancellationToken.None);
VerifyShape(incompleteItems);
Check("incomplete: archive missing is reported",
    incompleteItems.Any(i => i.Code == LauncherHealthCodes.GameArchivesMissing && i.Level == LauncherHealthLevel.Error));
Check("incomplete: title DLL missing is reported",
    incompleteItems.Any(i => i.Code == LauncherHealthCodes.DependenciesTitleDllsMissing && i.Level == LauncherHealthLevel.Error));
Check("incomplete: no game/dependency green",
    !incompleteItems.Any(i => i.Code is LauncherHealthCodes.GameReady or LauncherHealthCodes.DependenciesReady));
Check("incomplete: matching contract snapshot is accepted as evidence",
    incompleteItems.Any(i => i.Code == LauncherHealthCodes.ContractSnapshotReady && i.Level == LauncherHealthLevel.Pass));

// Tamper with the port exe after its build record was written.
File.WriteAllBytes(incomplete.Exe, [9, 9, 9, 9, 9]);
var changedItems = await LauncherHealthCheck.RunAsync(
    incomplete.Settings, incomplete.Catalog, repo, CancellationToken.None);
Check("incomplete: changed port exe is not green",
    !changedItems.Any(i => i.Code == LauncherHealthCodes.PortReady));

// 4. Missing install/game settings must be Unknown, never Pass for those areas.
var emptySettings = new LauncherSettings();
var emptyItems = await LauncherHealthCheck.RunAsync(emptySettings, null, repo, CancellationToken.None);
VerifyShape(emptyItems);
Check("empty: game not configured",
    emptyItems.Any(i => i.Code == LauncherHealthCodes.GameNotConfigured && i.Level == LauncherHealthLevel.Unknown));
Check("empty: port not installed",
    emptyItems.Any(i => i.Code == LauncherHealthCodes.PortNotInstalled && i.Level == LauncherHealthLevel.Unknown));
Check("empty: contract installed missing",
    emptyItems.Any(i => i.Code == LauncherHealthCodes.ContractInstalledMissing && i.Level == LauncherHealthLevel.Unknown));
Check("empty: dependencies not checked",
    emptyItems.Any(i => i.Code == LauncherHealthCodes.DependenciesNotChecked && i.Level == LauncherHealthLevel.Unknown));
Check("empty: no green game/port/contract/dependencies",
    !emptyItems.Any(i => i.Level == LauncherHealthLevel.Pass &&
        i.Area is LauncherHealthAreas.Game or LauncherHealthAreas.Port
            or LauncherHealthAreas.Contract or LauncherHealthAreas.Dependencies));

// 5. Cancellation is propagated and does not return a misleading green list.
string cancelRoot = Path.Combine(root, "cancel");
var cancellation = BuildFixture(cancelRoot);
using var canceled = new CancellationTokenSource();
canceled.Cancel();
bool threw = false;
try
{
    await LauncherHealthCheck.RunAsync(cancellation.Settings, cancellation.Catalog, repo, canceled.Token);
}
catch (OperationCanceledException)
{
    threw = true;
}
Check("cancel: pre-cancelled token throws", threw);
Check("cancel: fixture still intact",
    File.ReadAllBytes(cancellation.Exe).SequenceEqual(new byte[] { 4, 5, 6, 7, 8 }));

// 6. D34 targeted cases: snapshot copy, empty repo, contract errors, independent dependencies,
// reparse junctions, unc/relative paths, drive-root cache skip and vanished files.
var emptyRepoItems = await LauncherHealthCheck.RunAsync(
    normal.Settings, normal.Catalog, "", CancellationToken.None);
VerifyShape(emptyRepoItems);
Check("empty repo: only environment/game/storage areas",
    emptyRepoItems.All(i => i.Area is LauncherHealthAreas.Environment
        or LauncherHealthAreas.Game or LauncherHealthAreas.Storage));
Check("empty repo: game still checked",
    emptyRepoItems.Any(i => i.Code == LauncherHealthCodes.GameReady));

string mutableRoot = Path.Combine(root, "mutable");
var mutable = BuildFixture(mutableRoot, exeSize: 4 * 1024 * 1024);
var mutableEntry = mutable.Settings.Installed[repo];
var mutableTask = LauncherHealthCheck.RunAsync(
    mutable.Settings, mutable.Catalog, repo, CancellationToken.None);
mutableEntry.PortDir = Path.Combine(mutableRoot, "gone");
mutableEntry.Exe = "gone.exe";
mutableEntry.Version = "v9";
mutable.Settings.Installed.Clear();
var mutableItems = await mutableTask;
Check("snapshot: installed port fields copied before background",
    mutableItems.Any(i => i.Code == LauncherHealthCodes.PortReady)
    && mutableItems.Any(i => i.Code == LauncherHealthCodes.ContractReady));

bool CheckContractFailure(string name, string expectedCode, params object[] fixtureArgs)
{
    string fixtureRoot = Path.Combine(root, name);
    var fixture = BuildFixture(fixtureRoot,
        recordPresent: fixtureArgs.Length == 0 || (bool)fixtureArgs[0],
        invalidRequiredExtras: fixtureArgs.Length > 1 && (bool)fixtureArgs[1],
        mismatchedBuild: fixtureArgs.Length > 2 && (bool)fixtureArgs[2]);
    var items = LauncherHealthCheck.RunAsync(
        fixture.Settings, fixture.Catalog, repo, CancellationToken.None).GetAwaiter().GetResult();
    return items.Any(i => i.Code == expectedCode)
        && !items.Any(i => i.Code == LauncherHealthCodes.DependenciesReady)
        && !items.Any(i => i.Code == LauncherHealthCodes.ContractReady);
}
Check("contract: invalid required extras never feeds dependencies",
    CheckContractFailure("invalid-extras", LauncherHealthCodes.ContractInvalidExtras, true, true, false));
Check("contract: build mismatch never feeds dependencies",
    CheckContractFailure("build-mismatch", LauncherHealthCodes.ContractBuildMismatch, true, false, true));
Check("contract: missing record never feeds dependencies",
    CheckContractFailure("missing-record", LauncherHealthCodes.ContractInstalledRecordMissing, false, false, false));

var noGame = BuildFixture(Path.Combine(root, "no-game"));
Directory.Delete(noGame.GameDir, recursive: true);
File.Delete(Path.Combine(noGame.PortDir, "required.dll"));
var noGameItems = await LauncherHealthCheck.RunAsync(
    noGame.Settings, noGame.Catalog, repo, CancellationToken.None);
Check("missing game: independent port required DLL still checked",
    noGameItems.Any(i => i.Code == LauncherHealthCodes.DependenciesRequiredMissing
        && i.Level == LauncherHealthLevel.Error));
Check("missing game: unverifiable dependency is Unknown and not green",
    noGameItems.Any(i => i.Code == LauncherHealthCodes.DependenciesNotChecked
        && i.Level == LauncherHealthLevel.Unknown)
    && !noGameItems.Any(i => i.Code == LauncherHealthCodes.DependenciesReady));

var vanished = BuildFixture(Path.Combine(root, "vanished"));
File.Delete(vanished.Exe);
var vanishedItems = await LauncherHealthCheck.RunAsync(
    vanished.Settings, vanished.Catalog, repo, CancellationToken.None);
Check("vanished exe: port area fails without failing the page",
    vanishedItems.Any(i => i.Code == LauncherHealthCodes.PortExeMissing)
    && vanishedItems.Any(i => i.Code == LauncherHealthCodes.GameReady)
    && vanishedItems.Any(i => i.Area == LauncherHealthAreas.Storage),
    string.Join(",", vanishedItems.Select(i => $"{i.Area}/{i.Level}:{i.Code}")));

var uncSettings = new LauncherSettings { GameDir = @"\\server\share\game" };
var uncItems = await LauncherHealthCheck.RunAsync(uncSettings, null, "", CancellationToken.None);
Check("unc game path: rejected before access and not green",
    uncItems.Any(i => i.Code == LauncherHealthCodes.GameUnreadable
        && i.Level == LauncherHealthLevel.Unknown)
    && !uncItems.Any(i => i.Code == LauncherHealthCodes.GameReady));
var relativeSettings = new LauncherSettings { GameDir = "relative-game" };
var relativeItems = await LauncherHealthCheck.RunAsync(relativeSettings, null, "", CancellationToken.None);
Check("relative game path: rejected before access and not green",
    relativeItems.Any(i => i.Code == LauncherHealthCodes.GameUnreadable
        && i.Level == LauncherHealthLevel.Unknown)
    && !relativeItems.Any(i => i.Code == LauncherHealthCodes.GameReady));

string junctionRoot = Path.Combine(root, "junction");
Directory.CreateDirectory(junctionRoot);
string targetGame = BuildGame(junctionRoot + "-target");
string gameLink = Path.Combine(junctionRoot, "linked-game");
if (TryMakeJunction(gameLink, targetGame))
{
    try
    {
        var junctionSettings = new LauncherSettings
        {
            GameDir = gameLink,
            GameExe = Path.Combine(gameLink, LauncherGameAssets.ScarlettExecutable),
        };
        var junctionItems = await LauncherHealthCheck.RunAsync(
            junctionSettings, null, "", CancellationToken.None);
        Check("junction game dir: reparse warning and no deeper green",
            junctionItems.Any(i => i.Code == LauncherHealthCodes.GameReparsePoint
                && i.Level == LauncherHealthLevel.Warning)
            && !junctionItems.Any(i => i.Code == LauncherHealthCodes.GameReady));
    }
    finally { RemoveJunction(gameLink); }
}
else
{
    Console.WriteLine("SKIP  junction game dir (mklink /J unavailable)");
}

string targetParent = Path.Combine(root, "junction-parent-target");
BuildGame(targetParent);
string parentLink = Path.Combine(junctionRoot, "linked-parent");
if (TryMakeJunction(parentLink, targetParent))
{
    try
    {
        var parentSettings = new LauncherSettings
        {
            GameDir = Path.Combine(parentLink, "game"),
            GameExe = Path.Combine(parentLink, "game", LauncherGameAssets.ScarlettExecutable),
        };
        var parentItems = await LauncherHealthCheck.RunAsync(
            parentSettings, null, "", CancellationToken.None);
        Check("junction parent: reparse warning and no deeper green",
            parentItems.Any(i => i.Code == LauncherHealthCodes.GameReparsePoint
                && i.Level == LauncherHealthLevel.Warning)
            && !parentItems.Any(i => i.Code == LauncherHealthCodes.GameReady));
    }
    finally { RemoveJunction(parentLink); }
}
else
{
    Console.WriteLine("SKIP  junction parent (mklink /J unavailable)");
}

string portTargetLink = Path.Combine(junctionRoot, "linked-port");
if (TryMakeJunction(portTargetLink, normal.PortDir))
{
    var previous = normal.Settings.Installed[repo];
    try
    {
        normal.Settings.Installed[repo] = new InstalledPort
        {
            Repo = repo,
            PortDir = portTargetLink,
            Exe = "port.exe",
            Version = "v1",
        };
        var portJunctionItems = await LauncherHealthCheck.RunAsync(
            normal.Settings, normal.Catalog, repo, CancellationToken.None);
        Check("junction port dir: reparse warning and no port hash/green",
            portJunctionItems.Any(i => i.Code == LauncherHealthCodes.PortReparsePoint
                && i.Level == LauncherHealthLevel.Warning)
            && !portJunctionItems.Any(i => i.Code == LauncherHealthCodes.PortReady));
    }
    finally
    {
        normal.Settings.Installed[repo] = previous;
        RemoveJunction(portTargetLink);
    }
}
else
{
    Console.WriteLine("SKIP  junction port dir (mklink /J unavailable)");
}

var driveRootSettings = new LauncherSettings
{
    GameDir = normal.GameDir,
    GameExe = normal.Settings.GameExe,
    ShaderRoot = Path.GetPathRoot(root)!,
};
driveRootSettings.Installed[repo] = new InstalledPort
{
    Repo = repo,
    PortDir = normal.PortDir,
    Exe = "port.exe",
    Version = "v1",
};
var driveRootItems = await LauncherHealthCheck.RunAsync(
    driveRootSettings, normal.Catalog, repo, CancellationToken.None);
Check("storage: drive root cache is skipped as Unknown, not Pass",
    driveRootItems.Any(i => i.Code == LauncherHealthCodes.StorageCacheUnknown
        && i.Level == LauncherHealthLevel.Unknown)
    && !driveRootItems.Any(i => i.Code == LauncherHealthCodes.StorageCacheOk));

Console.WriteLine();
Console.WriteLine($"ALL PASS ({passed})");
