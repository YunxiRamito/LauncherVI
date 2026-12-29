using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using static LauncherVI.Mcp.McpEnvironmentProbe;

internal static class EnvironmentDiagnosticsChecks
{
    internal static void Run()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        string root = Directory.CreateTempSubdirectory("environment-probe-").FullName;
        try
        {
            string exe = Path.Combine(root, "port.exe");
            byte[] bytes = [0, 1, 2, 3];
            File.WriteAllBytes(exe, bytes);
            File.WriteAllBytes(Path.Combine(root, LauncherGameAssets.ScarlettExecutable), bytes);
            File.WriteAllBytes(Path.Combine(root, LauncherGameAssets.Archives[0]), []);
            var directory = DirectorySummary(root, default);
            Check((bool)directory["executablePresent"]! && (int)directory["emptyFiles"]! == 1 &&
                directory["missingArchives"]!.AsArray().Count == LauncherGameAssets.Archives.Length - 1 &&
                directory["missingTitleDlls"]!.AsArray().Count == LauncherGameAssets.TitleDlls.Length,
                "Missing and empty files must be counted separately.");
            using var chain = Pin(root);
            var folder = chain.Directory;
            string digest = Convert.ToHexString(SHA256.HashData(bytes));
            JsonObject VerifyExe(string fileName, string expected) => Verify(folder, fileName, bytes.Length, expected, default);
            Check(VerifyExe("port.exe", digest)["state"]!.ToString() == "matched" &&
                VerifyExe("port.exe", digest)["gameArchives"]!.ToString() == "not_checked",
                "A matching port hash cannot certify game archives.");
            Check(VerifyExe("port.exe", new string('0', 64))["reason"]!.ToString() == "sha256_mismatch" &&
                VerifyExe("missing.exe", digest)["reason"]!.ToString() == "missing_executable",
                "Missing files and incorrect content need distinct evidence.");
            foreach (string invalid in new[] { @"..\outside.exe", @"C:\outside.exe", "port.exe:alt", "CON.exe" })
                Check(VerifyExe(invalid, digest)["state"]!.ToString() == "not_checked", "Rejected a non-leaf executable.");
            try
            {
                using var denied = Pin(Path.Combine(root, ".ssh", "private"));
                throw new InvalidOperationException("Protected directories must stay inaccessible.");
            }
            catch (McpFileFault fault) when (fault.Code == "unsafe_path") { }

            var inventory = new Inventory(Result("not_found"), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            JsonObject Scan(Window? window, Inventory? records = null) => Mods(folder, root, records ?? inventory, window, default);
            var initial = Scan(null);
            Check(initial["pluginCandidates"]!["state"]!.ToString() == "not_found" &&
                initial["loadEvidence"]!["state"]!.ToString() == "not_checked",
                "An empty candidate list and an unexamined run must remain distinct.");
            string vise = Directory.CreateDirectory(Path.Combine(root, "bin", "vise")).FullName;
            string plugins = Directory.CreateDirectory(Path.Combine(vise, "plugins")).FullName;
            string manual = Path.Combine(plugins, "PERSONAL.asi");
            File.WriteAllBytes(manual, bytes);
            File.WriteAllBytes(Path.Combine(plugins, "disabled.asi.disabled"), bytes);
            File.WriteAllBytes(Path.Combine(root, "system.dll"), bytes);
            File.WriteAllBytes(Path.Combine(root, "dxgi.dll"), bytes);
            File.WriteAllBytes(Path.Combine(vise, "vise_core.dll"), bytes);
            string log = Path.Combine(vise, "vise.log");
            var end = new DateTimeOffset(2026, 12, 29, 12, 30, 00, TimeSpan.Zero);
            var run = new Window(end.AddMinutes(-1), end);
            File.WriteAllText(log, "2026-12-28T12:29:58Z Loaded plugin PERSONAL.asi\n" +
                "2026-12-29T12:29:58Z Failed to load plugin PERSONAL.asi\nLoaded plugin PERSONAL.asi\n");
            var probe = Scan(run);
            Check((int)probe["pluginCandidates"]!["count"]! == 1 &&
                (int)probe["pluginCandidates"]!["possibleLoaderFiles"]! == 2 &&
                (int)probe["pluginCandidates"]!["unregistered"]! == 1 &&
                (int)probe["loadEvidence"]!["markers"]! == 0, "Old, failed or untimed markers must not count.");
            File.AppendAllText(log, "2026-12-29T12:29:58Z [info] Loaded plugin PERSONAL.asi\n");
            inventory.Paths!.Add(manual);
            var found = Scan(run);
            Check((int)found["pluginCandidates"]!["unregistered"]! == 0 &&
                (int)found["loadEvidence"]!["markers"]! == 1 &&
                !(bool)found["loadEvidence"]!["provesCause"]!, "A marker is evidence only.");
            Check(!found.ToJsonString().Contains("PERSONAL") && !found.ToJsonString().Contains(root, StringComparison.Ordinal),
                "Do not return log lines, file names or local paths.");
            var failed = Scan(run, new Inventory(Result("failed"), null));
            Check(failed["pluginCandidates"]!["unregistered"] is null && failed["state"]!.ToString() == "partial",
                "A failed inventory cannot identify manually installed candidates.");
            try
            {
                Verify(folder, "port.exe", bytes.Length, digest, new CancellationToken(true));
                throw new InvalidOperationException("Cancellation was ignored.");
            }
            catch (OperationCanceledException) { }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
