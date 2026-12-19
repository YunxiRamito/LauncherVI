using LauncherVI.Engine;

internal static class OldShaderChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string root = LauncherPaths.DefaultPortsDir;
        string Cache(string version) => Path.Combine(root, "test-port", version, "home", "cache");
        string Put(string version, string relative)
        {
            string file = Path.Combine(Cache(version), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "original");
            return file;
        }
        string first = Put("1.0", "shaders/a.bin");
        string second = Put("1.0", "shaders/sub/b.dxil");
        string source = Put("1.0", "shaders/src.hlsl");
        string index = Put("1.0", "pipelines/known-pipelines.bin");
        string active = Put("2.0", "shaders/active.bin");
        string known = Put("1.2", "shaders/installed.bin");
        string latest = Put("9.0", "shaders/new.bin");
        Put("1.0-beta", "shaders/beta.bin");
        string shared = Path.Combine(root, "test-port", "home", "cache", "shaders");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "shared.bin"), "original");
        var plan = LauncherDataCleanup.Scan(root, new Dictionary<string, IReadOnlyCollection<string>> { ["test-port"] = ["1.2","2.0"] });
        string Status(string version, params string[] excluded) =>
            OldShaderFiles.Eligibility(plan, "test-port", version, "2.0", "1.3", ["1.2"], excluded, out _);
        check(Status("2.0") == "current_or_registered" && Status("1.2") == "current_or_registered" &&
            Status("1.3") == "current_or_registered", "protect active, selected and registered versions");
        check(Status("9.0") == "protected_or_latest" && Status("1.0-beta") == "not_proven_older",
            "protect latest and ambiguous version");
        check(Status("../home") != "available" && Status("1.0", Cache("1.0")) == "protected_path" &&
            Status("1.0", Path.Combine(Cache("1.0"), "shaders")) == "protected_path", "deny traversal and protected overlaps");
        check(Status("1.0") == "available", "exact old version is available");
        var item = plan.Removable.Single(i => i.Version == "1.0" && i.PortName == "test-port");
        OldShaderSnapshot Preview() => OldShaderFiles.Preview(item, false, default);
        var before = Preview();
        check(before.Files == 2 && before.Bytes == 16 && File.Exists(first), "preview counts compiled files only");
        check(OldShaderFiles.Clear(item, false, before, () => false, default).Files == 0 && File.Exists(first),
            "lost approval cannot delete");
        File.WriteAllText(second, "changed");
        check(OldShaderFiles.Clear(item, false, before, () => true, default).Status == "target_changed" &&
            File.Exists(first), "stale preview cannot delete");
        var fresh = Preview();
        using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.Read))
            check(OldShaderFiles.Clear(item, false, fresh, () => true, default).Status == "file_busy" &&
                File.Exists(first), "locked file blocks the whole selection");
        var result = OldShaderFiles.Clear(item, false, fresh, () => true, default);
        check(result.Status == "completed" && result.Files == 2 && result.Bytes == 15 && !File.Exists(first) &&
            !File.Exists(second), "clear exactly approved files");
        check(new[] { active, known, latest, index, source, Path.Combine(shared,"shared.bin") }.All(File.Exists),
            "preserve sources, indexes, installed, shared and newest");

        // Larp v2 nested pipelines/blobs/<2hex>/<32hex> + warm-manifest-v2-*.bin cleanup
        string larpHexBlob = Put("1.0", "pipelines/blobs/ab/0123456789abcdef0123456789abcdef");
        string larpManifestV2 = Put("1.0", "pipelines/blobs/warm-manifest-v2-deadbeef.bin");
        string larpCreated = Put("1.0", "pipelines/created-pipelines.bin");
        var larpSnap = OldShaderFiles.Preview(item, true, default);
        check(larpSnap.Files == 2 && File.Exists(larpHexBlob) && File.Exists(larpManifestV2),
            "larp old-shader preview counts extensionless hex blobs and warm-manifest-v2 under pipelines/blobs");
        var larpCleared = OldShaderFiles.Clear(item, true, larpSnap, () => true, default);
        check(larpCleared.Status == "completed" && larpCleared.Files == 2
            && !File.Exists(larpHexBlob) && !File.Exists(larpManifestV2) && File.Exists(larpCreated),
            "larp old-shader clear deletes pipelines/blobs hex files and manifest-v2 while keeping created-pipelines.bin");
    }
}
