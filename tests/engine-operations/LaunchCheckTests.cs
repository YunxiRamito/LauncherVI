using System.Security.Cryptography;
using LauncherVI.Engine;

internal static class LaunchCheckTests
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string port = Path.Combine(root, "preflight");
        Directory.CreateDirectory(port);
        byte[] bytes = [7, 12, 23];
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        var extra = new RepositoryExtra
        {
            Id = "runtime", Required = true, Target = "{installDir}",
            Source = new RepositoryExtraSource
            {
                Kind = "files",
                Files = [new RepositoryExtraFile { Url = "https://example.invalid/runtime.dll", Sha256 = sha }],
            },
        };
        var version = new RepositoryVersion
        {
            Name = "v1", Retired = true, Extras = [extra],
            Launch = new RepositoryLaunchSpec { Executable = "port.exe", Arguments = ["{gameExe}"] },
        };
        var record = new RepositoryRecord { Versions = [version] };
        check(RepositoryLaunchCheck.FindVersion(record, "V1") == version &&
              RepositoryLaunchCheck.FindVersion(record, "v2") is null, "preflight uses the exact local version only");
        check(RepositoryLaunchCheck.ContractKey(version) == "repoCheckSnapshot" &&
              RepositoryLaunchCheck.ContractKey(null) == "repoCheckContractUnknown" &&
              RepositoryLaunchCheck.ContractKey(new()) == "repoCheckNoLaunch", "preflight distinguishes missing launches and snapshots");
        check(RepositoryLaunchCheck.GameKey(version, "", "") == "repoCheckGameUnset" &&
              RepositoryLaunchCheck.GameKey(version, port, "") == "repoCheckGameMissing", "preflight distinguishes missing executable and unset path");
        File.WriteAllBytes(Path.Combine(port, LauncherGameAssets.ScarlettExecutable), bytes);
        check(RepositoryLaunchCheck.GameKey(version, port, "absent.exe") == "repoCheckGameFound" &&
              RepositoryLaunchCheck.GameKey(version, port, "../outside.exe") == "repoCheckGameUnknown",
              "preflight checks conventional game executable without following outside paths");
        Task<string> Extras(RepositoryVersion? item) =>
            RepositoryLaunchCheck.RequiredKeyAsync(item, port, CancellationToken.None);
        check(await Extras(null) == "repoCheckExtrasUnknown" && await Extras(new()) == "repoCheckNoExtras" &&
              await Extras(new() { InvalidRequiredExtras = true }) == "repoCheckExtrasInvalid", "preflight distinguishes unknown, undeclared and invalid");
        string file = Path.Combine(port, "runtime.dll");
        check(await Extras(version) == "repoCheckExtrasMissing" && !File.Exists(file), "preflight does not install missing files");
        File.WriteAllBytes(file, [0]);
        check(await Extras(version) == "repoCheckExtrasFailed" && File.ReadAllBytes(file).SequenceEqual(new byte[] { 0 }),
              "preflight reports mismatches without repair");
        File.WriteAllBytes(file, bytes);
        check(await Extras(version) == "repoCheckExtrasVerified", "preflight verifies SHA-256");
        var optional = new RepositoryVersion
        {
            Extras = [new RepositoryExtra { Id = "mingw-runtime", Target = "{installDir}", Source = extra.Source }],
        };
        Task<string?> Runtime(RepositoryVersion item) =>
            RepositoryLaunchCheck.OptionalRuntimeKeyAsync(item, port, CancellationToken.None);
        check(await Extras(optional) == "repoCheckNoExtras" && await Runtime(optional) == "repoCheckRuntimeVerified"
              && await Runtime(version) is null, "preflight keeps optional MinGW separate");
        File.WriteAllBytes(file, [4, 5, 6]);
        check(await Runtime(optional) == "repoCheckRuntimeFailed", "preflight checks optional MinGW bytes");
        File.Delete(file);
        check(await Runtime(optional) == "repoCheckRuntimeMissing" && !File.Exists(file), "preflight does not install optional MinGW");
        var ambiguous = new RepositoryVersion { Extras = [optional.Extras[0], optional.Extras[0]] };
        check(await Runtime(ambiguous) == "repoCheckRuntimeUnknown", "ambiguous optional MinGW never reported as verified");
        try
        {
            await RepositoryLaunchCheck.RequiredKeyAsync(version, port, new CancellationToken(canceled: true));
            check(false, "preflight must respect cancellation");
        }
        catch (OperationCanceledException) { check(true, "preflight respects cancellation"); }
    }
}
