using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.Win32.SafeHandles;

bool focused = args.Length == 2 && args[1] == "--downloads-and-saves";
bool extrasOnly = args.Length == 2 && args[1] == "--extras";
bool shadersOnly = args.Length == 2 && args[1] == "--shaders-only";
bool backupsOnly = args.Length == 2 && args[1] == "--save-backups";
bool foldersOnly = args.Length == 2 && args[1] == "--save-folders";
bool routesOnly = args.Length == 2 && args[1] == "--save-routes";
bool interopOnly = args.Length == 2 && args[1] == "--cnf-interop";
bool workshopSavesOnly = args.Length == 2 && args[1] == "--workshop-saves";
bool flyoutOnly = args.Length == 2 && args[1] == "--flyout-ini";
bool portOnly = args.Length == 2 && args[1] == "--port-operation";
bool presetsOnly = args.Length == 2 && args[1] == "--presets";
bool tarOnly = args.Length == 2 && args[1] == "--tar-only";
if ((args.Length != 1 && !focused && !extrasOnly && !shadersOnly && !backupsOnly && !foldersOnly && !routesOnly && !interopOnly && !workshopSavesOnly && !flyoutOnly && !portOnly && !presetsOnly && !tarOnly) || !Path.IsPathFullyQualified(args[0]))
    throw new ArgumentException("Pass an absolute temporary test directory on the project drive [--downloads-and-saves|--extras|--shaders-only|--save-backups|--save-folders|--save-routes|--cnf-interop|--workshop-saves|--flyout-ini|--port-operation|--presets|--tar-only].");

// Never clean the caller's directory. Each run owns only this fresh child.
string root = Path.Combine(Path.GetFullPath(args[0]), $"engine-checks-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
// 在任何 LauncherPaths 访问之前锁定数据目录，保证 launcher-builds.json 等测试写入完全隔离在临时目录内。
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(root, "launcher-data"));
int passed = 0;

// ---- 中断的目录替换恢复 ---------------------------------------------------------
// ReplaceDirectory 是「旧目录改名 .rollback-<guid> → 暂存目录改名进来 → 删备份」。
// 中间断电会留下 <name>.rollback-<guid>，而存档槽的匹配规则只认 <name>：
// 槽位从列表里凭空消失，且没有任何启动期清扫。
void TestInterruptedReplacementRecovery()
{
    string savesRoot = Path.Combine(root, "saves-recover");
    Directory.CreateDirectory(savesRoot);

    // 目标缺失：备份就是唯一的一份数据，必须移回去。
    string slotA = Path.Combine(savesRoot, "slot-a");
    string backupA = slotA + ".rollback-0123456789abcdef";
    Directory.CreateDirectory(backupA);
    File.WriteAllText(Path.Combine(backupA, "save.dat"), "x");
    int recovered = LauncherPaths.RecoverInterruptedReplacements(savesRoot);
    Check(Directory.Exists(slotA) && !Directory.Exists(backupA), "中断的目录替换被恢复成原目录");
    Check(File.Exists(Path.Combine(slotA, "save.dat")), "恢复后的目录带着原数据");
    Check(recovered == 1, "恢复计数为 1");

    // 目标已存在：备份是替换完成后的旧副本，清掉即可。
    string slotB = Path.Combine(savesRoot, "slot-b");
    string backupB = slotB + ".rollback-fedcba9876543210";
    Directory.CreateDirectory(slotB);
    Directory.CreateDirectory(backupB);
    LauncherPaths.RecoverInterruptedReplacements(savesRoot);
    Check(Directory.Exists(slotB) && !Directory.Exists(backupB), "目标已存在时多余备份被清理");

    // 不匹配的目录名不能被误动。
    string unrelated = Path.Combine(savesRoot, "notes.rollback");
    Directory.CreateDirectory(unrelated);
    LauncherPaths.RecoverInterruptedReplacements(savesRoot);
    Check(Directory.Exists(unrelated), "不符合 .rollback-<guid> 形态的目录不动");
}

void TestShaderCleanup()
{
    string cache = Path.Combine(root, "shader-cache");
    string Put(string relative)
    {
        string file = Path.Combine(cache, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        return file;
    }

    Check(LauncherShaderCleanup.Clear(cache, false).Files == 0 && !Directory.Exists(cache),
        "absent shader cache is a no-op");
    string shader = Put("shaders/gpu/abc.bin");
    string library = Put("pipelines/host-pipelines.bin");
    string done = Put("pipelines/warm-done.txt");
    string index = Put("pipelines/known-pipelines.bin");
    string save = Put("saves/slot1");
    string unrelated = Put("notes.txt");
    string other = Put("per-version/another/1/shaders/keep");
    string blob = Put("blobs-gpu/abc.blob");
    string source = Put("shaders/gpu/source.hlsl");
    string note = Put("blobs-gpu/notes.txt");
    string manifest = Put("warm-manifest-v1.bin");
    string drawn = Put("drawn-pipelines.txt");
    bool Rejected(string path, params string[] protect)
    {
        try { LauncherShaderCleanup.Clear(path, false, protect); }
        catch (InvalidOperationException) { return true; }
        return false;
    }
    Check(Rejected(cache, Path.GetDirectoryName(save)!) && File.Exists(shader), "reject protected folders before cleanup");
    Check(Rejected(Path.Combine(cache, "shaders", "..")) && File.Exists(shader), "reject parent traversal before cleanup");
    var normal = LauncherShaderCleanup.Clear(cache, false);
    Check(normal is { Files: 3, Bytes: 9, Failed: 0 } && !File.Exists(shader) && !File.Exists(library) && !File.Exists(done),
        "clear translated shaders and generated pipelines");
    Check(new[] { index, save, unrelated, other, blob, manifest, drawn }.All(File.Exists),
        "preserve pipeline inputs, other caches and unrelated files");
    Check(LauncherShaderCleanup.Clear(cache, false).Files == 0, "repeat shader cleanup is harmless");
    Check(LauncherShaderCleanup.Clear(cache, true).Files == 2 && !File.Exists(blob) && !File.Exists(manifest) && File.Exists(drawn),
        "clear Larp blobs and manifest but retain input lists");
    Check(File.Exists(note) && File.Exists(source), "keep notes and shader source inside cache directories");
    if (OperatingSystem.IsWindows())
    {
        string locked = Put("shaders/locked.bin");
        using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        Check(LauncherShaderCleanup.Clear(cache, false).Failed > 0 && File.Exists(locked),
            "report locked cache files instead of claiming success");
    }

    // Auto-prune oldest shaders when total size exceeds threshold
    string pruneRootA = Path.Combine(root, "prune-cache-a");
    string pruneRootB = Path.Combine(root, "prune-cache-b");
    string PutSized(string baseDir, string relative, int size, DateTime utcTime)
    {
        string file = Path.Combine(baseDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[size]);
        File.SetLastWriteTimeUtc(file, utcTime);
        return file;
    }

    var now = DateTime.UtcNow;
    string old1 = PutSized(pruneRootA, "shaders/old1.dxil", 40, now.AddDays(-10));
    string old2 = PutSized(pruneRootB, "blobs-gpu/old2.blob", 40, now.AddDays(-5));
    string newer = PutSized(pruneRootA, "shaders/newer.dxil", 40, now.AddDays(-1));
    string keepIndex = PutSized(pruneRootA, "pipelines/known-pipelines.bin", 100, now.AddDays(-30));
    string keepSource = PutSized(pruneRootA, "shaders/source.hlsl", 100, now.AddDays(-30));

    var sizes = LauncherShaderCleanup.MeasureRoots([pruneRootA, Path.Combine(pruneRootA, "shaders"), pruneRootA]).ToList();
    Check(sizes.Count == 2 && sizes.Sum(x => x.Bytes) == LauncherPaths.DirSize(pruneRootA),
        "nested roots and repeated roots count each file once, including files outside the child");
    var targets = new HashSet<string>();
    var preview = LauncherShaderCleanup.PruneOldest([pruneRootA, pruneRootB, pruneRootA], 60,
        preview: true, affectedDirectories: targets);
    Check(preview is { Files: 2, FreedBytes: 80, RemainingBytes: 40 } && targets.Count == 2,
        "prune preview uses the same eligible files and watermark as execution");
    Check(LauncherShaderCleanup.PreviewClear(pruneRootB, true).Bytes == 40,
        "clear preview includes only eligible files and preserves them");
    var under = LauncherShaderCleanup.PruneOldest([pruneRootA, pruneRootB], maxBytes: 200);
    Check(under is { Files: 0, FreedBytes: 0, TotalBeforeBytes: 120, RemainingBytes: 120 },
        "auto-prune is a no-op when total shader cache is under limit");

    var pruned = LauncherShaderCleanup.PruneOldest([pruneRootA, pruneRootB], maxBytes: 60);
    Check(pruned.Files == 2 && pruned.FreedBytes == 80 && pruned.RemainingBytes == 40 && pruned.Failed == 0,
        "auto-prune deletes oldest compiled shaders across roots until under limit");
    Check(!File.Exists(old1) && !File.Exists(old2) && File.Exists(newer),
        "auto-prune removes oldest shaders first and preserves newest shaders");
    Check(File.Exists(keepIndex) && File.Exists(keepSource),
        "auto-prune preserves pipeline index and non-compiled shader source files");

    // VODKA / larp v2 layout: pipelines/blobs/<2hex>/<32hex> (extensionless) + warm-manifest-v2-*.bin
    string vodkaCache = Path.Combine(root, "vodka-v2-cache");
    string oldHexBlob = PutSized(vodkaCache, "pipelines/blobs/ab/0123456789abcdef0123456789abcdef", 40, now.AddDays(-10));
    string newHexBlob = PutSized(vodkaCache, "pipelines/blobs/cd/fedcba9876543210fedcba9876543210", 40, now.AddDays(-1));
    string manifestV2 = PutSized(vodkaCache, "pipelines/blobs/warm-manifest-v2-1234abcd.bin", 20, now.AddDays(-20));
    string createdPipes = PutSized(vodkaCache, "pipelines/created-pipelines.bin", 100, now.AddDays(-30));
    string createdShaders = PutSized(vodkaCache, "pipelines/created-shaders.bin", 100, now.AddDays(-30));
    string drawnPipes = PutSized(vodkaCache, "pipelines/drawn-pipelines.txt", 50, now.AddDays(-30));
    string blobReadme = PutSized(vodkaCache, "pipelines/blobs/readme.txt", 30, now.AddDays(-30));

    var vodkaPruned = LauncherShaderCleanup.PruneOldest([vodkaCache], maxBytes: 50);
    Check(vodkaPruned.Files == 1 && vodkaPruned.FreedBytes == 40 && vodkaPruned.RemainingBytes == 40 && vodkaPruned.Failed == 0
          && !File.Exists(oldHexBlob) && File.Exists(newHexBlob) && File.Exists(manifestV2)
          && File.Exists(createdPipes) && File.Exists(createdShaders) && File.Exists(drawnPipes) && File.Exists(blobReadme),
        "auto-prune removes oldest extensionless hex blob under pipelines/blobs while preserving active manifest-v2 and input lists");

    var vodkaCleared = LauncherShaderCleanup.Clear(vodkaCache, larp: true);
    Check(vodkaCleared.Files == 2 && vodkaCleared.Failed == 0
          && !File.Exists(newHexBlob) && !File.Exists(manifestV2)
          && File.Exists(createdPipes) && File.Exists(createdShaders) && File.Exists(drawnPipes) && File.Exists(blobReadme),
        "larp clear removes extensionless pipelines/blobs hex files and warm-manifest-v2 while preserving input lists and notes");

    // 存档槽名越界：删除入口必须拒绝带 .. 的 slotId（否则 DeleteTree 会删到槽位之外）
    string saveGuardRoot = Path.Combine(root, "saves-guard");
    string guardUser = Path.Combine(saveGuardRoot, "123456", "user1");
    string guardSlotDir = Path.Combine(guardUser, "SARC0001~0123456789abcdef");
    Directory.CreateDirectory(Path.Combine(guardSlotDir, "v1"));
    File.WriteAllText(Path.Combine(guardSlotDir, "v1", "0"), "x");
    string victimDir = Path.Combine(root, "victim-dir");
    Directory.CreateDirectory(victimDir);
    File.WriteAllText(Path.Combine(victimDir, "keep.txt"), "x");

    SaveOperationResult DeleteGuardSlot(string id) => LauncherSaves.DeleteSelectedSlot(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings),
        new LauncherSettings(), "owner/guard", saveGuardRoot, saveGuardRoot, id, () => true);
    var badSlot = DeleteGuardSlot("../../victim-dir");
    Check(!badSlot.Ok, "DeleteSelectedSlot rejects a slotId containing '..'");
    Check(Directory.Exists(victimDir) && Directory.Exists(guardSlotDir),
        "traversal slotId deletes neither the outside directory nor the real slot");

    var goodSlot = DeleteGuardSlot("SARC0001~0123456789abcdef");
    Check(goodSlot.Ok && !Directory.Exists(guardSlotDir), "a well-formed slotId still deletes normally");

    // 清理途中被叫停：玩家在清理多 GB 缓存时点了启动，必须立刻停手。
    string pruneRootC = Path.Combine(root, "prune-cache-c");
    for (int i = 0; i < 20; i++)
        PutSized(pruneRootC, $"shaders/f{i:00}.dxil", 10, now.AddDays(-20 + i));
    int stopChecks = 0;
    var stopped = LauncherShaderCleanup.PruneOldest([pruneRootC], maxBytes: 50, protectedPaths: null,
        shouldStop: () => ++stopChecks >= 16);
    // 每个文件复查一次，第 16 个进来时发现该停，所以已删 15 个、剩 5 个。
    Check(stopped.Files == 15 && Directory.GetFiles(Path.Combine(pruneRootC, "shaders")).Length == 5,
        "auto-prune stops within one poll window when the caller asks it to");
}

void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException("FAIL: " + name);
    passed += 1;
    Console.WriteLine("PASS: " + name);
}

async Task TestGameDirectoryProbeAsync()
{
    string box = Path.Combine(root, "game-dir-probe");
    Directory.CreateDirectory(box);
    string exe = LauncherGameAssets.ScarlettExecutable;

    Check(LauncherGameDirProbe.Inspect(string.Empty).State == GameDirectoryState.Unset,
        "blank game folder is reported as unset");
    Check(LauncherGameDirProbe.Inspect(Path.Combine(box, "absent")).State == GameDirectoryState.Missing,
        "absent game folder is reported as missing");

    // 只有主程序、没有归档：算「找到了」，但要提醒结构不完整。
    string ready = Path.Combine(box, "ready");
    Directory.CreateDirectory(ready);
    File.WriteAllBytes(Path.Combine(ready, exe), [0]);
    var probe = LauncherGameDirProbe.Inspect(ready);
    Check(probe.State == GameDirectoryState.Ready && probe.HasExecutable,
        "game executable at the root is accepted");
    Check(probe.MissingArchives.Count == LauncherGameAssets.Archives.Length && probe.ArchiveDirectory.Length == 0,
        "executable without archives carries a structure warning");

    // 归档与随附标题 DLL 齐了：结构没有问题，界面不该再提醒。
    foreach (string name in LauncherGameAssets.Archives)
        File.WriteAllBytes(Path.Combine(ready, name), [1]);
    foreach (string name in LauncherGameAssets.TitleDlls)
        File.WriteAllBytes(Path.Combine(ready, name), [1]);
    probe = LauncherGameDirProbe.Inspect(ready);
    Check(probe.State == GameDirectoryState.Ready && !probe.HasStructureWarning,
        "a complete game folder has no structure warning");

    // 解压多套一层：外层没有 exe，唯一的子目录里有。
    string outer = Path.Combine(box, "outer");
    string inner = Path.Combine(outer, "GTA VI");
    Directory.CreateDirectory(inner);
    File.WriteAllBytes(Path.Combine(inner, exe), [0]);
    probe = LauncherGameDirProbe.Inspect(outer);
    Check(probe.State == GameDirectoryState.Nested
          && string.Equals(probe.NestedDirectory, inner, StringComparison.OrdinalIgnoreCase)
          && string.Equals(probe.Executable, Path.Combine(inner, exe), StringComparison.OrdinalIgnoreCase),
        "one level too high is detected and the nested folder is offered");

    // 两套并列时无法替用户选：单独报「有多份」，让用户自己指到那一层。
    string twin = Path.Combine(outer, "copy");
    Directory.CreateDirectory(twin);
    File.WriteAllBytes(Path.Combine(twin, exe), [0]);
    {
        var flow = new LauncherVI.GameDirectorySelection();
        var writes = new List<string?>();
        bool Select(string? path) { writes.Add(path); return true; }
        var pendingPick = new TaskCompletionSource<string?>();
        var pendingSelection = flow.ChooseAsync(() => pendingPick.Task, () => true, Select, default);
        Check(await flow.ChooseAsync(() => throw new InvalidOperationException(), () => true, Select, default) is null,
            "game folder picker prevents reentry");
        pendingPick.SetResult(ready);
        await pendingSelection;
        Check(writes.SequenceEqual([ready]), "game folder applied once");
        await flow.ChooseAsync(() => Task.FromResult<string?>(outer), () => true, Select, default);
        Check(writes.Count == 1, "ambiguous folder not persisted");
        int checks = 0;
        Check(await flow.ChooseAsync(() => Task.FromResult<string?>(ready), () => ++checks < 3, Select, default) is null
            && writes.Count == 1, "late folder probe discarded");
        using var stop = new CancellationTokenSource();
        Check(await flow.ChooseAsync(() => { stop.Cancel(); return Task.FromResult<string?>(ready); },
            () => true, Select, stop.Token) is null && writes.Count == 1, "folder cancellation prevents persistence");
        var parent = Directory.CreateDirectory(Path.Combine(box, "single"));
        string child = parent.CreateSubdirectory("唯一").FullName;
        File.WriteAllBytes(Path.Combine(child, exe), [0]);
        await flow.ChooseAsync(() => Task.FromResult<string?>(parent.FullName), () => true, Select, default);
        Check(writes.SequenceEqual([ready, child]), "unique nested folder applied after cancellation");
        var preview = new LauncherVI.GameDirectorySelection.Preview();
        bool current = true;
        async Task Preview(string? path) => await preview.ChooseAsync(flow, () => Task.FromResult(path),
            () => true, () => current, _ => { }, default);
        await Preview(parent.FullName);
        Check(preview.Path == child && writes.Count == 2, "preview resolves child without saving");
        await Preview(null);
        Check(preview.Path == child, "picker cancellation retains preview");
        current = false;
        Check(!preview.Apply(Select) && writes.Count == 2, "obsolete preview cannot overwrite directory");
        current = true;
        await Preview(ready);
        Check(!preview.Apply(_ => false) && preview.Path == ready, "rejected save retains preview");
        Check(preview.Apply(Select) && !preview.Apply(Select) && writes.Count == 3, "confirmed preview applied once");
        await Preview(ready);
        await Preview(outer);
        Check(preview.Path is null && !preview.Apply(Select), "ambiguous selection clears preview");
    }
    Check(LauncherGameDirProbe.Inspect(outer).State == GameDirectoryState.Ambiguous,
        "two nested copies are reported as ambiguous instead of guessed");

    // 目录里只有别的 exe（安装包 / 启动器）：不能算找到主程序，
    // 否则检测说「通过」、启动前预检却还是「找不到游戏程序」。
    string stray = Path.Combine(box, "stray-exe");
    Directory.CreateDirectory(stray);
    File.WriteAllBytes(Path.Combine(stray, "setup.exe"), [0]);
    Check(LauncherGameDirProbe.Inspect(stray).State == GameDirectoryState.ExeMissing,
        "an unrelated exe is not mistaken for the game executable");

    string empty = Path.Combine(box, "empty");
    Directory.CreateDirectory(empty);
    Check(LauncherGameDirProbe.Inspect(empty).State == GameDirectoryState.ExeMissing,
        "a folder without the game executable is rejected");
}

async Task TestSaveBackupsAsync()
{
    string source = Path.Combine(root, "save-fixture");
    string dir = Path.Combine(root, "save-snapshots");
    var config = new LauncherSettings();
    config.Saves.BackupDir = dir;
    config.Saves.KeepBackups = 10;
    Directory.CreateDirectory(dir);
    string profile = Path.Combine(dir, "profile.zip");
    SaveFixture(source, "Player~0011223344556677", "profile");
    ZipFile.CreateFromDirectory(source, profile);
    Check(LauncherSaves.InspectBackup(profile) is { FileCount: 1, SlotCount: 0, TotalUncompressedBytes: 7,
            Status: "no_save_slots", SuspiciouslyEmpty: true }, "profile-only ZIP is distinguished from game progress");
    string broken = Path.Combine(dir, "broken.zip");
    File.WriteAllText(broken, "invalid");
    Check(LauncherSaves.InspectBackup(broken).Status == "invalid_zip", "malformed ZIP is reported independently");
    string empty = Path.Combine(dir, "empty.zip");
    using (ZipFile.Open(empty, ZipArchiveMode.Create)) { }
    Check(LauncherSaves.InspectBackup(empty) is { Status: "empty", SuspiciouslyEmpty: true }, "empty ZIP is flagged");

    string blob = SaveFixture(source, "SARC0001~1111111111111111", "");
    Check(!LauncherSaves.Backup(config, source).Ok && !LauncherSaves.Export(config, source, broken).Ok &&
          File.ReadAllText(broken) == "invalid", "empty progress cannot create a backup or overwrite an export");
    File.WriteAllText(blob, "aaa");
    var first = LauncherSaves.Backup(config, source, "before-import", automatic: true);
    Check(first.Ok && LauncherSaves.InspectBackup(first.File) is { FileCount: 2, SlotCount: 1,
        TotalUncompressedBytes: 10, Status: "ok", SuspiciouslyEmpty: false }, "small non-empty progress is valid");
    File.SetLastWriteTimeUtc(blob, DateTime.UtcNow.AddDays(-1));
    var duplicate = LauncherSaves.Backup(config, source, "before-restore", automatic: true);
    Check(duplicate.Ok && duplicate.File == first.File, "identical automatic saves reuse the last minute despite timestamp changes");
    File.WriteAllText(blob, "bbb");
    var changed = LauncherSaves.Backup(config, source, "before-import", automatic: true);
    Check(changed.Ok && changed.File != first.File && File.Exists(first.File), "same-size content changes are retained");
    File.SetLastWriteTimeUtc(changed.File, DateTime.UtcNow.AddMinutes(-2));
    var expired = LauncherSaves.Backup(config, source, "before-import", automatic: true);
    Check(expired.Ok && expired.File != changed.File, "after one minute a fresh automatic backup is created");
    var manual = LauncherSaves.Backup(config, source);
    Check(manual.Ok && manual.File != expired.File && Directory.GetFiles(dir, "saves-*.zip").Length == 4,
        "manual backup creates a distinct file even when identical");
    var page = LauncherSaves.ReadBackupHistory(config, 2, default);
    Check(page.Rows.Count == 2 && page.More && page.Rows[0].WrittenUtc >= page.Rows[1].WrittenUtc,
        "history shows the newest group checkpoints first and reports another page");
    var archiveRow = page.Rows[0];
    Check(LauncherSaves.MatchesBackupHistory(archiveRow, archiveRow.Info, config) &&
        !LauncherSaves.MatchesBackupHistory(archiveRow with { Bytes = archiveRow.Bytes + 1 }, archiveRow.Info, config),
        "history refuses a stale backup selection");
    config.Saves.Profile = 1;
    Check(!LauncherSaves.MatchesBackupHistory(archiveRow, archiveRow.Info, config) &&
        LauncherSaves.ReadBackupHistory(config, 12, default).Rows.Count == 0,
        "history and restore entries stay scoped to the selected save group");
    config.Saves.Profile = 0;

    string damaged = Path.Combine(dir, "damaged.zip");
    ZipFile.CreateFromDirectory(source, damaged, CompressionLevel.NoCompression, false);
    var raw = File.ReadAllBytes(damaged);
    raw[raw.AsSpan().IndexOf("bbb"u8)] ^= 0x01;
    File.WriteAllBytes(damaged, raw);
    Check(LauncherSaves.ReadBackupHistory(config, 12, default).Rows.All(entry => entry.File != damaged),
        "history excludes unrelated archives in a shared backup location");
    Check(LauncherSaves.InspectBackup(damaged).Status == "ok", "metadata inspection does not read payloads");
    string stale = Path.Combine(dir, "stale.zip");
    File.Copy(first.File, stale);
    using (var zip = ZipFile.Open(stale, ZipArchiveMode.Update))
        zip.CreateEntry("0009000000000001/test-user/SARC0001~1111111111111111/v2/0");
    Check(LauncherSaves.InspectBackup(stale).Status == "no_save_slots", "empty latest slot version hides old progress");
    config.Saves.KeepBackups = 1;
    foreach (var invalid in new[] { empty, broken, profile, damaged, stale })
    {
        var rejected = await LauncherSaves.RestoreBackupAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), config, invalid, source, null, CancellationToken.None);
        Check(!rejected.Ok && File.ReadAllText(blob) == "bbb" && Directory.GetFiles(dir, "saves-*.zip").Length == 4,
            $"rejecting {Path.GetFileName(invalid)} leaves current progress and backup rotation untouched");
    }
    File.WriteAllText(blob, "ccc");
    var restored = await LauncherSaves.RestoreBackupAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), config, first.File, source, null, CancellationToken.None);
    Check(restored.Ok && File.ReadAllText(blob) == "aaa" && File.Exists(first.File) &&
          Directory.GetFiles(dir, "*before-restore.zip").Length == 1, "restore protects both the selected and safety backups");
    Check(File.Exists(profile) && File.Exists(broken) && !Directory.GetFiles(dir, "*.tmp").Any(),
        "rotation preserves unrelated archives and temporary files are cleaned up");
    string ordered = Path.Combine(root, "backup-slot-order");
    var ordering = new LauncherSettings();
    ordering.Saves.BackupDir = Path.Combine(root, "backup-slot-history");
    string older = SaveFixture(ordered, "SARC0001~1111111111111111", "first");
    string newer = SaveFixture(ordered, "SARC0002~2222222222222222", "second");
    var now = DateTime.UtcNow;
    File.SetLastWriteTimeUtc(older, now.AddMinutes(-4));
    File.SetLastWriteTimeUtc(newer, now.AddMinutes(-2));
    var baseline = LauncherSaves.Backup(ordering, ordered, automatic: true);
    File.SetLastWriteTimeUtc(older, now.AddMinutes(-3));
    var sameOrder = LauncherSaves.Backup(ordering, ordered, automatic: true);
    Check(baseline.Ok && sameOrder.Ok && baseline.File == sameOrder.File,
        "changing timestamps without changing slot order still reuses an automatic backup");
    File.SetLastWriteTimeUtc(older, now);
    var reordered = LauncherSaves.Backup(ordering, ordered, automatic: true);
    Check(reordered.Ok && reordered.File != baseline.File, "changing active slot prevents stale backup reuse");
    using (var zip = ZipFile.OpenRead(reordered.File))
        Check(zip.Entries.OrderByDescending(e => e.LastWriteTime).First().FullName.Contains("SARC0001"),
            "the most recently activated slot is first after restoring timestamps");

    await TestSaveArchiveWorkerAsync();
    await TestRestoreSafetyAsync(first.File);
}

async Task TestSaveArchiveWorkerAsync()
{
    const string slot = "SARC0001~1111111111111111";
    string dir = Path.Combine(root, "archive-worker");
    string source = Path.Combine(dir, "source");
    string payload = SaveFixture(source, slot, "progress");
    string selected = Directory.GetParent(payload)!.Parent!.FullName;
    var config = new LauncherSettings();
    config.Saves.Dir = source;
    config.Saves.BackupDir = Path.Combine(dir, "history");
    config.Saves.KeepBackups = 2;
    Task<SaveOperationResult> Compete() =>
        LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => throw new Exception("Busy worker must skip the write"));
    using (LauncherRuntime.PortOperation.TryEnter())
        Check((await Compete()).FailureOperation == "SaveBusy", "a launcher operation blocks a queued archive");

    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    int caller = Environment.CurrentManagedThreadId;
    int worker = -1;
    var backup = LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () =>
    {
        worker = Environment.CurrentManagedThreadId;
        entered.Set();
        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        return LauncherSaves.Backup(config, source);
    });
    try
    {
        Check(entered.Wait(TimeSpan.FromSeconds(10)) && worker != caller && !backup.IsCompleted,
            "archive work can pause without blocking the calling thread");
        Check(LauncherRuntime.PortOperation.IsBusy && (await Compete()).FailureOperation == "SaveBusy",
            "a pending archive prevents a second write");
        using var mutex = new Mutex(false, @"Local\LauncherVI.SaveFolderImport");
        bool held = mutex.WaitOne(0);
        if (held) mutex.ReleaseMutex();
        Check(!held, "the archive worker owns the shared save mutation mutex");
    }
    finally { release.Set(); }
    var result = await backup;
    Check(result.Ok && !LauncherRuntime.PortOperation.IsBusy && LauncherSaves.InspectBackup(result.File).SlotCount == 1,
        "a completed worker publishes a verified backup and releases its lease");

    var failure = await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => throw new IOException("disk full"));
    Check(failure.FailureOperation == "SaveArchive" && !LauncherRuntime.PortOperation.IsBusy && File.ReadAllText(payload) == "progress",
        "an archive I/O failure is reported and a following operation can run");

    using var canceled = new CancellationTokenSource();
    int history = Directory.GetFiles(config.Saves.BackupDir, "*.zip").Length;
    try
    {
        await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => LauncherSaves.Backup(config, source, beforePublish: () =>
        {
            canceled.Cancel();
            canceled.Token.ThrowIfCancellationRequested();
            return null;
        }));
        throw new InvalidOperationException("A canceled archive must not be published");
    }
    catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
    Check(!LauncherRuntime.PortOperation.IsBusy &&
        Directory.GetFiles(config.Saves.BackupDir, "*.zip").Length == history &&
        !Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories).Any(),
        "canceling before publication preserves history, releases the lease and removes the staged backup");

    SaveFixture(source, "SARC0002~2222222222222222", "progress 2");
    string all = Path.Combine(dir, "all.zip");
    var full = await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => LauncherSaves.Export(config, source, all));
    Check(full.Ok && full.Imported == 2 && LauncherSaves.InspectBackup(all).SlotCount == 2,
        "a worker export includes all requested slots");
    string single = Path.Combine(dir, "single.zip");
    var one = await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => LauncherSaves.Export(config, source, single, [slot], selected));
    Check(one.Ok && one.Imported == 1 && LauncherSaves.InspectBackup(single).SlotCount == 1,
        "a selected worker export keeps the captured player and slot");
    byte[] previous = File.ReadAllBytes(single);
    var missing = await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () =>
        LauncherSaves.Export(config, source, single, [slot], selected + "-missing"));
    Check(!missing.Ok && File.ReadAllBytes(single).SequenceEqual(previous) && !LauncherRuntime.PortOperation.IsBusy &&
        !Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories).Any(),
        "a stale selection keeps the previous export intact and leaves no partial file");
}

async Task TestRestoreSafetyAsync(string archive)
{
    const string id = "SARC0001~1111111111111111";
    string dir = Path.Combine(root, "restore-guards");
    var config = new LauncherSettings();
    config.Saves.BackupDir = Directory.CreateDirectory(Path.Combine(dir, "history")).FullName;
    config.Saves.KeepBackups = 1;
    string prior = Path.Combine(config.Saves.BackupDir, "saves-20200101-000000.zip");
    File.Copy(archive, prior);
    bool HistoryIntact() => Directory.GetFileSystemEntries(config.Saves.BackupDir).SequenceEqual([prior]) &&
        File.ReadAllBytes(prior).SequenceEqual(File.ReadAllBytes(archive));
    Task<SaveOperationResult> Restore(string target, Action<string>? progress = null) =>
        LauncherSaves.RestoreBackupAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), config, archive, target, progress, CancellationToken.None);

    string damaged = Path.Combine(dir, "damaged");
    string healthy = SaveFixture(damaged, id, "recoverable");
    string v2 = Path.Combine(Directory.GetParent(healthy)!.Parent!.FullName, "v2");
    string empty = Path.Combine(Directory.CreateDirectory(v2).FullName, "0");
    File.WriteAllText(empty, "");
    Check(!(await Restore(damaged)).Ok && File.ReadAllText(healthy) == "recoverable" &&
        new FileInfo(empty).Length == 0 && HistoryIntact(), "restore protects older progress behind an empty latest version");
    string profileOnly = Path.Combine(dir, "profile");
    string profile = SaveFixture(profileOnly, "Player~0011223344556677", "player");
    Check(!(await Restore(profileOnly)).Ok && File.ReadAllText(profile) == "player" && HistoryIntact(),
        "restore preserves a profile-only destination");
    string interrupted = Path.Combine(dir, "interrupted");
    string displaced = SaveFixture(interrupted, id + $".rollback-{Guid.NewGuid():N}", "recover me");
    Check(!(await Restore(interrupted)).Ok && File.ReadAllText(displaced) == "recover me" && HistoryIntact(),
        "restore preserves an interrupted rollback directory");

    string target = Path.Combine(dir, "occupied");
    string current = SaveFixture(target, id, "current");
    bool Untouched() => File.ReadAllText(current) == "current" && HistoryIntact();
    using (LauncherRuntime.PortOperation.TryEnter())
        Check((await Restore(target)).FailureOperation == "SaveBusy" && Untouched(),
            "a competing port operation blocks restore and backup rotation");
    using var acquired = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var holder = Task.Factory.StartNew(() =>
    {
        using var mutex = new Mutex(false, @"Local\LauncherVI.SaveFolderImport");
        if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        try { acquired.Set(); release.Wait(TimeSpan.FromSeconds(20)); }
        finally { mutex.ReleaseMutex(); }
    }, TaskCreationOptions.LongRunning);
    try
    {
        Check(acquired.Wait(TimeSpan.FromSeconds(10)) && (await Restore(target)).FailureOperation == "SaveBusy" &&
            Untouched(), "a different thread holding the shared save mutex blocks restore");
        var blocked = await LauncherSaves.RunArchiveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), () => throw new Exception("Must skip write"));
        Check(blocked.FailureOperation == "SaveBusy" && !LauncherRuntime.PortOperation.IsBusy && Untouched(),
            "a different thread holding the shared save mutex blocks archive writes");
    }
    finally { release.Set(); await holder; }
    try
    {
        McpToolHelpers.Running = true;
        Check((await Restore(target)).FailureOperation == "SaveBusy" && Untouched(),
            "a running game blocks restore and automatic backup");
        McpToolHelpers.Running = false;
        int checks = 0;
        McpToolHelpers.OnCheck = () => McpToolHelpers.Running = ++checks == 3;
        Check((await Restore(target)).FailureOperation == "SaveBusy" && Untouched(),
            "a game starting during backup stops restore before publishing or rotating backups");
    }
    finally { McpToolHelpers.Running = false; McpToolHelpers.OnCheck = null; }
    Check((await Restore(target, _ => config.Saves.Dir = damaged)).FailureOperation == "SaveChanged" && Untouched(),
        "changing the configured destination invalidates the restore request");
    config.Saves.Dir = "";
    DateTime stamp = File.GetLastWriteTimeUtc(current);
    var changed = await Restore(target, _ =>
    {
        File.WriteAllText(current, "updated");
        File.SetLastWriteTimeUtc(current, stamp);
    });
    Check(changed.FailureOperation == "SaveChanged" && File.ReadAllText(current) == "updated" && HistoryIntact(),
        "same-size progress changed during extraction is preserved even with the same timestamp");
    foreach (bool exists in new[] { true, false })
    {
        string vacant = Path.Combine(dir, exists ? "empty" : "absent");
        if (exists) Directory.CreateDirectory(vacant);
        Check((await Restore(vacant)).Ok && File.ReadAllText(Path.Combine(vacant, Path.GetRelativePath(target, current))) == "aaa" &&
            HistoryIntact(), "a genuinely " + (exists ? "empty" : "missing") + " directory needs no safety backup");
    }

    const string ordinary = "DKSus17/Suspect", hook = "SavageCore/EngineHook";
    foreach (var (restored, preserved) in new[] { (ordinary, hook), (hook, ordinary) })
    {
        config.Ui.SelectedRepo = restored;
        foreach (string repo in new[] { restored, preserved })
        {
            config.Saves.ActiveSlots[repo] = id;
            config.Saves.PendingSlotSources[repo] = target;
            config.Saves.PendingSlotActivations[repo] = "pending";
        }
        var result = await LauncherSaves.RestoreBackupAsync(
            new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), config, archive,
            Path.Combine(dir, "separate-" + Path.GetFileName(restored)), null, default, persistSelection: () => true);
        Check(result.Ok && !config.Saves.ActiveSlots.ContainsKey(restored) &&
            !config.Saves.PendingSlotSources.ContainsKey(restored) && !config.Saves.PendingSlotActivations.ContainsKey(restored) &&
            config.Saves.ActiveSlots.GetValueOrDefault(preserved) == id &&
            config.Saves.PendingSlotSources.GetValueOrDefault(preserved) == target &&
            config.Saves.PendingSlotActivations.GetValueOrDefault(preserved) == "pending",
            $"restoring {restored} keeps pending selections for the separate {preserved} root");
    }
}

try
{
    if (tarOnly)
    {
        await TestTarAsync();
        Console.WriteLine($"PASS: {passed} TAR extraction checks");
        return;
    }
    if (presetsOnly)
    {
        PresetChecks.Run(Check);
        await LauncherVI.PresetClientChecks.RunAsync(Check);
        Console.WriteLine($"PASS: {passed} preset checks");
        return;
    }
    if (interopOnly || args.Length == 1)
    {
        await CnfInteropChecks.RunAsync(Path.Combine(root, "cnf-interop"), Check, includeExternal: interopOnly);
        if (interopOnly)
        {
            Console.WriteLine($"PASS: {passed} CNF container checks");
            return;
        }
    }
    if (workshopSavesOnly)
    {
        await WorkshopSaveChecks.Run(root, Check);
        Console.WriteLine($"PASS {passed} workshop save checks");
        return;
    }
    if (foldersOnly || args.Length == 1)
    {
        await SaveFolderChecks.Run(root, Check, SaveFixture);
        await WorkshopSaveChecks.Run(root, Check);
        if (foldersOnly)
        {
            Console.WriteLine($"PASS {passed} save folder checks");
            return;
        }
    }
    if (portOnly || args.Length == 1)
    {
        var gate = new LauncherPortOperation();
        var contenders = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(gate.TryEnter)));
        Check(contenders.Count(x => x is not null) == 1, "one port mutation owns the installation");
        var firstOwner = contenders.Single(x => x is not null)!;
        firstOwner.Dispose();
        try
        {
            using var nextOwner = gate.TryEnter();
            Check(nextOwner is not null, "completed mutation releases installation");
            firstOwner.Dispose();
            Check(gate.TryEnter() is null, "late disposal cannot release next owner");
            try { throw new OperationCanceledException(); }
            finally
            {
                await Task.Yield();
                Check(gate.TryEnter() is null, "async cancellation cleanup still owns installation");
            }
        }
        catch (OperationCanceledException) { }
        using (var update = gate.TryEnterUpdate())
        {
            using var peer = gate.TryEnterUpdate();
            Check(update != null && peer != null && gate.IsBusy, "updates share the installation");
            Check(gate.TryEnterLaunchWrite(update!) is null, "an update cannot authorize a launch save write");
            Check(gate.TryEnter() is null, "exclusive migration cannot overlap updates");
            peer!.Dispose();
            peer.Dispose();
            Check(gate.TryEnter() is null, "duplicate disposal does not release a parallel update");
        }
        Check(!gate.IsBusy, "last update releases the installation");
        using var afterCancel = gate.TryEnter();
        Check(afterCancel is not null, "unwound cancellation releases installation");
        Check(gate.TryEnterUpdate() is null, "updates cannot overlap an exclusive operation");
        using var other = new LauncherPortOperation().TryEnter();
        Check(gate.TryEnterLaunchWrite(firstOwner) is null && gate.TryEnterLaunchWrite(other!) is null,
            "only the current owner of this installation can authorize a save write");
        using (var write = gate.TryEnterLaunchWrite(afterCancel!))
        {
            Check(write is not null && gate.TryEnterLaunchWrite(afterCancel!) is null,
                "only one save transaction can use the launch lease");
            afterCancel!.Dispose();
            Check(gate.IsBusy && gate.TryEnterUpdate() is null && gate.TryEnter() is null,
                "closing the launcher cannot end exclusivity during a save rollback");
        }
        Check(!gate.IsBusy, "launch write releases the installation after rollback");
        if (portOnly)
        {
            Console.WriteLine($"PASS: {passed} port operation checks");
            return;
        }
    }
    if (flyoutOnly || args.Length == 1)
    {
        FlyoutIniChecks.Run(root, Check);
        if (flyoutOnly)
        {
            Console.WriteLine($"PASS: {passed} flyout INI checks");
            return;
        }
    }
    if (routesOnly || focused || backupsOnly || args.Length == 1)
    {
        await PortSaveRouteChecks.RunAsync(Path.Combine(root, "port-save-routes"), Check, SaveFixture);
        if (routesOnly)
        {
            Console.WriteLine($"PASS: {passed} port save route checks");
            return;
        }
    }
    if (!extrasOnly && !shadersOnly)
    {
        await TestSaveBackupsAsync();
        SaveActivationChecks.Run(root, Check, SaveFixture);
    }
    if (backupsOnly)
    {
        Console.WriteLine($"PASS: {passed} save backup checks");
        return;
    }
    if (extrasOnly)
    {
        var choices = new Dictionary<string, string> { [RepositoryExtras.UnchosenKey] = "mod:community.test,dlss" };
        Check(RepositoryExtras.MigrationExclusions(choices) == null, "clearing remember restores default migrations");
        choices[RepositoryExtras.RememberKey] = "1";
        Check(RepositoryExtras.MigrationExclusions(choices)?.SetEquals(["community.test"]) == true,
            "silent updates exclude only explicitly skipped mods");
        await TestExtrasAsync();
        Console.WriteLine($"PASS: {passed} extras checks");
        return;
    }
    TestShaderCleanup();
    if (OperatingSystem.IsWindows()) OldShaderChecks.Run(Check);
    if (shadersOnly)
    {
        Console.WriteLine($"PASS: {passed} shader checks");
        return;
    }
    await TestGameDirectoryProbeAsync();
    string download = Path.Combine(root, "optional.zip");
    await ServeDownloadAsync(async url =>
    {
        try
        {
            // The same timeout covers the initial loopback handshake and the body.
            // Leave headroom for cold startup before the fixture stalls after two bytes.
            await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
                idleTimeout: TimeSpan.FromSeconds(4));
            throw new InvalidOperationException("The stalled download completed.");
        }
        catch (IOException)
        {
            Check(!File.Exists(download) && File.Exists(download + ".part") &&
                await File.ReadAllTextAsync(download + ".part") == "ab",
                "stalled downloads keep the received bytes without publishing an incomplete archive");
        }
    }, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nab", stall: true);
    await ServeDownloadAsync(async url =>
    {
        await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abcd"u8)),
            idleTimeout: TimeSpan.FromSeconds(2));
        Check(await File.ReadAllTextAsync(download) == "abcd" && !File.Exists(download + ".part"),
            "the next mirror resumes the partial archive and verifies it before publishing");
    }, "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 2-3/4\r\nContent-Length: 2\r\n\r\ncd", expectedRange: "Range: bytes=2-");

    File.Move(download, download + ".part");
    await ServeDownloadAsync(async url =>
    {
        await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abcd"u8)),
            idleTimeout: TimeSpan.FromSeconds(2));
        Check(await File.ReadAllTextAsync(download) == "abcd" && !File.Exists(download + ".part"),
            "HTTP 416 recovers a completed partial only after its hash matches");
    }, "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */4\r\nContent-Length: 0\r\n\r\n", expectedRange: "Range: bytes=4-");

    const string repo = "TrustNo1/Darner";
    const string oldSlot = "SARC0001~1111111111111111";
    const string chosenSlot = "SARC0015~f3ad35e1a05a7da0";
    string sourceSaves = Path.Combine(root, "imported");
    string gameSaves = Path.Combine(root, "runtime");
    string archiveSaves = Path.Combine(root, "save-archive");
    string runtimeFile = SaveFixture(gameSaves, chosenSlot, "old runtime save");
    SaveFixture(sourceSaves, oldSlot, "previous selection");
    SaveFixture(archiveSaves, chosenSlot, "new save");
    string saveArchive = Path.Combine(root, "save.zip");
    ZipFile.CreateFromDirectory(archiveSaves, saveArchive);
    var settings = new LauncherSettings();
    settings.Saves.BackupDir = Path.Combine(root, "save-backups");
    var import = await LauncherSaves.ImportArchiveAsync(settings, saveArchive, sourceSaves, null, CancellationToken.None);
    Check(import.Ok && import.Slots.Select(slot => slot.Id).SequenceEqual([chosenSlot]),
        "import returns the slots written from the archive, excluding the previous selection");

    settings.Saves.ActiveSlots[repo] = chosenSlot;
    settings.Saves.PendingSlotSources[repo] = sourceSaves;
    var applied = LauncherSaves.ApplyPendingSlotAsync(settings, repo, gameSaves, () => true).GetAwaiter().GetResult();
    Check(applied is { Ok: true } && File.ReadAllText(runtimeFile) == "new save" &&
          Directory.EnumerateFiles(settings.Saves.BackupDir, "*before-activate.zip").Any(),
        "next launch backs up the old game save and applies the selected imported data even when the slot IDs match");

    File.WriteAllText(runtimeFile, "game progressed");
    Check(LauncherSaves.ApplyPendingSlotAsync(settings, repo, gameSaves, () => true).GetAwaiter().GetResult() is null &&
          File.ReadAllText(runtimeFile) == "game progressed",
        "later launches do not copy the imported snapshot over progress written by the game");

    string portableRoot = Path.Combine(AppContext.BaseDirectory, "save");
    Check(LauncherSaves.BackupDirOf(null) == Path.Combine(LauncherPaths.DataDir, "save-backups")
          && LauncherSaves.ProfilesDir == Path.Combine(portableRoot, "profiles"),
          "default backups remain in the data directory and new profiles follow the executable");
    var portable = new LauncherSettings();
    portable.Saves.Profile = 1;
    portable.Saves.Dir = sourceSaves;
    Check(LauncherSaves.ResolveSavesDir(portable) == Path.Combine(portableRoot, "profiles", "1", "data", "7952987A", "saves")
          && LauncherSaves.ResolveSavesDirFor(portable, repo) == LauncherSaves.ResolveSavesDir(portable)
          && LauncherSaves.BackupDirOf(portable) == Path.Combine(portableRoot, "backups", "profile-1"),
          "new profiles use their own saves and backups even with a legacy save override");
    portable.Saves.Profile = 0;
    Check(LauncherSaves.ResolveSavesDir(portable) == sourceSaves, "returning to original profile restores legacy override");
    string profileHome = LauncherSaves.ProfileHome(root, 1);
    string profileDir = LauncherSaves.ProfileSaves(profileHome);
    var directEnv = new Dictionary<string, string> { ["LARP_DATA_DIR"] = root };
    var homeEnv = new Dictionary<string, string> { ["DARNER_HOME"] = root, ["JAVA_HOME"] = root, ["XDG_CACHE_HOME"] = root };
    Check(!LauncherSaves.RouteProfile(directEnv, profileHome, "LARP"), "missing profiles block launch");
    Directory.CreateDirectory(profileDir);
    settings.Saves.Profile = 1;
    Check(LauncherSaves.RouteProfile(directEnv, profileHome, "LARP") && LauncherSaves.RouteProfile(homeEnv, profileHome, "DARNER")
          && LauncherSaves.ResolveRuntimeSavesDir(directEnv, root) == profileDir
          && LauncherSaves.ResolveRuntimeSavesDir(homeEnv, root) == profileDir && homeEnv["XDG_CACHE_HOME"] == root && homeEnv["JAVA_HOME"] == root
          && LauncherSaves.SelectedSlot(settings.Saves, repo) == "", "new profiles start empty in both layouts");
    SaveFixture(profileDir, oldSlot, "profile progress");
    Check(LauncherSaves.TryMarkActiveSlot(settings, "", profileDir, oldSlot, () => true)
          && LauncherSaves.ActiveSlotFor(settings, repo) == oldSlot
          && LauncherSaves.PendingSlotSourceFor(settings, repo) == profileDir,
          "a profile selection before choosing a port survives port selection");
    string profileKey = LauncherSaves.SlotKey(settings.Saves, repo);
    Check(LauncherSaves.TryMarkActiveSlot(settings, repo, profileDir, oldSlot, () => true)
          && settings.Saves.PendingSlotSources[profileKey] == profileDir, "profile selection persists independently");
    var profileBackup = LauncherSaves.Backup(settings, profileDir);
    Check(LauncherSaves.ApplyPendingSlotAsync(settings, repo, profileDir, () => true).GetAwaiter().GetResult()?.Ok == true
          && profileBackup.Ok && Path.GetDirectoryName(profileBackup.File) == Path.Combine(settings.Saves.BackupDir, "profile-1"),
          "profile activates and backs up separately");
    File.WriteAllText(Path.Combine(profileHome, "name.txt"), "第二周目");
    Check(LauncherSaves.ProfileName(profileHome, "default") == "第二周目", "profile name follows the portable directory");
    Check(!LauncherSaves.RemoveProfile(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, () => false).Ok && Directory.Exists(profileDir)
          && settings.Saves.Profile == 1 && settings.Saves.ActiveSlots.ContainsKey(profileKey),
          "failed profile removal restores both directory and selection");
    Check(LauncherSaves.RemoveProfile(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, () => true).Ok && settings.Saves.Profile == 0
          && !settings.Saves.ActiveSlots.ContainsKey(profileKey) && File.Exists(profileBackup.File)
          && Directory.Exists(Path.Combine(root, "deleted-1")) && LauncherSaves.NextProfile(root) == 2,
          "removed profile leaves backup and recoverable data without reusing the identifier");
    Check(!LauncherSaves.RemoveProfile(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, () => true).Ok, "default profile remains available");
    Check(LauncherSaves.SelectedSlot(settings.Saves, repo) == chosenSlot && File.ReadAllText(runtimeFile) == "game progressed",
          "switching back preserves original selection and progress");

    // 单槽位导出与全量导出计数校验
    string exportSource = Path.Combine(root, "saves-export-src");
    string slot0 = "SARC0000~0123456789abcdef";
    string slot1 = "SARC0001~fedcba9876543210";
    SaveFixture(exportSource, slot0, "slot-zero");
    SaveFixture(exportSource, slot1, "slot-one");
    string playerDir = Path.Combine(exportSource, "0009000000000001", "test-user", "Player~0011223344556677", "v1");
    Directory.CreateDirectory(playerDir);
    File.WriteAllText(Path.Combine(playerDir, "0"), "profile-blob");

    string allZip = Path.Combine(root, "all-saves.zip");
    var allExport = LauncherSaves.Export(settings, exportSource, allZip);
    Check(allExport.Ok && allExport.Imported == 2 && File.Exists(allZip),
        "full save export reports exact slot count");

    string oneZip = Path.Combine(root, "single-slot.zip");
    var singleExport = LauncherSaves.Export(settings, exportSource, oneZip, [slot1]);
    Check(singleExport.Ok && singleExport.Imported == 1 && File.Exists(oneZip),
        "single-slot save export succeeds with Imported == 1");

    string importTarget = Path.Combine(root, "saves-export-dst");
    Directory.CreateDirectory(importTarget);
    var reimport = await LauncherSaves.ImportArchiveAsync(settings, oneZip, importTarget, null, CancellationToken.None);
    Check(reimport.Ok && reimport.Slots.Count == 1
        && string.Equals(reimport.Slots[0].Id, slot1, StringComparison.OrdinalIgnoreCase)
        && File.Exists(Path.Combine(importTarget, "0009000000000001", "test-user", "Player~0011223344556677", "v1", "0")),
        "single-slot exported zip restores the selected slot and sibling player container");

    // *_DATA_DIR 直接数据目录（larp / mandy / ReVIctory / foxhound / jaxe）解析、发现与同步
    string larpDataRoot = Path.Combine(root, "larp-data");
    string larpDirectSaves = Path.Combine(larpDataRoot, "7952987A", "saves");
    string traditionalSaves = Path.Combine(larpDataRoot, "data", "7952987A", "saves");
    Directory.CreateDirectory(traditionalSaves);
    var larpEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["LARP_DATA_DIR"] = larpDataRoot,
        ["LARP_HOME"] = larpDataRoot,
    };
    string resolvedLarpRuntime = LauncherSaves.ResolveRuntimeSavesDir(larpEnv, larpDataRoot);
    Check(string.Equals(resolvedLarpRuntime, larpDirectSaves, StringComparison.OrdinalIgnoreCase),
        "ResolveRuntimeSavesDir uses <LARP_DATA_DIR>/<titleId>/saves instead of data/<titleId>/saves");

    var mandyEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["LEONIDA_HOME"] = larpDataRoot,
        ["LEONIDA_DATA_DIR"] = larpDataRoot,
    };
    Check(string.Equals(LauncherSaves.ResolveRuntimeSavesDir(mandyEnv, larpDataRoot), larpDirectSaves, StringComparison.OrdinalIgnoreCase),
        "ResolveRuntimeSavesDir honors LEONIDA_DATA_DIR over LEONIDA_HOME for ProjectLeonida/mandy");

    var jaxeEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["JAXE_HOME"] = larpDataRoot,
        ["JAXE_DATA_DIR"] = Path.Combine(larpDataRoot, "data"),
    };
    Check(string.Equals(LauncherSaves.ResolveRuntimeSavesDir(jaxeEnv, larpDataRoot), traditionalSaves, StringComparison.OrdinalIgnoreCase),
        "ResolveRuntimeSavesDir resolves <dataDir>/data *_DATA_DIR to <dataDir>/data/<titleId>/saves");

    var darnerEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["DARNER_HOME"] = larpDataRoot,
    };
    string resolvedDarnerRuntime = LauncherSaves.ResolveRuntimeSavesDir(darnerEnv, larpDataRoot);
    Check(string.Equals(resolvedDarnerRuntime, traditionalSaves, StringComparison.OrdinalIgnoreCase),
        "ResolveRuntimeSavesDir keeps <DARNER_HOME>/data/<titleId>/saves for non-larp ports");

    const string larpRepo = "gamingwithhomie/larp";
    settings.Saves.ActiveSlots[larpRepo] = chosenSlot;
    settings.Saves.PendingSlotSources[larpRepo] = sourceSaves;
    var larpApplied = LauncherSaves.ApplyPendingSlotAsync(settings, larpRepo, resolvedLarpRuntime, () => true).GetAwaiter().GetResult();
    Check(larpApplied is { Ok: true }
        && LauncherSaves.DescribeDirectRoot(larpDataRoot) is { Slots: 1 } directRoot
        && string.Equals(directRoot.SavesDir, larpDirectSaves, StringComparison.OrdinalIgnoreCase),
        "ApplyPendingSlot syncs selected save into larp direct <titleId>/saves and DescribeDirectRoot discovers it");
    Check(LauncherSaves.UsesDirectDataDir(larpRepo)
        && LauncherSaves.UsesDirectDataDir("iceboerg00/larp-amd")
        && LauncherSaves.UsesDirectDataDir("DelusionalWizard/DelusionFix")
        && LauncherSaves.UsesDirectDataDir("recklessfish/CNF-Larp")
        && LauncherSaves.UsesDirectDataDir("Decbuan/Larp-D")
        && LauncherSaves.UsesDirectDataDir("skuza-oss/vodka")
        && LauncherSaves.UsesDirectDataDir("Androtim/MiniXS")
        && LauncherSaves.UsesDirectDataDir("kodachromez/nerr-kodachrome")
        && LauncherSaves.UsesDirectDataDir("ProjectLeonida/mandy")
        && LauncherSaves.UsesDirectDataDir("recompdev/tequila")
        && LauncherSaves.UsesDirectDataDir("Beer-XOF/Beer")
        && LauncherSaves.UsesDirectDataDir("EternalEXE/coroq")
        && LauncherSaves.UsesDirectDataDir("MishuMocha/LarpSandwich")
        && LauncherSaves.UsesDirectDataDir("ka1qux/clancy-larp")
        && !LauncherSaves.UsesDirectDataDir("TrustNo1/Darner")
        && !LauncherSaves.UsesDirectDataDir("ReTerryDavis/ReVIctory")
        && !LauncherSaves.UsesDirectDataDir("eikkapine/jaxe"),
        "UsesDirectDataDir matches larp-family (including VODKA, MiniXS, Larp-nerr) and mandy repositories without matching *_HOME or data-subpath ports");

    var selection = new LauncherSettings();
    string managedDirect = Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, "7952987A", "saves")).FullName;
    string managedNested = Path.Combine(LauncherPaths.DataDir, "data", "7952987A", "saves");
    foreach (string portName in new[] { "TrustNo1/Darner", "naixue2233/yukibare", "ByBogdy/victory-bogdy",
                                        "RedLightDOWN/VIvidia", "DKSus17/Suspect" })
    {
        selection.Ui.SelectedRepo = portName;
        Check(LauncherSaves.ResolveSavesDirFor(selection, portName) == managedNested
            && LauncherSaves.ResolveSavesDir(selection) == managedNested && !Directory.Exists(managedNested),
            $"{portName} targets its missing data subdirectory even when direct saves exist");
    }
    Directory.CreateDirectory(managedNested);
    selection.Ui.SelectedRepo = larpRepo;
    Check(LauncherSaves.ResolveSavesDir(selection) == managedDirect, "backup follows selected direct port with both layouts");
    selection.Saves.Dir = sourceSaves;
    Check(LauncherSaves.ResolveSavesDir(selection) == sourceSaves
        && LauncherSaves.ResolveSavesDirFor(selection, larpRepo) == sourceSaves, "explicit save directory wins");

    if (focused)
    {
        Console.WriteLine($"PASS: {passed} engine operation checks (focused)");
        return;
    }

    string port = Path.Combine(root, "ports", "owner_repo");
    string executable = Path.Combine(port, "runtime", "game.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
    await File.WriteAllTextAsync(executable, "inside");
    string outside = Path.Combine(root, "outside.exe");
    await File.WriteAllTextAsync(outside, "outside");

    Check(LauncherPaths.TryResolveFileInside(port, "runtime/game.exe", out var resolved) && resolved == executable,
        "resolve an existing executable beneath its deployment root");
    Check(!LauncherPaths.TryResolveFileInside(port, outside, out _) &&
          !LauncherPaths.TryResolveFileInside(port, "..\\..\\outside.exe", out _),
        "reject absolute and traversal executable paths outside the deployment root");

    string destination = Path.Combine(root, "replace-me");
    string staging = destination + ".staging";
    Directory.CreateDirectory(destination);
    await File.WriteAllTextAsync(Path.Combine(destination, "old.txt"), "old");
    Directory.CreateDirectory(staging);
    await File.WriteAllTextAsync(Path.Combine(staging, "new.txt"), "new");
    LauncherPaths.ReplaceDirectory(staging, destination);
    Check(!File.Exists(Path.Combine(destination, "old.txt")) &&
          await File.ReadAllTextAsync(Path.Combine(destination, "new.txt")) == "new",
        "replace a directory without merging stale files from the previous install");

    string zipPath = Path.Combine(root, "safe.zip");
    using (var file = File.Create(zipPath))
    using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
    {
        using var content = new StreamWriter(zip.CreateEntry("bin/game.exe").Open());
        content.Write("zip payload");
    }
    string zipOutput = Path.Combine(root, "zip-output");
    await LauncherArchive.ExtractAsync(zipPath, zipOutput, null, CancellationToken.None);
    Check(await File.ReadAllTextAsync(Path.Combine(zipOutput, "bin/game.exe")) == "zip payload",
        "extract a valid ZIP through the managed extractor");

    string traversalZip = Path.Combine(root, "traversal.zip");
    using (var file = File.Create(traversalZip))
    using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
    using (var content = new StreamWriter(zip.CreateEntry("../escaped.txt").Open()))
        content.Write("escape");
    bool rejected = false;
    try
    {
        await LauncherArchive.ExtractAsync(traversalZip, Path.Combine(root, "reject-output"), null,
            CancellationToken.None);
    }
    catch (InvalidDataException)
    {
        rejected = true;
    }
    Check(rejected && !File.Exists(Path.Combine(root, "escaped.txt")),
        "reject ZIP traversal before writing outside the extraction root");

    await TestTarAsync();

    foreach (var (ext, expectedKind) in new[]
             {
                 ("saves.zip", "zip"),
                 ("saves.7z", "7z"),
                 ("saves.rar", "rar"),
                 ("saves.tar", "tar"),
                 ("saves.tar.gz", "tar.gz"),
                 ("saves.tgz", "tar.gz"),
                 ("saves.tar.bz2", "tar.bz2"),
                 ("saves.tbz2", "tar.bz2"),
                 ("saves.tar.xz", "tar.xz"),
                 ("saves.txz", "tar.xz"),
                 ("saves.tar.zst", "tar.zst"),
                 ("saves.tzst", "tar.zst"),
                 ("saves.cab", "cab"),
                 ("saves.iso", "iso"),
             })
    {
        Check(LauncherArchive.KindOf(ext) == expectedKind && LauncherArchive.IsExtractable(ext),
            $"recognize mainstream archive format {ext} -> {expectedKind}");
    }

    string sourceDir = Path.Combine(root, "pack-src");
    Directory.CreateDirectory(sourceDir);
    await File.WriteAllTextAsync(Path.Combine(sourceDir, "slot.txt"), "archive payload");
    string tarTool = LauncherProcess.SystemTool("tar.exe") ?? "tar";
    foreach (var (fileName, flag) in new[]
             {
                 ("pack.tar.bz2", "-cjf"),
                 ("pack.tar.xz", "-cJf"),
                 ("pack.tar.zst", "--zstd -cf"),
             })
    {
        string archivePath = Path.Combine(root, fileName);
        var tarArgs = flag.Split(' ', StringSplitOptions.RemoveEmptyEntries).Concat([archivePath, "-C", sourceDir, "slot.txt"]);
        using var pack = System.Diagnostics.Process.Start(LauncherProcess.StartInfo(tarTool, tarArgs));
        if (pack is not null)
        {
            await pack.WaitForExitAsync();
            if (pack.ExitCode == 0)
            {
                string outDir = Path.Combine(root, "out-" + fileName);
                await LauncherArchive.ExtractAsync(archivePath, outDir, null, CancellationToken.None);
                Check(await File.ReadAllTextAsync(Path.Combine(outDir, "slot.txt")) == "archive payload",
                    $"extract {fileName} via LauncherArchive");
            }
        }
    }

    // ---------------------------------------------------------------- 旧布局按版本缓存：识别 / 保留 / 删除边界
    string dataRoot = Path.Combine(root, "data");
    string portsRoot = Path.Combine(dataRoot, "ports");
    string portBody = Path.Combine(portsRoot, "trustno1-darner");
    string[] versions = ["20261129_2", "20261204_3", "20261204_4", "20261207_1"];
    string CacheOf(string version) => Path.Combine(portBody, version, "home", "cache");
    foreach (string version in versions)
    {
        Directory.CreateDirectory(CacheOf(version));
        for (int index = 0; index < 3; index += 1)
            await File.WriteAllBytesAsync(Path.Combine(CacheOf(version), $"shader-{index}.bin"), new byte[4096]);
        // 端口本体与 home 下的其它内容：清理绝不能碰。
        Directory.CreateDirectory(Path.Combine(portBody, version, "payload", "bin"));
        await File.WriteAllTextAsync(Path.Combine(portBody, version, "payload", "bin", "port.exe"), "port");
        await File.WriteAllTextAsync(Path.Combine(portBody, version, "home", "settings.json"), "{}");
    }
    // 假存档 + 数据目录里的设置与日志：清理只删 home\cache，这些都得还在。
    string fakeSave = Path.Combine(dataRoot, "save-backups", "slot-1", "v1", "0");
    Directory.CreateDirectory(Path.GetDirectoryName(fakeSave)!);
    await File.WriteAllTextAsync(fakeSave, "save payload");
    await File.WriteAllTextAsync(Path.Combine(dataRoot, "settings.json"), "{\"schema\":1}");

    var keep = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["trustno1-darner"] = new[] { "20261207_1" },
    };
    var plan = LauncherDataCleanup.Scan(portsRoot, keep);
    Check(plan.HasWork && plan.Count == 3
          && plan.Removable.Select(item => item.Version).OrderBy(value => value, StringComparer.Ordinal)
              .SequenceEqual(["20261129_2", "20261204_3", "20261204_4"])
          && plan.Removable.All(item => item.Bytes == 3 * 4096)
          && plan.RemovableBytes == 3 * 3 * 4096,
        "scan keeps the registered version (and the newest) and lists only the other version caches");
    Check(plan.Kept.Count == 1 && plan.Kept[0].Version == "20261207_1",
        "the registered version is reported as kept with a reason");
    Check(plan.Removable.All(item => item.CacheDir.EndsWith(Path.Combine("home", "cache"), StringComparison.OrdinalIgnoreCase)),
        "every removable path ends with \\ports\\<port>\\<version>\\home\\cache");
    Check(LauncherDataCleanup.Describe(plan).Contains("3 份", StringComparison.Ordinal),
        "the plan summary states how many caches are removable");

    // 保护 1：形状不对的目录（新布局 / 不在 ports 下）一份都不能列进来。
    string newLayout = Path.Combine(portBody, "home", "cache");
    Directory.CreateDirectory(newLayout);
    string outsidePorts = Path.Combine(root, "not-ports", "port", "20260101_1", "home", "cache");
    Directory.CreateDirectory(outsidePorts);
    var shapePlan = LauncherDataCleanup.Scan(portsRoot, keep);
    Check(!shapePlan.Removable.Any(item => item.CacheDir == newLayout || item.CacheDir == outsidePorts),
        "the new per-port layout and anything outside <ports> is never a cleanup candidate");
    Check(!LauncherDataCleanup.TryParseVersionCachePath(portsRoot, newLayout, out _, out _) &&
          !LauncherDataCleanup.TryParseVersionCachePath(portsRoot, outsidePorts, out _, out _) &&
          LauncherDataCleanup.TryParseVersionCachePath(portsRoot, CacheOf("20261129_2"), out var parsedPort, out var parsedVersion)
          && parsedPort == "trustno1-darner" && parsedVersion == "20261129_2",
        "path shape check accepts only <ports>\\<port>\\<version>\\home\\cache");

    // 保护 2：登记版本与"最新版本"都不能删；计划外的路径也不能删。
    Check(!LauncherDataCleanup.IsSafeToDelete(plan, CacheOf("20261207_1"), "trustno1-darner", "20261207_1", out _),
        "a registered version is refused even when someone hands it to the deleter");
    Check(!LauncherDataCleanup.IsSafeToDelete(plan, Path.Combine(portBody, "20261204_3", "payload"),
            "trustno1-darner", "20261204_3", out _) &&
          !LauncherDataCleanup.IsSafeToDelete(plan, newLayout, "trustno1-darner", "home", out _),
        "the port body and the new layout are refused by the delete guard");

    var outcome = LauncherDataCleanup.Run(plan);
    Check(outcome.Deleted == 3 && outcome.Failed == 0 && outcome.FreedBytes == 9 * 4096,
        "cleanup deletes exactly the three stale caches and reports the freed bytes");
    Check(versions.Where(version => version != "20261207_1").All(version => !Directory.Exists(CacheOf(version)))
          && Directory.Exists(CacheOf("20261207_1")),
        "stale home\\cache folders are gone while the registered version's cache survives");
    Check(File.Exists(Path.Combine(portBody, "20261204_3", "payload", "bin", "port.exe"))
          && File.Exists(Path.Combine(portBody, "20261204_3", "home", "settings.json"))
          && File.Exists(fakeSave) && File.Exists(Path.Combine(dataRoot, "settings.json")),
        "the port body, its settings and the save archive are untouched");
    Check(Directory.Exists(Path.Combine(portBody, "20261204_3", "home")),
        "only home\\cache is removed, the home folder itself stays");

    var again = LauncherDataCleanup.Run(plan);
    Check(again.Deleted == 0 && again.Failed == 3,
        "replaying a stale plan deletes nothing (its paths are already gone)");

    var noRegistration = LauncherDataCleanup.Scan(portsRoot, keepVersions: null);
    Check(!noRegistration.Removable.Any(item => item.Version == "20261207_1")
          && noRegistration.Kept.Any(item => item.Version == "20261207_1"),
        "without any registration the newest version is still kept");

    await TestExtrasAsync();
    TestInterruptedReplacementRecovery();
    Console.WriteLine($"PASS: {passed} engine operation checks");
}
finally
{
    LauncherPaths.DeleteTree(root);
}

async Task TestTarAsync()
{
    string tarPath = Path.Combine(root, "small.tar.gz");
    await using (var output = File.Create(tarPath))
    await using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
    using (var tar = new TarWriter(gzip))
    {
        tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./nested/"));
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./nested/tar-file.txt")
        {
            DataStream = new MemoryStream("tar payload"u8.ToArray()),
        });
    }
    string tarOutput = Path.Combine(root, "tar-output");
    var tarFiles = await LauncherArchive.ExtractAsync(tarPath, tarOutput, null, CancellationToken.None);
    Check(tarFiles.SequenceEqual([Path.Combine("nested", "tar-file.txt")]) &&
          await File.ReadAllTextAsync(Path.Combine(tarOutput, tarFiles[0])) == "tar payload",
        "extract a nested TAR.GZ and return only relative file names");

    string canceledTar = Path.Combine(root, "tar-canceled");
    bool tarCanceled = false;
    try { await LauncherArchive.ExtractAsync(tarPath, canceledTar, null, new CancellationToken(canceled: true)); }
    catch (OperationCanceledException) { tarCanceled = true; }
    Check(tarCanceled && !Directory.Exists(canceledTar), "canceled TAR extraction creates no entries");

    string tarChecks = Directory.CreateDirectory(Path.Combine(root, "tar-checks")).FullName;
    foreach (var (label, type, name) in new[]
             {
                 ("parent", TarEntryType.RegularFile, "../outside.txt"),
                 ("mixed", TarEntryType.RegularFile, @"nested/..\..\outside.txt"),
                 ("hardlink", TarEntryType.HardLink, "alias.dat"),
                 ("symlink", TarEntryType.SymbolicLink, "alias.dat"),
             })
    {
        string sample = Path.Combine(tarChecks, label + ".tar");
        string output = Path.Combine(tarChecks, label);
        using (var tar = new TarWriter(File.Create(sample)))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "ordinary.dat")
                { DataStream = new MemoryStream("original"u8.ToArray()) });
            var entry = new PaxTarEntry(type, name);
            if (type == TarEntryType.RegularFile) entry.DataStream = new MemoryStream("outside"u8.ToArray());
            else entry.LinkName = "ordinary.dat";
            tar.WriteEntry(entry);
        }
        bool refused = false;
        try { await LauncherArchive.ExtractAsync(sample, output, null, CancellationToken.None); }
        catch (InvalidDataException) { refused = true; }
        Check(refused && !File.Exists(Path.Combine(tarChecks, "outside.txt")) &&
              !File.Exists(Path.Combine(output, "alias.dat")), $"reject TAR {label} before creating an alias or outside file");
    }
}

async Task TestExtrasAsync()
{
    await LauncherVI.HostedDownloadChecks.RunAsync(root, Check);
    RequiredExtraChecks.Run(Check);
    await ManagedExtraChecks.RunAsync(root, Check);
    await LaunchCheckTests.RunAsync(root, Check);
    PortAdoptionChecks.Run(root, Check);
    await TestRequiredFilesAsync();
    // ------------------------------------------------------------------ extras P0-1 & P0-2（目录 marker + 同分卷硬链接）
    string extrasRoot = Path.Combine(root, "extras-p0");
    string verADir = Path.Combine(extrasRoot, "20261208_1");
    string verBDir = Path.Combine(extrasRoot, "20261208_2");
    string verCDir = Path.Combine(extrasRoot, "20261208_3");
    Directory.CreateDirectory(verADir);
    Directory.CreateDirectory(verBDir);
    Directory.CreateDirectory(verCDir);
    File.WriteAllText(Path.Combine(verADir, "larp.exe"), "v1");
    File.WriteAllText(Path.Combine(verBDir, "larp.exe"), "v2");
    File.WriteAllText(Path.Combine(verCDir, "larp.exe"), "v3");

    // P0-1：旧版装完后 state = done；切到新版时目录里已有 larp.exe（非空），但没有 shader-replace/ 目录。
    // IsSettledState 必须按 marker 判，不能因为目录非空就跳过 extras 安装。
    Check(!RepositoryExtras.MarkerPresent(verBDir, "shader-replace"),
        "a version directory with only larp.exe does not satisfy a directory marker");
    Check(!RepositoryExtras.IsSettledState(RepositoryExtras.DoneState, verBDir, "shader-replace"),
        "IsSettledState returns false on a new version directory even when state=done and larp.exe exists");

    // P0-2：同分卷跨版本硬链接复用 + launcher-builds.json 清单落盘。
    string extrasArchivePath = Path.Combine(extrasRoot, "shaders.zip");
    using (var zip = ZipFile.Open(extrasArchivePath, ZipArchiveMode.Create))
    {
        using (var writer = new StreamWriter(zip.CreateEntry("a.compute.dxil").Open(), Encoding.UTF8))
            writer.Write("shader-payload-a");
        using (var writer = new StreamWriter(zip.CreateEntry("heap-2097152/b.dxil").Open(), Encoding.UTF8))
            writer.Write("shader-payload-b");
    }
    string zipSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(extrasArchivePath))).ToLowerInvariant();
    foreach (var (ver, dir) in new[] { ("20261208_1", verADir), ("20261208_2", verBDir), ("20261208_3", verCDir) })
    {
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "gamingwithhomie/larp",
            Version = ver,
            BuildId = "universal",
            Directory = dir,
            FileName = "larp.exe",
            SizeBytes = 2,
            Sha256 = "00",
            InstalledAt = "2026-12-08T00:00:00Z",
        });
    }

    var extra = new RepositoryExtra
    {
        Id = "shaders",
        Target = "{installDir}",
        Marker = "shader-replace",
        Source = new RepositoryExtraSource
        {
            Kind = "zip",
            Url = "https://example.invalid/shaders.zip",
            Sha256 = zipSha,
            Entries = [],
            Dir = "shader-replace",
            KeepLayout = true,
        },
    };

    Check(RepositoryExtras.LocalizeProgress("正在从缓存解包 test.zip", key => key + " {0}") ==
        "extraProgressCachedExtract test.zip" && RepositoryExtras.LocalizeProgress("custom status", _ => "") == "custom status",
        "cache stage uses localizable captions and preserves unknown status");
    var cacheTarget = Path.Combine(extrasRoot, "offline");
    Directory.CreateDirectory(LauncherPaths.ExtrasCacheDir);
    string legacyPackage = Path.Combine(LauncherPaths.ExtrasCacheDir, zipSha + ".zip");
    File.Copy(extrasArchivePath, legacyPackage);
    var offline = await RepositoryExtras.EnsureAsync(extra, cacheTarget, "", cacheTarget,
        new Dictionary<string, string>(), (_, _) => { }, (_, _) => { }, CancellationToken.None);
    Check(offline.Ok && File.Exists(Path.Combine(cacheTarget, "shader-replace", "a.compute.dxil")) &&
        File.Exists(legacyPackage), "legacy archive hit uses actual extractor without a network request");

    LauncherInstalledBuilds.Record(new InstalledBuild
    {
        Repo = "gamingwithhomie/larp", Version = "20261208_1", BuildId = "alternate",
        Directory = verADir + "-other", FileName = "larp.exe",
    });
    var logsA = new List<string>();
    var outcomeA = RepositoryExtras.ExtractArchive(extra, extra.Source, extrasArchivePath, verADir,
        (line, _) => logsA.Add(line), CancellationToken.None, "gamingwithhomie/larp", "20261208_1", zipSha);
    Check(outcomeA.Ok, "version A extracts extras cleanly");
    Check(RepositoryExtras.IsSettledState(RepositoryExtras.DoneState, verADir, "shader-replace"),
        "IsSettledState becomes true once the shader-replace directory marker exists");
    var buildsA = LauncherInstalledBuilds.Load()
        .Where(item => item.Repo == "gamingwithhomie/larp" && item.Version == "20261208_1").ToArray();
    Check(buildsA.Single(item => item.BuildId == "alternate").Extras is null,
        "extracting a component does not register it against another build of the same version");
    var recordedA = buildsA.Single(item => item.BuildId == "universal");
    Check(recordedA?.Extras is not null
          && recordedA.Extras.TryGetValue("shaders", out var manifestA)
          && manifestA.SourceSha256 == zipSha
          && manifestA.Files.Count == 2,
        "launcher-builds.json records the extracted extras manifest for version A");

    var logsB = new List<string>();
    var outcomeB = RepositoryExtras.ExtractArchive(extra, extra.Source, extrasArchivePath, verBDir,
        (line, _) => logsB.Add(line), CancellationToken.None, "gamingwithhomie/larp", "20261208_2", zipSha);
    Check(outcomeB.Ok, "version B installs extras cleanly");
    Check(logsB.Any(line => line.Contains("同分卷硬链接复用 2 个", StringComparison.Ordinal)),
        "version B reuses both identical shader files via same-volume hardlinks");
    string fileA = Path.Combine(verADir, "shader-replace", "a.compute.dxil");
    string fileB = Path.Combine(verBDir, "shader-replace", "a.compute.dxil");
    Check(File.Exists(fileB) && SharesSameNtfsFile(fileA, fileB, out uint linksB) && linksB >= 2,
        "version B shader file shares the same NTFS file index as version A (hardlink)");

    // 删掉旧版里的一个文件：新版应硬链接复用完好文件，缺的那一个自动退回普通解包补齐。
    File.Delete(Path.Combine(verADir, "shader-replace", "heap-2097152", "b.dxil"));
    File.Delete(Path.Combine(verBDir, "shader-replace", "heap-2097152", "b.dxil"));
    var logsC = new List<string>();
    var outcomeC = RepositoryExtras.ExtractArchive(extra, extra.Source, extrasArchivePath, verCDir,
        (line, _) => logsC.Add(line), CancellationToken.None, "gamingwithhomie/larp", "20261208_3", zipSha);
    Check(outcomeC.Ok
          && logsC.Any(line => line.Contains("同分卷硬链接复用 1 个，新解出 1 个", StringComparison.Ordinal))
          && File.Exists(Path.Combine(verCDir, "shader-replace", "heap-2097152", "b.dxil")),
        "version C hardlinks intact files and falls back to normal extraction for missing entries");

    // A/B/C 共享的文件被同长度改写。重装 C 时必须以 zip 内容修复，并与 A/B 分离。
    string fileC = Path.Combine(verCDir, "shader-replace", "a.compute.dxil");
    byte[] original = File.ReadAllBytes(fileA);
    byte[] damaged = (byte[])original.Clone();
    damaged[^1] ^= 1;
    File.WriteAllBytes(fileA, damaged);
    var repair = RepositoryExtras.ExtractArchive(extra, extra.Source, extrasArchivePath, verCDir,
        (_, _) => { }, CancellationToken.None, "gamingwithhomie/larp", "20261208_3", zipSha);
    Check(repair.Ok && File.ReadAllBytes(fileC).SequenceEqual(original)
          && !SharesSameNtfsFile(fileA, fileC, out _) && File.ReadAllBytes(fileA).SequenceEqual(damaged),
        "same-length corruption falls back to archive bytes without overwriting the old hardlink");

    const string legacyAmd = "https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/v2.4.0/Kits/FidelityFX/signedbin/";
    foreach (string component in new[] { "loader", "upscaler", "framegeneration" })
    {
        string dll = $"amd_fidelityfx_{component}_dx12.dll";
        Check(RepositoryExtras.CanonicalExtraUrl(legacyAmd + dll, zipSha) == "https://dl.ramirinko.top/FidelityFX/2.4.0/" + dll,
            $"hash-pinned FidelityFX {component} maps to the repository path");
        Check(RepositoryExtras.CanonicalExtraUrl(legacyAmd + dll, "") == legacyAmd + dll &&
              RepositoryExtras.CanonicalExtraUrl(legacyAmd + dll, "invalid") == legacyAmd + dll,
            $"FidelityFX {component} without a valid SHA-256 is never remapped");
    }
    foreach (string originalUrl in new[] { "https://github.com/org/repo/releases/download/v1/dlss.zip",
        "https://dl.ramirinko.top/Streamline/2.14.16/streamline-sdk-v2.14.16.zip",
        legacyAmd + "other.dll", legacyAmd + "amd_fidelityfx_loader_dx12.dll?version=2" })
        Check(RepositoryExtras.CanonicalExtraUrl(originalUrl, zipSha) == originalUrl,
            "non-matching component URLs retain their original address");

    // GPU-aware filtering & readiness checks.
    var nvidiaOnly = new[] { new GpuAdapter("Nvidia", "GeForce RTX 40", "Ada", "RTX 4070") };
    var amdOnly = new[] { new GpuAdapter("AMD", "Radeon RX 7900 XTX", "RDNA 3", "RX 7900 XTX") };
    var fsrExtra = new RepositoryExtra
    {
        Id = "fsr",
        Target = "{installDir}",
        Marker = "fsr/amd_fidelityfx.dll",
        Source = new RepositoryExtraSource { Kind = "files", Url = "https://example.invalid/fsr", SizeBytes = 1024 }
    };
    var dlssExtra = new RepositoryExtra
    {
        Id = "dlss",
        Target = "{installDir}",
        Marker = "dlss/nvngx_dlss.dll",
        Source = new RepositoryExtraSource { Kind = "zip", Url = "https://example.invalid/dlss.zip", SizeBytes = 2048 }
    };
    Check(RepositoryExtras.ShouldSkipForGpu(fsrExtra, new Dictionary<string, string> { ["fgType"] = "auto" }, nvidiaOnly, out _),
        "NVIDIA-only GPU skips FSR extra when fgType is auto");
    Check(!RepositoryExtras.ShouldSkipForGpu(fsrExtra, new Dictionary<string, string> { ["fgType"] = "fsr" }, nvidiaOnly, out _),
        "NVIDIA-only GPU keeps FSR extra when user explicitly selects FSR");
    Check(RepositoryExtras.ShouldSkipForGpu(dlssExtra, new Dictionary<string, string>(), amdOnly, out _),
        "AMD-only GPU skips DLSS extra");
    Check(!RepositoryExtras.ShouldSkipForGpu(dlssExtra, new Dictionary<string, string>(), Array.Empty<GpuAdapter>(), out _),
        "unknown GPU adapters do not skip extras");

    Check(RepositoryExtras.HasDarnerSdkChoices("trustno1/Darner", "20270101_1")
        && !RepositoryExtras.HasDarnerSdkChoices("TrustNo1/Darner", "20261230_1")
        && !RepositoryExtras.HasDarnerSdkChoices("other/Darner", "20270101_1"),
        "Darner SDK choices are confined to the verified repository and build");
    var xessExtra = new RepositoryExtra { Id = "xess" };
    var laptop = new[] { new GpuAdapter("Nvidia", "GeForce RTX 30", "Ampere", "RTX 3070 Laptop"),
        new GpuAdapter("Intel", "", "", "UHD Graphics") };
    bool?[] SdkTicks(IReadOnlyList<GpuAdapter> cards, string picture) =>
        new[] { dlssExtra, fsrExtra, xessExtra }.Select(extra => RepositoryExtras.DarnerSdkDefault(
            extra, PortIniDocument.Parse("[picture]\n" + picture), cards)).ToArray();
    Check(SdkTicks(laptop, "").SequenceEqual([true, false, false])
        && SdkTicks(amdOnly, "").SequenceEqual([false, true, false]),
        "Darner offers all three SDKs, initially selecting the automatic upscaler only");
    Check(SdkTicks(laptop, "frame_generation = 2x").SequenceEqual([true, true, false])
        && SdkTicks(nvidiaOnly, "frame_generation = 2x").SequenceEqual([true, false, false]),
        "Darner automatic frame generation uses FSR on RTX 30 and DLSS on RTX 40");
    Check(SdkTicks(laptop, "upscaler = xess\nframe_generation = 2x\nframe_generator = fsr")
            .SequenceEqual([false, true, true])
        && SdkTicks(laptop, "upscaler = off\nframe_generator = xess").SequenceEqual([false, false, false])
        && SdkTicks(amdOnly, "upscaler = fsr\nframe_generation = 2x\nframe_generator = xess")
            .SequenceEqual([false, true, true]),
        "explicit Darner upscaling and frame generation select independent, optional components");
    Check(RepositoryExtras.DarnerSdkDefault(fsrExtra, null, laptop) is null
        && RepositoryExtras.DarnerSdkDefault(new RepositoryExtra { Id = "xess", IsMod = true },
            new PortIniDocument(), laptop) is null
        && RepositoryExtras.DarnerSdkDefault(new RepositoryExtra { Id = "runtime" },
            new PortIniDocument(), laptop) is null,
        "other repositories, mods and unrelated Darner components keep their original policy");

    string readinessDir = Path.Combine(root, "extra-readiness");
    Directory.CreateDirectory(readinessDir);
    var readinessVersion = new RepositoryVersion { Name = "v1", Extras = [dlssExtra] };
    var readinessContext = new VersionContractContext { InstallDir = readinessDir };
    var sdk = new RepositoryExtra
    {
        Id = "d3d12", Target = "{installDir}", Marker = "D3D12",
        Source = new RepositoryExtraSource { Kind = "zip", Url = "https://example.invalid/d3d12.zip" }
    };
    Check(!RepositoryExtras.ShouldSkipForWindows(sdk, 19044) && !RepositoryExtras.ShouldSkipForWindows(sdk, 19045),
        "Windows builds through 19045 keep the optional D3D12 SDK");
    Check(RepositoryExtras.ShouldSkipForWindows(sdk, 19046)
          && RepositoryExtras.ShouldSkipForWindows(new RepositoryExtra { Id = "D3D12" }, 22621),
        "Windows builds above 19045 skip the optional D3D12 SDK regardless of ID case");
    Check(!RepositoryExtras.ShouldSkipForWindows(new RepositoryExtra { Id = "d3d12", Required = true }, 22621)
          && !RepositoryExtras.ShouldSkipForWindows(new RepositoryExtra { Id = "d3d12", IsMod = true }, 22621)
          && !RepositoryExtras.ShouldSkipForWindows(dlssExtra, 22621),
        "Windows filtering preserves mandatory runtimes, mods and other components");
    var sdkVersion = new RepositoryVersion { Name = "v1", Extras = [sdk] };
    var sdkReadiness = RepositoryExtras.CheckExtraReadiness(sdkVersion, readinessContext,
        new Dictionary<string, string>(), "d3d12");
    Check(sdkReadiness == (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19046)
            ? RepositoryExtras.ExtraReadiness.NotApplicable : RepositoryExtras.ExtraReadiness.PendingDownload),
        "optional D3D12 SDK readiness follows the current Windows build");
    Check(RepositoryExtras.CheckExtraReadiness(readinessVersion, readinessContext, new Dictionary<string, string>(), "dlss")
          == RepositoryExtras.ExtraReadiness.PendingDownload,
        "extra readiness reports PendingDownload when marker and skip state are absent");
    Check(RepositoryExtras.CheckExtraReadiness(readinessVersion, readinessContext,
          new Dictionary<string, string> { ["extra.dlss"] = RepositoryExtras.SkipState }, "dlss")
          == RepositoryExtras.ExtraReadiness.Skipped,
        "extra readiness reports Skipped when extra.<id> is skip");
    Directory.CreateDirectory(Path.Combine(readinessDir, "dlss"));
    File.WriteAllBytes(Path.Combine(readinessDir, "dlss", "nvngx_dlss.dll"), [1]);
    Check(RepositoryExtras.CheckExtraReadiness(readinessVersion, readinessContext, new Dictionary<string, string>(), "dlss")
          == RepositoryExtras.ExtraReadiness.Ready,
        "extra readiness reports Ready once marker exists");

    string filesDir = Path.Combine(root, "files");
    string destination = Path.Combine(filesDir, "lib", "sample.dll");
    string sha = Convert.ToHexString(SHA256.HashData("abcd"u8));
    RepositoryExtra FilesExtra(string url, string hash, bool missingSecond = false)
    {
        var files = new List<RepositoryExtraFile> { new() { Name = "sample.dll", Url = url, Sha256 = hash } };
        if (missingSecond)
            files.Add(new RepositoryExtraFile { Name = "other.dll", Url = url });
        return new RepositoryExtra
        {
            Id = "files", Target = "{installDir}", Marker = "lib/sample.dll",
            Source = new RepositoryExtraSource { Kind = "files", Dir = "lib", Files = files },
        };
    }
    Task<RepositoryExtraInstallOutcome> InstallAsync(RepositoryExtra item) =>
        RepositoryExtras.EnsureAsync(item, filesDir, "", "", new Dictionary<string, string>(),
            (_, _) => { }, (_, _) => { }, CancellationToken.None);
    RepositoryExtras.ExtraReadiness Readiness(RepositoryExtra item, string state) =>
        RepositoryExtras.CheckExtraReadiness(new RepositoryVersion { Name = "test", Extras = [item] },
            new VersionContractContext { InstallDir = filesDir },
            new Dictionary<string, string> { ["extra.files"] = state }, "files");

    Environment.SetEnvironmentVariable("LAUNCHER_ALLOW_UNVERIFIED_EXTRAS", null);
    const string unused = "http://127.0.0.1:1/unused";
    var invalid = FilesExtra(unused, "");
    foreach (var item in new[] { invalid, FilesExtra(unused, sha, true), FilesExtra(unused, "  "), FilesExtra(unused, "12") })
    {
        var rejected = await InstallAsync(item);
        Check(!rejected.Ok && rejected.Message.Contains("sha256") && !Directory.Exists(filesDir),
            "missing or invalid hashes anywhere in a batch are rejected before installation starts");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    File.WriteAllText(destination, "old!");
    Check(!await RepositoryExtras.VerifyCommandFilesAsync(FilesExtra(unused, sha).Source!, filesDir,
        (_, _) => { }, CancellationToken.None), "command fallback cannot reuse a stale marker after a failed download");
    Check(Readiness(invalid, RepositoryExtras.DoneState) == RepositoryExtras.ExtraReadiness.PendingDownload
        && Readiness(invalid, RepositoryExtras.InstalledState(invalid, filesDir)) == RepositoryExtras.ExtraReadiness.PendingDownload,
        "leftover marker and old or debug success state cannot bless unhashed files");
    const string response = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nabcd";
    await ServeDownloadAsync(async url =>
    {
        var item = FilesExtra(url, new string('a', 64));
        var result = await InstallAsync(item);
        Check(!result.Ok && File.ReadAllText(destination) == "old!" && !File.Exists(destination + ".part")
            && Readiness(item, "") == RepositoryExtras.ExtraReadiness.PendingDownload,
            "hash mismatch preserves previous destination, removes temporary bytes and stays pending");
    }, response);
    DownloadPackageCache.BeginRepositoryCatalog()([sha]);
    Check(DownloadPackageCache.CleanAll().Completed, "clear previous fixture with identical bytes before download");
    await ServeDownloadAsync(async url =>
    {
        var item = FilesExtra(url, sha);
        var result = await InstallAsync(item);
        string done = RepositoryExtras.InstalledState(item, filesDir);
        Check(result.Ok && File.ReadAllText(destination) == "abcd"
              && Readiness(item, done) == RepositoryExtras.ExtraReadiness.Ready,
            "verified file and matching installation record report ready");
        Check(await RepositoryExtras.VerifyCommandFilesAsync(item.Source!, filesDir, (_, _) => { }, CancellationToken.None),
            "command fallback accepts the same verified content as the built-in downloader");
        Check(Readiness(item, RepositoryExtras.DoneState) == RepositoryExtras.ExtraReadiness.PendingDownload
              && Readiness(item, RepositoryExtras.InstalledState(item, verADir)) == RepositoryExtras.ExtraReadiness.PendingDownload
              && Readiness(FilesExtra(url, new string('b', 64)), done) == RepositoryExtras.ExtraReadiness.PendingDownload,
            "plain done, another target or a changed manifest does not qualify as a verified install");
        File.Delete(destination);
        Check(Readiness(item, done) == RepositoryExtras.ExtraReadiness.PendingDownload,
            "deleted verified file is no longer ready");
    }, response);
}

async Task TestRequiredFilesAsync()
{
    const string response = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nabcd";
    const string down = "HTTP/1.1 503 Unavailable\r\nContent-Length: 0\r\n\r\n";
    const string stall = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n";
    const string unused = "http://127.0.0.1:1/unused";
    string port = Path.Combine(root, "required-port");
    string target = Path.Combine(port, "runtime");
    string folder = Path.Combine(target, "lib", "bin");
    string destination = Path.Combine(folder, "runtime.dll");
    string sha = Convert.ToHexString(SHA256.HashData("abcd"u8));
    RepositoryExtraFile Entry(string url = unused, string name = "runtime.dll", string? hash = null) =>
        new() { Url = url, Name = name, Sha256 = hash ?? sha, Dir = "bin" };
    RepositoryExtra Item(params RepositoryExtraFile[] files) => new()
    {
        Required = true, Id = "runtime", Command = ["never-run"], Marker = "runtime.dll",
        Source = new RepositoryExtraSource { Kind = "files", Dir = "lib", Files = files }
    };
    Task<(bool Installed, bool IntegrityFailure)> Inspect(RepositoryExtra item) =>
        RepositoryExtras.CheckRequiredFilesAsync(item, target, CancellationToken.None, port);
    Task<RepositoryExtraInstallOutcome> Install(RepositoryExtra item) =>
        RepositoryExtras.EnsureAsync(item, target, "", port, new Dictionary<string, string>(),
            (_, _) => { }, (_, _) => { }, CancellationToken.None);
    var runtime = Item(Entry());
    var batch = Item(Entry(name: "missing.dll"), Entry());
    Check(await Inspect(runtime) == (false, false), "missing runtime is not corruption");
    Check(!await RepositoryExtras.RequiredTargetsValidAsync([(runtime, root)], port, CancellationToken.None),
        "single required component target must stay inside the selected port");
    Check(await Inspect(Item(Entry(url: "ftp://example.invalid/runtime.dll"))) == (false, true),
        "required file URLs must use http(s) without credentials");
    Check(await RepositoryExtras.CheckRequiredFilesAsync(runtime, root, CancellationToken.None, port) == (false, true),
        "required target must be under the selected port");
    Check(await Inspect(Item(Entry(name: "../runtime.dll"))) == (false, true)
          && await Inspect(Item(Entry(), Entry(name: "RUNTIME.dll"))) == (false, true)
          && await Inspect(Item(Entry(name: "NUL.dll"))) == (false, true),
        "unsafe, duplicate or reserved required file names fail the entire preflight");
    Check(await Inspect(Item(Entry(), new RepositoryExtraFile { Name = "bin", Url = unused, Sha256 = sha }))
          == (false, true), "a file cannot shadow another required file's parent directory");
    Environment.SetEnvironmentVariable("LAUNCHER_ALLOW_UNVERIFIED_EXTRAS", "1");
    try
    {
        var invalid = await Install(Item(Entry(), Entry(name: "second.dll", hash: "")));
        Check(!invalid.Ok && invalid.IntegrityFailure && !Directory.Exists(port),
            "debug opt-out and commands cannot bypass mandatory whole-batch checks");
    }
    finally { Environment.SetEnvironmentVariable("LAUNCHER_ALLOW_UNVERIFIED_EXTRAS", null); }
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(target, "runtime.dll"), "abcd");
    Check(await Inspect(runtime) == (false, false), "matching marker elsewhere does not satisfy a required path");
    await ServeDownloadAsync(async url =>
    {
        var result = await Install(Item(Entry(url)));
        Check(!result.Ok && !result.IntegrityFailure && result.Message.Contains("503"),
            "missing runtime and unavailable source leave a transport failure without command fallback");
    }, down);
    File.WriteAllText(destination, "bad!");
    Check(await Inspect(batch) == (false, true), "a missing first file cannot hide a corrupt later file");
    await ServeDownloadAsync(async url =>
    {
        var result = await Install(Item(Entry(url)));
        Check(!result.Ok && result.IntegrityFailure && File.ReadAllText(destination) == "bad!",
            "a failed repair cannot downgrade known corruption to an ordinary offline miss");
    }, down);
    File.Delete(destination);
    await ServeDownloadAsync(async url =>
    {
        var result = await Install(Item(Entry(url, hash: new string('a', 64))));
        Check(!result.Ok && result.IntegrityFailure && !File.Exists(destination)
              && !Directory.EnumerateFiles(folder).Any(), "bad download never publishes or leaves staged bytes");
    }, response);
    await ServeDownloadAsync(async url =>
    {
        var result = await Install(Item(Entry(url)));
        Check(result.Ok && !result.IntegrityFailure && await Inspect(runtime) == (true, false)
              && await Inspect(batch) == (false, false), "exact required files pass a post-write hash check");
    }, response);
    Check((await Install(runtime)).Ok, "verified required files need no download");
    // The next two fixtures mutate an in-flight *network* transfer and deliberately require a cold cache.
    DownloadPackageCache.BeginRepositoryCatalog()([sha]);
    Check(DownloadPackageCache.CleanAll().Completed, "clear isolated package copies before transfer race");
    await ServeDownloadAsync(async url =>
    {
        var item = Item(Entry(), Entry(url, "second.dll"));
        var result = await RepositoryExtras.EnsureAsync(item, target, "", port, new Dictionary<string, string>(),
            (_, _) =>
            {
                if (Directory.EnumerateFiles(folder, ".required-*.tmp").Any())
                    File.WriteAllText(destination, "bad!");
            }, (_, _) => { }, CancellationToken.None);
        Check(!result.Ok && result.IntegrityFailure && File.Exists(Path.Combine(folder, "second.dll")),
            "post-write verification catches a previously valid sibling that changed during download");
    }, response);
    DownloadPackageCache.BeginRepositoryCatalog()([sha]);
    Check(DownloadPackageCache.CleanAll().Completed, "clear isolated package copies before staged corruption");
    await ServeDownloadAsync(async url =>
    {
        var result = await RepositoryExtras.EnsureAsync(Item(Entry(url)), target, "", port,
            new Dictionary<string, string>(), (_, _) =>
            {
                if (Directory.EnumerateFiles(folder, ".required-*.tmp").SingleOrDefault() is { } staged)
                    File.WriteAllText(staged, "oops");
            }, (_, _) => { }, CancellationToken.None);
        Check(!result.Ok && result.IntegrityFailure && File.ReadAllText(destination) == "bad!"
              && !Directory.EnumerateFiles(folder, ".required-*").Any(),
            "a staged file changed after download cannot replace the existing runtime");
    }, response);
    await ServeDownloadAsync(async url =>
    {
        var result = await Install(Item(Entry(url)));
        Check(result.Ok && !result.IntegrityFailure && await Inspect(runtime) == (true, false),
            "a verified repair replaces damaged bytes and clears the integrity result");
    }, response);
    File.WriteAllText(destination, "bad!");
    var repaired = await Install(runtime);
    Check(repaired.Ok && !repaired.IntegrityFailure && await Inspect(runtime) == (true, false),
        "offline repair uses a verified copy without requesting the file again");
    if (OperatingSystem.IsWindows())
    {
        using var locked = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.None);
        Check(await Inspect(runtime) == (false, true), "unreadable required bytes cannot be reported as missing");
    }
    string mirrorFile = Path.Combine(port, "mirror.bin");
    Task<RepositoryExtraInstallOutcome> Download(string[] addresses, CancellationToken token = default) =>
        RepositoryExtras.DownloadCandidatesAsync(runtime, addresses, mirrorFile, sha, 4,
            (_, _) => { }, (_, _) => { }, token, TimeSpan.FromMilliseconds(400));
    await ServeDownloadAsync(slow => ServeDownloadAsync(async good =>
    {
        var result = await Download([slow, good]);
        Check(result.Ok && !result.IntegrityFailure && File.ReadAllText(mirrorFile) == "abcd",
            "transport timeout falls through to a healthy mirror");
    }, response), stall, stall: true);
    await ServeDownloadAsync(bad => ServeDownloadAsync(async offline =>
    {
        var result = await Download([bad, offline]);
        Check(!result.Ok && result.IntegrityFailure,
            "a later HTTP error cannot mask an earlier mirror integrity failure");
    }, down), response.Replace("abcd", "bad!"));
    await ServeDownloadAsync(bad => ServeDownloadAsync(async good =>
    {
        var result = await Download([bad, good]);
        Check(result.Ok && !result.IntegrityFailure, "verified mirror recovery clears the integrity failure");
    }, response), response.Replace("abcd", "bad!"));
    await ServeDownloadAsync(async slow =>
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        bool cancelled = false;
        try { await Download([slow, unused], cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled = true; }
        Check(cancelled, "user cancellation propagates instead of advancing to another mirror");
    }, stall, stall: true);
}

static async Task ServeDownloadAsync(Func<string, Task> download, string response,
    bool stall = false, string? expectedRange = null)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Task server = RespondAsync();
    try
    {
        await download($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/component.zip")
            .WaitAsync(deadline.Token);
        if (!stall) await server;
    }
    finally
    {
        deadline.Cancel();
        listener.Stop();
        try { await server; }
        catch (OperationCanceledException) when (stall) { }
    }

    async Task RespondAsync()
    {
        using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        bool matches = expectedRange is null;
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } line)
            matches |= string.Equals(line, expectedRange, StringComparison.OrdinalIgnoreCase);
        if (!matches) throw new InvalidOperationException("Missing expected resume Range.");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), deadline.Token);
        if (stall) await Task.Delay(Timeout.Infinite, deadline.Token);
    }
}

static string SaveFixture(string root, string slot, string contents)
{
    string version = Path.Combine(root, "0009000000000001", "test-user", slot, "v1");
    Directory.CreateDirectory(version);
    string blob = Path.Combine(version, "0");
    File.WriteAllText(blob, contents);
    return blob;
}

static bool SharesSameNtfsFile(string pathA, string pathB, out uint linkCount)
{
    linkCount = 0;
    if (!OperatingSystem.IsWindows())
        return false;
    using var handleA = File.OpenHandle(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var handleB = File.OpenHandle(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    if (!GetFileInformationByHandle(handleA, out var infoA) || !GetFileInformationByHandle(handleB, out var infoB))
        return false;
    linkCount = infoB.NumberOfLinks;
    return infoA.VolumeSerialNumber == infoB.VolumeSerialNumber
           && infoA.FileIndexHigh == infoB.FileIndexHigh
           && infoA.FileIndexLow == infoB.FileIndexLow;
}

[DllImport("kernel32.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

[StructLayout(LayoutKind.Sequential)]
struct ByHandleFileInformation
{
    public uint FileAttributes;
    public long CreationTime;
    public long LastAccessTime;
    public long LastWriteTime;
    public uint VolumeSerialNumber;
    public uint FileSizeHigh;
    public uint FileSizeLow;
    public uint NumberOfLinks;
    public uint FileIndexHigh;
    public uint FileIndexLow;
}
