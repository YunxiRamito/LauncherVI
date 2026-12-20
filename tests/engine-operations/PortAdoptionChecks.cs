using System.Security.Cryptography;
using LauncherVI.Engine;

internal static class PortAdoptionChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        string adoptRoot = Path.Combine(root, "port-adoption");
        string portsDir = Path.Combine(adoptRoot, "ports");
        string registeredDir = Path.Combine(portsDir, "skuza-oss_vodka", "20261215_1", "nvidia");
        string unregisteredDir = Path.Combine(portsDir, "manual-drop");
        string externalDir = Path.Combine(adoptRoot, "external-anywhere", "my-larp-build");
        Directory.CreateDirectory(registeredDir);
        Directory.CreateDirectory(unregisteredDir);
        Directory.CreateDirectory(externalDir);

        byte[] officialExeBytes = "MZ-official-vodka-exe-payload"u8.ToArray();
        byte[] customExeBytes = "MZ-custom-external-exe-payload"u8.ToArray();
        string officialSha = Convert.ToHexString(SHA256.HashData(officialExeBytes)).ToLowerInvariant();

        File.WriteAllBytes(Path.Combine(registeredDir, "larp.exe"), officialExeBytes);
        File.WriteAllBytes(Path.Combine(unregisteredDir, "larp.exe"), officialExeBytes);
        File.WriteAllBytes(Path.Combine(externalDir, "game.exe"), customExeBytes);

        var catalog = new RepositoryCatalog
        {
            Repositories =
            [
                new RepositoryRecord
                {
                    Repo = "skuza-oss/vodka",
                    Versions =
                    [
                        new RepositoryVersion
                        {
                            Name = "20261215_1",
                            Label = "v0.7.7.1",
                            Builds =
                            [
                                new RepositoryBuild
                                {
                                    Id = "nvidia",
                                    Asset = new RepositoryBuildAsset
                                    {
                                        AssetId = "a1",
                                        FileName = "larp.exe",
                                        EntryPoint = "larp.exe",
                                        SizeBytes = officialExeBytes.Length,
                                        Sha256 = officialSha,
                                    },
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        var existingBuilds = new List<InstalledBuild>
        {
            new()
            {
                Repo = "skuza-oss/vodka",
                Version = "20261215_1",
                BuildId = "nvidia",
                Directory = registeredDir,
                FileName = "larp.exe",
                SizeBytes = officialExeBytes.Length,
                Sha256 = officialSha,
                InstalledAt = "2026-12-15T00:00:00Z",
            },
        };
        var existingPorts = new Dictionary<string, InstalledPort>(StringComparer.OrdinalIgnoreCase);

        var scanned = LauncherPortAdoption.ScanUnregisteredPorts(portsDir, catalog, existingBuilds, existingPorts);
        check(scanned.Count == 1
            && string.Equals(scanned[0].Directory, unregisteredDir, StringComparison.OrdinalIgnoreCase)
            && scanned[0].MatchedByHash
            && scanned[0].SuggestedRepo == "skuza-oss/vodka"
            && scanned[0].SuggestedVersion == "20261215_1"
            && scanned[0].SuggestedBuildId == "nvidia",
            "ScanUnregisteredPorts skips registered folders and matches unregistered folder by EXE SHA-256");

        var externalCandidate = LauncherPortAdoption.InspectDirectory(externalDir, catalog);
        check(externalCandidate is not null
            && !externalCandidate.MatchedByHash
            && externalCandidate.RelativeExe == "game.exe"
            && externalCandidate.SuggestedVersion == "my-larp-build",
            "InspectDirectory inspects arbitrary local folders outside ports/ and falls back when hash is unknown");

        InstalledPort? savedPort = null;
        var settings = new LauncherSettings();
        var outcome = LauncherPortAdoption.Adopt(
            "skuza-oss/vodka",
            "custom-v1",
            externalDir,
            Path.Combine(externalDir, "game.exe"),
            "adopt",
            catalog,
            settings,
            externalCandidate!.Sha256,
            p => savedPort = p);
        var recordedBuild = LauncherInstalledBuilds.Find("skuza-oss/vodka", "custom-v1", "adopt");
        check(outcome.Ok
            && recordedBuild is { Repo: "skuza-oss/vodka", Version: "custom-v1", Source: "adopt", FileName: "game.exe" }
            && savedPort is { Repo: "skuza-oss/vodka", Version: "custom-v1", IsAdopted: true, Exe: "game.exe" }
            && string.Equals(savedPort.PortDir, externalDir, StringComparison.OrdinalIgnoreCase),
            "Adopt registers both InstalledBuild and InstalledPort with Source=adopt for external directories");

        var registeredPort = LauncherRuntime.RegisterInstalledPort(settings, "skuza-oss/vodka", recordedBuild!, null);
        check(registeredPort.IsAdopted,
            "RegisterInstalledPort preserves Source=adopt when switching to an adopted build");

        const string repo = "skuza-oss/vodka";
        string snapshot = File.ReadAllText(LauncherInstalledBuilds.StoreFile);
        PortAdoptOutcome Attempt(string dir, string version, string exe, string? hash = null) =>
            LauncherPortAdoption.Adopt(repo, version, dir, exe, "adopt", catalog, settings, hash,
                _ => throw new IOException("simulated settings failure"));
        check(Attempt(externalDir, "custom-v1", "game.exe").Error == "simulated settings failure"
            && Attempt(externalDir, "other", "game.exe").Error == "simulated settings failure"
            && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == snapshot,
            "failed settings writes restore both replaced and newly inserted build records");
        using (LauncherRuntime.PortOperation.TryEnter())
            check(Attempt(externalDir, "busy", "game.exe").ErrorKey == "repoAdoptBusy",
                "adoption respects the launch and removal lock");
        check(Attempt(externalDir, "v2", "gone.exe").ErrorKey == "repoAdoptChanged"
            && Attempt(externalDir, "v2", "game.exe", officialSha).ErrorKey == "repoAdoptChanged",
            "missing selection and changed contents cannot silently fall back to another EXE");
        string deep = Path.Combine(adoptRoot, "deep");
        Directory.CreateDirectory(Path.Combine(deep, "a", "b", "c"));
        File.WriteAllBytes(Path.Combine(deep, "a", "b", "c", "main.exe"), officialExeBytes);
        var nested = LauncherPortAdoption.InspectDirectory(deep, catalog);
        check(nested?.RelativeExe == "a/b/c/main.exe" && nested.Executables.Contains(nested.RelativeExe),
            "the selected deep executable is also available in the picker");
        check(Attempt(deep, "custom-v1", "a/b/c/main.exe").ErrorKey == "repoAdoptConflict"
            && File.ReadAllText(LauncherInstalledBuilds.StoreFile) == snapshot,
            "conflicting adoption preserves the previous installation");
        File.WriteAllText(Path.Combine(deep, "other.exe"), "other");
        check(LauncherPortAdoption.InspectDirectory(deep, catalog, "other.exe") is { MatchedByHash: false }
            && LauncherPortAdoption.InspectDirectory(deep, catalog, "missing.exe") is null,
            "explicit selection is re-inspected and cannot inherit an official match");

        var badRoot = LauncherPortAdoption.Adopt("skuza-oss/vodka", "v1", Path.GetPathRoot(root)!, null, null, catalog, settings, null, _ => { });
        check(!badRoot.Ok, "Adopt rejects root drive directories");

        string emptyDir = Path.Combine(adoptRoot, "no-exe");
        Directory.CreateDirectory(emptyDir);
        var noExe = LauncherPortAdoption.Adopt("skuza-oss/vodka", "v1", emptyDir, null, null, catalog, settings, null, _ => { });
        check(!noExe.Ok, "Adopt rejects directories without any executable");
    }
}
