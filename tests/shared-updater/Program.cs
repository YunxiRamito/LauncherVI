using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Updates;

// Independent of the SDK and repair catalog. This is the identity in the signed
// 1.2.1 and 2.0.0 through 2.0.0.2 update manifests, including WinUI's .mui files.
const string ReleasedRuntime = "net=8.0.3126.42015;winui=3.1.8.2503;sdk=10.0.22621.55";

if (args is ["--health-probe", ..])
{
    string[] protocolArgs = ["--launchervi-health-v1", .. args.Skip(1)];
    return await UpdateHealthReporter.ReportIfRequestedAsync(protocolArgs) ? 0 : 2;
}

bool checkPackage = args is [_, "--app-zip", _, "--runtime", _];
if (args.Length != 1 && !checkPackage)
{
    Console.Error.WriteLine("Usage: SharedUpdaterChecks <dist-directory> [--app-zip <zip> --runtime <manifest-identity>]");
    return 2;
}

string dist = Path.GetFullPath(args[0]);
if (checkPackage)
{
    string captured = UpdateRuntimeIdentity.Capture(dist);
    Require(captured == args[4], $"Client and packager disagree about the runtime: {captured} vs {args[4]}");
    Require(captured == ReleasedRuntime,
        $"The released clients require {ReleasedRuntime}, but the new package targets {captured}. Plan an installer migration first.");
    Console.WriteLine($"PASS: client and packager match the published runtime {captured}");
}
// Avoid nesting the staged executable below a long build output path on Windows.
string temp = Environment.GetEnvironmentVariable("GTAVI_TMP") is { Length: > 0 } local && Path.IsPathFullyQualified(local)
    ? local : Path.GetDirectoryName(dist)!;
// The helper adds its own GUID under this fixture. Keep the test parent
// short enough for CreateProcess on Windows without changing the real layout.
string scratch = Path.Combine(temp, ".vi-update-" + Path.GetRandomFileName());
if (Path.Exists(scratch)) throw new IOException("Updater test scratch directory already exists.");
Directory.CreateDirectory(scratch);
try
{
    if (checkPackage) CheckLocalizedWinUi(dist, scratch);
    await CheckPublishedHelper(dist, scratch);
    await CheckTransaction(scratch, checkPackage ? args[2] : null);
    Console.WriteLine("PASS: published helper payload, independent self-contained startup, app-only overlay (runtime untouched), legacy info-host prune, production health protocol, rollback, and runtime identity");
    return 0;
}
finally
{
    try { Directory.Delete(scratch, recursive: true); }
    catch (IOException error) { Console.Error.WriteLine($"Temporary test directory remains at {scratch}: {error.Message}"); }
}

static void CheckLocalizedWinUi(string dist, string scratch)
{
    const string signed = "3.1.8.2503";
    const string english = "3.1.8.2607";
    const string dll = "Microsoft.ui.xaml.dll";
    string sample = Directory.CreateDirectory(Path.Combine(scratch, "winui")).FullName;
    File.Copy(Path.Combine(dist, dll), Path.Combine(sample, dll));
    foreach (string locale in new[] { "en-us", "zh-CN", "zh-TW", "ja-JP" })
    {
        string file = Path.Combine(dist, locale, dll + ".mui");
        string reported = UpdateRuntimeIdentity.Normalize(FileVersionInfo.GetVersionInfo(file).FileVersion);
        Require(reported == (locale == "en-us" ? english : signed), $"Unexpected released resource: {locale}");
        Require(UpdateRuntimeIdentity.WinUiVersion(dist, reported) == signed, $"WinUI identity changed in {locale}");
        Directory.CreateDirectory(Path.Combine(sample, locale));
        File.Copy(file, Path.Combine(sample, locale, dll + ".mui"));
    }
    Require(!UpdateRuntimeIdentity.Matches(ReleasedRuntime.Replace(signed, english), ReleasedRuntime),
        "localized strings alone cannot qualify for an update");
    Require(UpdateRuntimeIdentity.WinUiVersion(sample, english) == signed, "missing localized test fixture");
    foreach (string relative in new[] { dll, $"en-us/{dll}.mui", $"zh-CN/{dll}.mui" })
    {
        string copy = Path.Combine(sample, relative);
        File.Delete(copy);
        Require(UpdateRuntimeIdentity.WinUiVersion(sample, english) == "", $"accepted missing {relative}");
        byte[] data = File.ReadAllBytes(Path.Combine(dist, relative));
        data[^1] ^= 1;
        File.WriteAllBytes(copy, data);
        foreach (string reported in new[] { signed, english })
            Require(UpdateRuntimeIdentity.WinUiVersion(sample, reported) == "", $"accepted modified {relative}");
        File.Copy(Path.Combine(dist, relative), copy, overwrite: true);
    }
    Console.WriteLine("PASS: four WinUI locales resolve to the signed identity, missing or modified files rejected");
}

static async Task CheckPublishedHelper(string dist, string scratch)
{
    string helper = Path.Combine(dist, "LauncherVI.UpdateHelper.exe");
    string manifest = Path.Combine(dist, "LauncherVI.UpdateHelper.files");
    Require(File.Exists(helper), "dist does not contain LauncherVI.UpdateHelper.exe");
    Require(File.Exists(manifest), "dist does not contain LauncherVI.UpdateHelper.files");

    string[] paths = File.ReadAllLines(manifest).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    Require(paths.Length > 0, "empty helper payload manifest");
    Require(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == paths.Length, "helper file manifest has duplicate paths");
    foreach (string relative in paths)
    {
        Require(!Path.IsPathRooted(relative) && !relative.Split(['/', '\\']).Any(part => part is ".." or ""),
            $"helper manifest contains a non-relative or unsafe path: {relative}");
        string fullPath = Path.GetFullPath(Path.Combine(dist, relative));
        Require(fullPath.StartsWith(Path.TrimEndingDirectorySeparator(dist) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            $"helper manifest path escapes dist: {relative}");
        Require(File.Exists(fullPath), $"helper manifest dependency is missing: {relative}");
    }
    foreach (string required in new[] { "LauncherVI.UpdateHelper.exe", "LauncherVI.UpdateHelper.dll", "LauncherVI.UpdateHelper.deps.json",
                 "LauncherVI.UpdateHelper.runtimeconfig.json", "LauncherVI.Updates.dll", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll" })
        Require(paths.Contains(required, StringComparer.OrdinalIgnoreCase), $"helper manifest omits required private runtime file: {required}");

    string captured = UpdateRuntimeIdentity.Capture(dist);
    Require(captured.StartsWith("net=", StringComparison.Ordinal) && captured.Contains(";winui=") && captured.Contains(";sdk="),
        $"published payload must expose a runtime identity, got '{captured}'");

    string install = Path.Combine(scratch, "staging-source");
    Directory.CreateDirectory(install);
    foreach (string relative in paths)
    {
        string destination = Path.Combine(install, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(Path.Combine(dist, relative), destination);
    }
    File.Copy(Path.Combine(dist, "LauncherVI.UpdateHelper.files"), Path.Combine(install, "LauncherVI.UpdateHelper.files"));
    using FileStream heldInstallRuntime = new(Path.Combine(install, "coreclr.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
    string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
    string stagingParent = Path.Combine(runtimeRoot, "staging");
    UpdateHelperStaging staged = await UpdateHelperStaging.CreateAsync(install, stagingParent);
    Require(staged.Files.Count == paths.Length, "production staging copied a different number of files than the manifest");
    foreach (string relative in paths)
        Require(File.Exists(Path.Combine(staged.DirectoryPath, relative)), $"production staging omitted {relative}");
    string isolatedRoot = staged.DirectoryPath;
    var start = new ProcessStartInfo(staged.HelperExecutablePath)
        { UseShellExecute = false, WorkingDirectory = isolatedRoot, CreateNoWindow = true };
    start.Environment["DOTNET_ROOT"] = scratch;
    start.Environment["DOTNET_ROOT_X64"] = scratch;
    using Process process = Process.Start(start) ?? throw new Exception("Published helper did not start.");
    Require(process.WaitForExit(15000), "published helper did not exit after invalid-args self-test");
    Require(process.ExitCode == 64, $"published helper invalid-args exit was {process.ExitCode}, expected 64");
    UpdateHelperStaging.CleanupAfterUse(stagingParent, staged.DirectoryPath, "helper-");
    Require(!Directory.Exists(staged.DirectoryPath), "production staging did not clean after helper exit");
}

static async Task CheckTransaction(string scratch, string? appZip)
{
    using RSA signingKey = RSA.Create(2048);
    Uri primary = new("https://primary.invalid/api/launcher/updates/stable/latest");
    Uri mirror = new("https://mirror.invalid/api/launcher/updates/stable/latest");
    // The envelope, old installation and health process are local fixtures. CI
    // exercises the actual ZIP bytes made by the installer packaging functions.
    byte[] package = appZip is null ? MakeZip() : await File.ReadAllBytesAsync(appZip);
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = 1, version = "0.1.1.1", channel = "stable", packageFile = "LauncherVI-0.1.1.1.zip",
        runtime = ReleasedRuntime,
        sizeBytes = package.Length, sha256 = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant(),
        publishedAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)
    });
    byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new
    {
        payload = Convert.ToBase64String(body),
        signature = Convert.ToBase64String(signingKey.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
    });
    using var updater = new UpdateFeedClient(new NoNetworkHandler(), signingKey.ExportSubjectPublicKeyInfoPem(), "stable", [primary, mirror]);
    UpdateRelease release = updater.VerifyConfiguredEnvelope(envelope, primary);
    string packagePath = Path.Combine(scratch, release.PackageFile);
    await File.WriteAllBytesAsync(packagePath, package);

    string install = Path.Combine(scratch, "install-copy");
    Directory.CreateDirectory(install);
    string stagingParent = Path.Combine(UpdateHelperStaging.GetRuntimeRoot(install), "staging");
    await File.WriteAllTextAsync(Path.Combine(install, "LauncherVI.exe"), "old-launcher");
    string runtimeFile = Path.Combine(install, "coreclr.dll");
    await File.WriteAllTextAsync(runtimeFile, "old-runtime");
    DateTime runtimeStamp = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(runtimeFile, runtimeStamp);
    // 旧布局（0.2.1.x）留在安装目录里的 info-host\ 必须被覆盖式更新剪掉，否则就是 210 MB 孤儿。
    string legacy = Path.Combine(install, "info-host");
    Directory.CreateDirectory(legacy);
    await File.WriteAllTextAsync(Path.Combine(legacy, "LauncherVI.InfoHost.exe"), "stale-infohost");
    string userFile = Path.Combine(install, "user-plugin.ini");
    await File.WriteAllTextAsync(userFile, "player-data");
    var before = Snapshot(install);
    UpdateHelperStaging stagedForRollback = await UpdateHelperStaging.CreateAsync(Path.Combine(scratch, "staging-source"), stagingParent);
    using FileStream activeLock = UpdateHelperStaging.OpenActiveLock(stagedForRollback.DirectoryPath);
    Directory.SetLastWriteTimeUtc(stagedForRollback.DirectoryPath, DateTime.UtcNow.AddMinutes(-20));
    bool rejected = false;
    await Reject<InvalidOperationException>(() => updater.ApplyZipAsync(release, packagePath, install, "0.1.1.0",
        async (path, token) =>
        {
            VerifyOverlay(packagePath, path);
            bool ready = await ProductionHealthProbe(path, token, shouldConfirm: false);
            rejected = !ready;
            return ready;
        }));
    Require(rejected, "update failed before the negative health check");
    var restored = Snapshot(install);
    Require(restored.Count == before.Count && before.All(pair => restored.GetValueOrDefault(pair.Key) == pair.Value),
        "failed health check did not restore every old file and remove every new file");
    Require(!File.Exists(UpdateWatchdog.GetPendingUpdatePath(install)), "rollback left a pending update");

    string backup = await updater.ApplyZipAsync(release, packagePath, install, "0.1.1.0",
        (path, token) => ProductionHealthProbe(path, token, shouldConfirm: true));
    VerifyOverlay(packagePath, install);
    if (appZip is null)
    {
        Require(await File.ReadAllTextAsync(Path.Combine(install, "LauncherVI.exe")) == "new-launcher", "launcher was not replaced");
        Require(await File.ReadAllTextAsync(Path.Combine(install, "plugins", "extra.dll")) == "extra-plugin", "plugin was not added");
    }
    Require(await File.ReadAllTextAsync(userFile) == "player-data", "update changed an unmanaged file");
    // 自更新包不带运行时：覆盖之后运行时文件必须原封不动，连 mtime 都不许动。
    Require(await File.ReadAllTextAsync(Path.Combine(install, "coreclr.dll")) == "old-runtime",
        "app-only update must not touch the installed runtime files");
    Require(File.GetLastWriteTimeUtc(runtimeFile) == runtimeStamp,
        "app-only update must leave the runtime file timestamps untouched");
    Require(!Directory.Exists(legacy), "app-only update must prune the legacy info-host directory");
    Require(await File.ReadAllTextAsync(Path.Combine(backup, "LauncherVI.exe")) == "old-launcher", "success did not retain the previous install tree");
    Require(Directory.Exists(Path.Combine(backup, "info-host")),
        "keep the old layout recoverable until the new application passes its observation period");
    Require(UpdateWatchdog.TryPromotePendingUpdate(install, release.ComparableVersion)
        && !Directory.Exists(backup), "promotion must reclaim the backup including the old layout");
    UpdateHelperStaging.CleanupStale(stagingParent, "helper-", TimeSpan.FromMinutes(10));
    Require(Directory.Exists(stagedForRollback.DirectoryPath), "stale cleanup removed a helper tree with an active lock");
    activeLock.Dispose();
    UpdateHelperStaging.CleanupAfterUse(stagingParent, stagedForRollback.DirectoryPath, "helper-");
    Require(!Directory.Exists(stagedForRollback.DirectoryPath), "stale cleanup did not remove helper staging after releasing its lock");

    // 运行时指纹：自更新包不带运行时，唯一的护栏就是它 —— 归一规则必须和发布脚本一致。
    Require(UpdateRuntimeIdentity.Normalize("8,0,3126,42015 @Commit: 1219a42122cf") == "8.0.3126.42015",
        "runtime identity must normalize the comma-separated coreclr version");
    Require(UpdateRuntimeIdentity.Normalize("3.1.8.2503 (C42BDAF2A0A4)") == "3.1.8.2503",
        "runtime identity must strip the WinUI build id");
    Require(UpdateRuntimeIdentity.Normalize("garbage") == string.Empty, "invalid versions must not yield an identity");
    Require(UpdateRuntimeIdentity.Capture(Path.Combine(scratch, "no-runtime-here")) == string.Empty,
        "a directory without runtime files must not produce an identity");
    Require(!UpdateRuntimeIdentity.Matches(string.Empty, ReleasedRuntime),
        "an empty identity must never match a manifest");
    Require(UpdateRuntimeIdentity.Matches("net=1;winui=2;sdk=3", "net=1;winui=2;sdk=3"), "identical identities must match");
}

static Dictionary<string, string> Snapshot(string root) =>
    Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(
        file => Path.GetRelativePath(root, file).Replace('\\', '/'),
        file =>
        {
            using var input = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(input));
        }, StringComparer.OrdinalIgnoreCase);

static void VerifyOverlay(string packagePath, string install)
{
    var actual = Snapshot(install);
    using var archive = ZipFile.OpenRead(packagePath);
    Require(archive.GetEntry("LauncherVI.exe") != null && archive.Entries.Count > 1,
        "test package must replace the launcher and add files");
    foreach (var entry in archive.Entries)
    {
        using var input = entry.Open();
        Require(actual.GetValueOrDefault(entry.FullName) == Convert.ToHexString(SHA256.HashData(input)),
            $"overlay differs from package: {entry.FullName}");
    }
    Console.WriteLine($"PASS: {archive.Entries.Count} ZIP entries match the applied files");
}

static async Task<bool> ProductionHealthProbe(string install, CancellationToken cancellationToken, bool shouldConfirm)
{
    string pipeName = "LauncherVI-" + Guid.NewGuid().ToString("N");
    string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    string version = "0.1.1.1";
    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
    string probe = Environment.ProcessPath ?? throw new Exception("Test harness apphost path is unavailable.");
    using Process child = Process.Start(new ProcessStartInfo(probe)
    {
        UseShellExecute = false, WorkingDirectory = install, CreateNoWindow = true,
        ArgumentList = { "--health-probe", pipeName, nonce, version }
    }) ?? throw new Exception("Could not start no-UI health probe.");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(10));
    await pipe.WaitForConnectionAsync(timeout.Token);
    byte[] line = await ReadLine(pipe, 2048, timeout.Token);
    using JsonDocument request = JsonDocument.Parse(line);
    JsonElement message = request.RootElement;
    Require(message.GetProperty("protocol").GetInt32() == 1 && message.GetProperty("nonce").GetString() == nonce
        && message.GetProperty("version").GetString() == version && message.GetProperty("processId").GetInt32() == child.Id,
        "production health reporter sent an invalid handshake");
    await pipe.WriteAsync(Encoding.ASCII.GetBytes(shouldConfirm ? "READY\n" : "REJECT\n"), timeout.Token);
    await pipe.FlushAsync(timeout.Token);
    await child.WaitForExitAsync(timeout.Token);
    int expectedExit = shouldConfirm ? 0 : 2;
    Require(child.ExitCode == expectedExit, $"health probe exited with {child.ExitCode}, expected {expectedExit}");
    return shouldConfirm;
}

static async Task<byte[]> ReadLine(Stream stream, int limit, CancellationToken cancellationToken)
{
    using var output = new MemoryStream();
    byte[] one = new byte[1];
    while (output.Length < limit)
    {
        int count = await stream.ReadAsync(one, cancellationToken);
        if (count == 0) throw new EndOfStreamException();
        if (one[0] == (byte)'\n') return output.ToArray();
        output.WriteByte(one[0]);
    }
    throw new InvalidDataException("Health probe line exceeds limit.");
}

static byte[] MakeZip()
{
    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
    {
        // 自更新包只放启动器自己的东西：没有 coreclr / hostfxr / Windows App Runtime。
        Add(archive, "LauncherVI.exe", "new-launcher");
        Add(archive, "plugins/extra.dll", "extra-plugin");
    }
    return memory.ToArray();
}

static void Add(ZipArchive archive, string name, string contents)
{
    using Stream output = archive.CreateEntry(name).Open();
    output.Write(Encoding.UTF8.GetBytes(contents));
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class NoNetworkHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new InvalidOperationException("The shared updater test must not access the network.");
}
