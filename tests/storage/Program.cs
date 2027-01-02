using LauncherVI.Engine;

var temp = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath();
var root = Directory.CreateDirectory(Path.Combine(temp, $"storage-{Guid.NewGuid():N}")).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(root, "data"));
if (!LauncherPaths.IsInside(root, LauncherPaths.DataDir)) throw new Exception("Test data escaped its sandbox");

var settings = new LauncherSettings(root);
bool Edit(Action<LauncherSettings> apply)
{
    apply(settings);
    return LauncherSettingsStore.Save(settings);
}
const string repo = "test/project";
int checks = 0;
void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
    checks++;
}

string Write(string directory, string name, int size)
{
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, name);
    File.WriteAllBytes(path, new byte[size]);
    return path;
}

InstalledBuild Register(string version, int day, string id = "standard", string? path = null, string source = "")
{
    string folder = path ?? settings.RepoDirFor(repo, version, id);
    Write(folder, "sample.exe", 35);
    return LauncherInstalledBuilds.Record(new()
    {
        Repo = repo, Version = version, Directory = folder, BuildId = id,
        FileName = "sample.exe", Source = source, InstalledAt = $"2025-01-{day:D2}T00:00:00Z", SizeBytes = 35,
    });
}

try
{
    var old = Register("1", 1);
    Register("1", 1, "second");
    var current = Register("2", 2);
    Register("adopted", 3, source: "adopt");
    Register("external", 4, path: Path.Combine(root, "other"));
    Register("3", 5);
    settings.Installed.Add(repo, (current.Directory, current.Version, current.InstalledAt));
    settings.Ui = (repo, "2", "");
    var versions = LauncherStorage.Scan(settings).ToDictionary(item => item.Version);
    Check(versions.Count == 5 && versions["2"].IsCurrent && versions["3"].IsLatest, "current and recent");
    Check(versions.Values.Count(v => v.CanClean) == 1 && versions["1"].CanClean, "unowned and protected versions");
    var row = versions["1"];
    Check(row.Bytes == 70 && row.Directories.Count == 2 && LauncherStorage.CanUninstall(settings, row), "multi-build");
    settings.Ui = (repo, "1", "");
    Check(!LauncherStorage.CanUninstall(settings, row), "selection changed");
    settings.Ui = (repo, "2", "");
    settings.Ui.CustomRepositoryExecutable = Path.Combine(old.Directory, old.FileName);
    Check(!LauncherStorage.CanUninstall(settings, row), "custom executable inside old version");
    settings.Ui.CustomRepositoryExecutable = "";
    old.InstalledAt = "2025-01-01T01:00:00Z";
    LauncherInstalledBuilds.Record(old);
    Check(!LauncherStorage.CanUninstall(settings, row), "build replaced without size change");
    old.InstalledAt = "2025-01-01T00:00:00Z";
    LauncherInstalledBuilds.Record(old);
    settings.Saves = Path.Combine(old.Directory, "saves");
    Check(!LauncherStorage.CanUninstall(settings, row), "save folder");
    settings.Saves = Path.Combine(root, "saves");
    var other = Register("nested", 1, path: Path.Combine(old.Directory, "nested"));
    Check(!LauncherStorage.CanUninstall(settings, row), "nested installation");
    LauncherInstalledBuilds.Forget(repo, other.Version, other.BuildId);
    File.Delete(Path.Combine(other.Directory, other.FileName));
    Directory.Delete(other.Directory);
    Check(LauncherStorage.CanUninstall(settings, row), "original still valid");
    Check(LauncherStorage.Clean(settings, [row], Edit).Count == 0 && Directory.Exists(old.Directory), "no direct repo purge");
    string link = Path.Combine(old.Directory, "link");
    if (OperatingSystem.IsWindows())
    {
        // Junctions need no Developer Mode. Use fixed relative names inside the disposable fixture.
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pwsh")
        {
            WorkingDirectory = old.Directory,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "New-Item -ItemType Junction -Path link -Target (Resolve-Path ../second).Path -ErrorAction Stop | Out-Null" }
        })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new Exception("Unable to create test junction");
    }
    else Directory.CreateSymbolicLink(link, Path.Combine(old.Directory, "../second"));
    try { Check(!LauncherStorage.CanUninstall(settings, row), "linked folder"); }
    finally { Directory.Delete(link); }
    Write(old.Directory, "new.txt", 20);
    Check(!LauncherStorage.CanUninstall(settings, row), "changed files");
    Check(!LauncherStorage.CanUninstall(settings, row with { Directories = [root] }), "forged paths");

    string shared = LauncherPrecompile.PortCacheDir(settings, repo);
    string version = Path.Combine(settings.ShaderRoot, "per-version", LauncherPaths.RepoSegment(repo), "1");
    string shader = Write(Path.Combine(shared, "shaders"), "compiled.dxil", 9);
    string source = Write(Path.Combine(shared, "shaders"), "user.hlsl", 40);
    string cache = Write(Path.Combine(version, "shaders"), "other.bin", 30);
    string unknown = Write(Path.Combine(settings.ShaderRoot, "random", "shaders"), "other.bin", 10);
    settings.Precompile.Compiled.Add(repo, true);
    settings.Precompile.PipelineWarm.Add(repo, true);
    var shaders = LauncherStorage.Scan(settings).Where(e => e.Kind == StorageKind.Shader).ToArray();
    Check(shaders.Length == 2 && shaders.Sum(e => e.Bytes) == 39, "deduplicate shared paths, preserve source");
    var sharedRow = shaders.Single(e => e.Version == "");
    Check(LauncherStorage.Clean(settings, [sharedRow with { Path = Path.GetDirectoryName(unknown)! }], Edit).Count == 0,
        "unregistered cache");
    settings.Ui.CustomRepositoryExecutable = Write(shared, "custom.exe", 10);
    Check(LauncherStorage.Clean(settings, [sharedRow], Edit).Count == 0 && File.Exists(shader), "custom shader target");
    settings.Ui.CustomRepositoryExecutable = "";
    Check(LauncherStorage.Clean(settings, [sharedRow], Edit) == (1, 9L, 0), "shader result");
    Check(!File.Exists(shader) && File.Exists(source) && File.Exists(cache) && File.Exists(unknown), "shader scope");
    Check(settings.Precompile.Compiled.Count == 0 && settings.Precompile.PipelineWarm.Count == 0 &&
        LauncherSettingsStore.Saved, "invalidate affected marks");
    settings.Precompile.Compiled[repo] = true;
    Write(Path.GetDirectoryName(shader)!, "compiled.dxil", 9);
    Check(LauncherStorage.Clean(settings, [sharedRow], _ => false) == (0, 9L, 1) &&
        settings.Precompile.Compiled[repo], "failed commit retains live mark and reports failure");
    Write(Path.GetDirectoryName(shader)!, "compiled.dxil", 9);
    Check(LauncherStorage.Clean(settings, [sharedRow], apply =>
    {
        settings.Precompile.Compiled[repo] = false;
        return Edit(apply);
    }) == (1, 9L, 0) && !settings.Precompile.Compiled[repo], "preserve replacement mark");
    Write(Path.GetDirectoryName(cache)!, "other.bin", 31);
    Check(LauncherStorage.Clean(settings, [shaders.Single(e => e.Version == "1")], Edit).Count == 0, "changed shader");

    string package = Write(DownloadPackageCache.DefaultRoot, new string('a', 64) + ".bin", 15);
    string keep = Write(DownloadPackageCache.DefaultRoot, new string('b', 64) + ".bin", 24);
    string extra = Write(LauncherPaths.ExtrasCacheDir, new string('c', 64) + ".zip", 2);
    string meta = Path.ChangeExtension(extra, ".json");
    File.WriteAllText(meta, """{"lastUsedAt":"2028-01-01T00:00:00Z"}""");
    File.SetLastWriteTimeUtc(extra, DateTime.UnixEpoch);
    string custom = Write(DownloadPackageCache.DefaultRoot, "user.bin", 32);
    DownloadPackageCache.SetWorkshopPackages([new string('a', 64), new string('c', 64)]);
    var downloads = LauncherStorage.Scan(settings).Where(e => e.Kind == StorageKind.Download).ToArray();
    Check(!downloads.Single(e => e.Path == keep).CanClean, "unavailable package protected");
    Check(downloads.Length == 3 && downloads.Single(e => e.Path == package).Title == "My Mod", "package inventory");
    var selected = downloads.Single(e => e.Path == package);
    var legacy = downloads.Single(e => e.Path == extra);
    Check(legacy.ExpiresUtc == new DateTime(2028, 1, 31, 0, 0, 0, DateTimeKind.Utc), "legacy expiry");
    using (DownloadPackageCache.BeginBatch())
        Check(LauncherStorage.Clean(settings, [selected], Edit).Count == 0 && File.Exists(package), "busy");
    File.SetLastWriteTimeUtc(package, DateTime.UnixEpoch);
    Check(LauncherStorage.Clean(settings, [selected], Edit).Count == 0 && File.Exists(package), "lease renewed");
    selected = LauncherStorage.Scan(settings).Single(e => e.Path == package);
    Check(LauncherStorage.Clean(settings, [selected, legacy], Edit) == (2, 17L, 0), "package selection");
    Check(!File.Exists(package) && !File.Exists(extra) && File.Exists(meta) && File.Exists(keep) && File.Exists(custom),
        "only selected archives");

    {
        var options = new DumpPolicy(true, 7, 1024, []);
        int calls = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var service = new CrashDumpMaintenance(() =>
        {
            if (++calls == 1) throw new IOException("deployment read");
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return [];
        });
        try { service.RunAsync("failed", options, () => false, default).GetAwaiter().GetResult(); }
        catch (IOException) { }
        var running = service.RunAsync("again", options, () => throw new Exception("cancelled"), cancellation.Token);
        Check(entered.Wait(TimeSpan.FromSeconds(5)), "read failure releases cleanup guard");
        Check(!service.RunAsync("busy", options, () => false, default).GetAwaiter().GetResult(), "reject concurrent cleanup");
        cancellation.Cancel();
        release.Set();
        try { running.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        Check(running.IsCanceled && calls == 2, "cancel before prune");
        try { service.RunAsync("retry", options, () => throw new IOException(), default).GetAwaiter().GetResult(); }
        catch (IOException) { }
        Check(calls == 3, "cancel releases cleanup guard");
    }

    // Crash dump cleanup & StorageKind.CrashDump integration
    string sysDumps = Directory.CreateDirectory(Path.Combine(root, "sys-crashdumps")).FullName;
    Environment.SetEnvironmentVariable(LauncherCrashDumpCleanup.SystemCrashDumpsEnvVar, sysDumps);
    var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    string WriteAt(string directory, string name, int size, DateTime utc)
    {
        string path = Write(directory, name, size);
        File.SetLastWriteTimeUtc(path, utc);
        return path;
    }

    // 1. Archive folders: valid timestamped vs foreign non-dump file inside archive
    string archOld = Path.Combine(LauncherPaths.LogDir, "crashes", "20261201-010000");
    WriteAt(archOld, "12345678-old.dmp", 100, now.AddDays(-20));
    Directory.SetLastWriteTimeUtc(archOld, now.AddDays(-20));
    string archFresh = Path.Combine(LauncherPaths.LogDir, "crashes", "20261225-060000");
    WriteAt(archFresh, "12345678-fresh.dmp", 200, now.AddHours(-6));
    Directory.SetLastWriteTimeUtc(archFresh, now.AddHours(-6));
    string archForeign = Path.Combine(LauncherPaths.LogDir, "crashes", "20261202-010000");
    WriteAt(archForeign, "notes.txt", 50, now.AddDays(-18));
    Directory.SetLastWriteTimeUtc(archForeign, now.AddDays(-18));

    // 2. Title temp dumps (legacy + direct layout) while preserving crashes.log & non-dumps
    string legacyTemp = Path.Combine(LauncherPaths.DataDir, "data", "12345678", "temp");
    string tempOld = WriteAt(legacyTemp, "stale.dmp", 120, now.AddDays(-16));
    string tempRecent = WriteAt(legacyTemp, "recent.crash.log", 80, now.AddHours(-2));
    string tempKeepOther = WriteAt(legacyTemp, "state.dat", 40, now.AddDays(-30));
    string directTitle = Path.Combine(LauncherPaths.DataDir, "abcdef01");
    string directCrashesLog = WriteAt(directTitle, "crashes.log", 64, now.AddDays(-30));
    string directTempOld = WriteAt(Path.Combine(directTitle, "temp"), "direct.dmp", 90, now.AddDays(-10));

    // 3. System CrashDumps: strict allowlist, current PID guard, active-write (<5m) guard
    string sysExpired = WriteAt(sysDumps, "LauncherVI.exe.1001.dmp", 300, now.AddDays(-20));
    string sysPortOk = WriteAt(sysDumps, "darner.exe.2002.dmp", 250, now.AddDays(-3));
    string sysCustomPort = WriteAt(sysDumps, "sample.exe.3003.dmp", 150, now.AddDays(-2));
    string sysOwnPid = WriteAt(sysDumps, "LauncherVI.exe.9999.dmp", 180, now.AddDays(-3));
    string sysActiveWrite = WriteAt(sysDumps, "LauncherVI.exe.4004.dmp", 160, now.AddMinutes(-2));
    string sysUnrelated = WriteAt(sysDumps, "notepad.exe.5005.dmp", 400, now.AddDays(-30));
    string sysWrongPattern = WriteAt(sysDumps, "LauncherVI.exe.dmp", 400, now.AddDays(-30));

    var scannedDumps = LauncherCrashDumpCleanup.Scan(
        LauncherPaths.DataDir, LauncherPaths.LogDir, sysDumps,
        extraPortExeNames: ["sample.exe", "notepad.exe"], nowUtc: now, currentPid: 9999);
    Check(scannedDumps.Any(d => d.Path == archOld && d.Source == CrashDumpSource.Archive && d.CanClean && !d.ProtectedFresh), "archive old");
    Check(scannedDumps.Any(d => d.Path == archFresh && d.ProtectedFresh && d.CanClean), "archive 24h shield");
    Check(scannedDumps.All(d => d.Path != archForeign), "archive foreign file skipped");
    Check(scannedDumps.Any(d => d.Path == tempOld && d.Source == CrashDumpSource.TitleTemp), "legacy temp dump");
    Check(scannedDumps.Any(d => d.Path == directTempOld && d.Source == CrashDumpSource.TitleTemp), "direct temp dump");
    Check(scannedDumps.All(d => d.Path != tempKeepOther && d.Path != directCrashesLog), "preserve non-dump and crashes.log");
    Check(scannedDumps.Any(d => d.Path == sysExpired && d.CanClean), "system launcher dump");
    Check(scannedDumps.Any(d => d.Path == sysPortOk && d.CanClean), "system known port dump");
    Check(scannedDumps.Any(d => d.Path == sysCustomPort && d.CanClean), "system registered port dump");
    Check(scannedDumps.Any(d => d.Path == sysOwnPid && !d.CanClean), "system own pid blocked");
    Check(scannedDumps.Any(d => d.Path == sysActiveWrite && !d.CanClean), "active write blocked");
    Check(scannedDumps.All(d => d.Path != sysUnrelated && d.Path != sysWrongPattern), "unrelated and invalid system dumps ignored");

    // 4. Auto-prune respects 24h shield, age cutoff, skipTitleTemp, and never touches unrelated files
    var pruneSkippedTemp = LauncherCrashDumpCleanup.PruneAuto(
        LauncherPaths.DataDir, LauncherPaths.LogDir, sysDumps,
        extraPortExeNames: ["sample.exe"], retentionDays: 14, maxTotalMb: 512,
        skipTitleTemp: true, nowUtc: now, currentPid: 9999);
    Check(pruneSkippedTemp.Deleted == 2 && !Directory.Exists(archOld) && !File.Exists(sysExpired), "prune expired archive and system");
    Check(File.Exists(tempOld), "skipTitleTemp kept temp dump while game active");
    Check(Directory.Exists(archFresh) && File.Exists(tempRecent) && File.Exists(sysPortOk) &&
        File.Exists(sysCustomPort) && File.Exists(sysOwnPid) && File.Exists(sysActiveWrite) &&
        File.Exists(sysUnrelated) && File.Exists(directCrashesLog) && File.Exists(tempKeepOther) && Directory.Exists(archForeign),
        "protected and unrelated files untouched");

    // 5. Auto-prune with skipTitleTemp=false removes expired tempOld, and per-source cap removes excess system dumps
    string sysExtra1 = WriteAt(sysDumps, "LauncherVI.exe.6001.dmp", 100, now.AddDays(-6));
    string sysExtra2 = WriteAt(sysDumps, "LauncherVI.exe.6002.dmp", 100, now.AddDays(-5));
    string sysExtra3 = WriteAt(sysDumps, "LauncherVI.exe.6003.dmp", 100, now.AddDays(-4));
    var pruneCaps = LauncherCrashDumpCleanup.PruneAuto(
        LauncherPaths.DataDir, LauncherPaths.LogDir, sysDumps,
        extraPortExeNames: ["sample.exe"], retentionDays: 14, maxTotalMb: 512,
        skipTitleTemp: false, nowUtc: now, currentPid: 9999);
    Check(!File.Exists(tempOld) && !File.Exists(sysExtra1) && !File.Exists(sysExtra2) && !File.Exists(sysExtra3),
        "expired temp and excess system dumps pruned");
    Check(File.Exists(sysActiveWrite) && File.Exists(sysCustomPort) && File.Exists(sysOwnPid),
        "newest system dumps kept under cap");

    // 6. LauncherStorage.Scan + Clean TOCTOU protection for StorageKind.CrashDump
    var storageDumps = LauncherStorage.Scan(settings).Where(e => e.Kind == StorageKind.CrashDump).ToArray();
    var targetDump = storageDumps.Single(e => e.Path == directTempOld);
    File.WriteAllBytes(directTempOld, new byte[91]);
    File.SetLastWriteTimeUtc(directTempOld, DateTime.UtcNow.AddDays(-10));
    Check(LauncherStorage.Clean(settings, [targetDump], Edit).Count == 0 && File.Exists(directTempOld), "dump TOCTOU size guard");
    targetDump = LauncherStorage.Scan(settings).Single(e => e.Path == directTempOld);
    var storageClean = LauncherStorage.Clean(settings, [targetDump], Edit);
    Check(storageClean == (1, 91L, 0) && !File.Exists(directTempOld), "storage clean crash dump");

    // 7. Size budget keeps at least 1 newest surviving dump within retention window
    string bigRoot = Directory.CreateDirectory(Path.Combine(root, "budget-test")).FullName;
    string bigSys = Directory.CreateDirectory(Path.Combine(bigRoot, "sys")).FullName;
    string bigOld = WriteAt(bigSys, "LauncherVI.exe.7001.dmp", 40 * 1024 * 1024, now.AddDays(-5));
    string bigNew = WriteAt(bigSys, "LauncherVI.exe.7002.dmp", 40 * 1024 * 1024, now.AddDays(-2));
    var budgetPrune = LauncherCrashDumpCleanup.PruneAuto(
        bigRoot, Path.Combine(bigRoot, "logs"), bigSys,
        retentionDays: 14, maxTotalMb: 64, nowUtc: now, currentPid: 9999);
    Check(budgetPrune.Deleted == 1 && !File.Exists(bigOld) && File.Exists(bigNew), "size budget evicts oldest and keeps newest");

    Environment.SetEnvironmentVariable(LauncherCrashDumpCleanup.SystemCrashDumpsEnvVar, null);
    Console.WriteLine($"Storage checks passed: {checks}");
}
finally
{
    Directory.Delete(root, recursive: true);
}
