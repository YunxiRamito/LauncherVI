using LauncherVI.Engine;

var temp = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath();
var root = Directory.CreateDirectory(Path.Combine(temp, $"storage-{Guid.NewGuid():N}")).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(root, "data"));
if (!LauncherPaths.IsInside(root, LauncherPaths.DataDir)) throw new Exception("Test data escaped its sandbox");

var settings = new LauncherSettings(root);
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
    Check(LauncherStorage.Clean(settings, [row]).Count == 0 && Directory.Exists(old.Directory), "no direct repo purge");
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
    Check(LauncherStorage.Clean(settings, [sharedRow with { Path = Path.GetDirectoryName(unknown)! }]).Count == 0,
        "unregistered cache");
    settings.Ui.CustomRepositoryExecutable = Write(shared, "custom.exe", 10);
    Check(LauncherStorage.Clean(settings, [sharedRow]).Count == 0 && File.Exists(shader), "custom shader target");
    settings.Ui.CustomRepositoryExecutable = "";
    Check(LauncherStorage.Clean(settings, [sharedRow]) == (1, 9L, 0), "shader result");
    Check(!File.Exists(shader) && File.Exists(source) && File.Exists(cache) && File.Exists(unknown), "shader scope");
    Check(settings.Precompile.Compiled.Count == 0 && settings.Precompile.PipelineWarm.Count == 0 &&
        LauncherSettingsStore.Saved, "invalidate affected marks");
    Write(Path.GetDirectoryName(cache)!, "other.bin", 31);
    Check(LauncherStorage.Clean(settings, [shaders.Single(e => e.Version == "1")]).Count == 0, "changed shader");

    string package = Write(DownloadPackageCache.DefaultRoot, new string('a', 64) + ".bin", 15);
    string keep = Write(DownloadPackageCache.DefaultRoot, new string('b', 64) + ".bin", 24);
    string extra = Write(LauncherPaths.ExtrasCacheDir, new string('c', 64) + ".zip", 2);
    string meta = Path.ChangeExtension(extra, ".json");
    File.WriteAllText(meta, """{"lastUsedAt":"2028-01-01T00:00:00Z"}""");
    File.SetLastWriteTimeUtc(extra, DateTime.UnixEpoch);
    string custom = Write(DownloadPackageCache.DefaultRoot, "user.bin", 32);
    var downloads = LauncherStorage.Scan(settings).Where(e => e.Kind == StorageKind.Download).ToArray();
    Check(downloads.Length == 3 && downloads.Single(e => e.Path == package).Title == "My Mod", "package inventory");
    var selected = downloads.Single(e => e.Path == package);
    var legacy = downloads.Single(e => e.Path == extra);
    Check(legacy.ExpiresUtc == new DateTime(2028, 1, 31, 0, 0, 0, DateTimeKind.Utc), "legacy expiry");
    using (DownloadPackageCache.BeginBatch())
        Check(LauncherStorage.Clean(settings, [selected]).Count == 0 && File.Exists(package), "busy");
    File.SetLastWriteTimeUtc(package, DateTime.UnixEpoch);
    Check(LauncherStorage.Clean(settings, [selected]).Count == 0 && File.Exists(package), "lease renewed");
    selected = LauncherStorage.Scan(settings).Single(e => e.Path == package);
    Check(LauncherStorage.Clean(settings, [selected, legacy]) == (2, 17L, 0), "package selection");
    Check(!File.Exists(package) && !File.Exists(extra) && !File.Exists(meta) && File.Exists(keep) && File.Exists(custom),
        "only selected archives");
    Console.WriteLine($"Storage checks passed: {checks}");
}
finally
{
    Directory.Delete(root, recursive: true);
}
