using LauncherVI;

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
}

static async Task Failure(Func<Task> task, MultiplayerInstallFailure expected)
{
    try { await task(); }
    catch (MultiplayerInstallException ex) when (ex.Failure == expected) { return; }
    throw new InvalidOperationException($"Expected {expected}");
}

var token = CancellationToken.None;
var root = Directory.CreateTempSubdirectory("sixm-").FullName;
try
{
    var mods = Directory.CreateDirectory(Path.Combine(root, "mods")).FullName;
    var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
    var client = Path.Combine(mods, "sixm.dll");
    var host = Path.Combine(mods, "sixm_host.dll");
    var archive = Path.Combine(root, "test.zip");
    File.WriteAllText(archive, "unsigned");
    foreach (var build in new[] { 214, 215 })
    {
        string dll = MultiplayerComponentHashes.GetDll(build, false);
        string companion = MultiplayerComponentHashes.GetDll(build, true);
        Check(MultiplayerComponentHashes.Identify(dll.ToUpperInvariant(), companion) == build, "pair");
        Check(MultiplayerComponentHashes.Identify(dll, MultiplayerComponentHashes.GetDll(429 - build, true)) == 0, "mixed");
    }
    await Failure(() => MultiplayerComponentInstaller.InstallAsync(root, null, 214, token), MultiplayerInstallFailure.WrongBuild);
    await Failure(() => MultiplayerComponentInstaller.InstallAsync(".", archive, null, token), MultiplayerInstallFailure.UnsafePath);
    await Failure(() => MultiplayerComponentInstaller.InstallAsync(root, archive, null, token), MultiplayerInstallFailure.InvalidPackage);
    Check(!File.Exists(Path.Combine(root, ".launcher-sixm.lock")), "lock released");
    using (File.Create(Path.Combine(root, ".launcher-sixm.lock"), 4096, FileOptions.DeleteOnClose))
        await Failure(() => MultiplayerComponentInstaller.InstallAsync(root, archive, null, token), MultiplayerInstallFailure.Busy);
    await Failure(() => MultiplayerComponentInstaller.InstallAsync(root, null, null, token), MultiplayerInstallFailure.InvalidPackage);
    Check(await MultiplayerComponentInstaller.InspectPairAsync(mods, token) == 0, "absent");
    File.WriteAllText(client, "other client");
    await Failure(() => MultiplayerComponentInstaller.InspectPairAsync(mods, token), MultiplayerInstallFailure.Conflict);
    File.WriteAllText(host, "other host");
    await Failure(() => MultiplayerComponentInstaller.InspectPairAsync(mods, token), MultiplayerInstallFailure.Conflict);
    try
    {
        await MultiplayerComponentInstaller.InstallAsync(root, archive, null, new CancellationToken(true));
        throw new InvalidOperationException("Expected cancellation");
    }
    catch (OperationCanceledException) { }

    File.WriteAllText(Path.Combine(stage, "sixm.dll"), "new client");
    try
    {
        MultiplayerComponentInstaller.Publish(mods, stage, true);
        throw new InvalidOperationException("Expected missing staged host");
    }
    catch (FileNotFoundException) { }
    Check(File.ReadAllText(client) == "other client" && File.ReadAllText(host) == "other host", "restored");
    File.WriteAllText(Path.Combine(stage, "sixm_host.dll"), "new host");
    MultiplayerComponentInstaller.Publish(mods, stage, true);
    Check(File.ReadAllText(client) == "new client" && File.ReadAllText(host) == "new host", "published");
    Check(File.ReadAllText(Path.Combine(stage, "sixm.dll.bak")) == "other client" &&
        File.ReadAllText(Path.Combine(stage, "sixm_host.dll.bak")) == "other host", "retained backups");
    if (args.Length == 2 && args[0] == "--verified-archive")
    {
        var clean = Directory.CreateDirectory(Path.Combine(root, "clean")).FullName;
        Check(await MultiplayerComponentInstaller.InstallAsync(clean, args[1], 215, token) == 215, "real archive");
        Check(await MultiplayerComponentInstaller.InstallAsync(clean, args[1], null, token) == 215, "idempotent");
        await Failure(() => MultiplayerComponentInstaller.InstallAsync(clean, args[1], 214, token), MultiplayerInstallFailure.WrongBuild);
        await Failure(() => MultiplayerComponentInstaller.InstallAsync(root, args[1], null, token), MultiplayerInstallFailure.Conflict);
        Check(File.ReadAllText(client) == "new client" && File.ReadAllText(host) == "new host", "foreign untouched");
    }
    Console.WriteLine("Multiplayer component checks passed");
}
finally
{
    Directory.Delete(root, true);
}

namespace LauncherVI.Engine
{
    internal static class LauncherHttpAccess
    {
        internal static HttpClient PackageClient { get; } = new(new FakeHandler());

        private sealed class FakeHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (request.RequestUri?.AbsoluteUri != "https://fastermp.app/downloads/sixm-mod-p11.zip")
                    throw new InvalidOperationException("Unexpected URL");
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent("unsigned") });
            }
        }
    }
}
