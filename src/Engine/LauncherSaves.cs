using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class SaveSlot
{
    internal string Id { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string Version { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal long Size { get; init; }
    internal DateTime Modified { get; init; }
    internal string Provider { get; init; } = string.Empty;
    internal string User { get; init; } = string.Empty;
    internal List<string> Manifest { get; init; } = [];

    internal string ModifiedLabel => Modified == default
        ? string.Empty
        : Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    internal string SizeLabel => LauncherPaths.FormatBytes(Size);

    private static readonly Regex SlotIndexPattern = new(@"^SARC(\d+)(?:~|\z)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AutosavePrefixPattern = new(
        @"^\s*[\(\[（【]\s*(?:自动保存|自動保存|autosave|auto\s*save|オートセーブ)\s*[\)\]）】]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal int? SlotNumber
    {
        get
        {
            var match = SlotIndexPattern.Match(Id);
            return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                ? num
                : null;
        }
    }

    internal bool IsAutosave => SlotNumber switch
    {
        >= 0 and < LauncherSaves.ManualSlotCount => false,
        15 => true,
        _ => AutosavePrefixPattern.IsMatch(Title),
    };

    internal bool HasHeaderTitle { get; init; }

    // 与工坊一致，只认游戏载入标题末尾的百分比，不把清单回退名称当进度。
    private static readonly Regex ProgressSuffix = new(
        @"(?:^|\s|[(（])\s*([0-9]{1,3}(?:[.,][0-9]+)?)\s*[%％]\s*[)）]?\s*$", RegexOptions.Compiled);

    internal (string Title, double? Percent) DisplayProgress()
    {
        string title = CleanTitle;
        if (!HasHeaderTitle || title.Length == 0 || title.Any(char.IsControl)) return (title, null);
        var match = ProgressSuffix.Match(title);
        if (!match.Success || !double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out double value) || value > 100) return (title, null);
        string mission = title[..match.Index].Trim();
        return (Regex.IsMatch(mission, @"^SARC[0-9]+(?:~[0-9a-f]{16})?$", RegexOptions.IgnoreCase) ? "" : mission, value);
    }

    internal string CleanTitle
    {
        get
        {
            // A missing load-menu title can leave a container name in Title via the manifest.
            // Keep the ID for file operations, never present it as game progress.
            string text = AutosavePrefixPattern.Replace(Title, string.Empty).Trim();
            int separator = Id.IndexOf('~');
            if (text.Length == 0 || text.Equals(Id, StringComparison.OrdinalIgnoreCase) ||
                LauncherSaves.IsSafeSlotId(text) ||
                (separator > 0 && text.Equals(Id[..separator], StringComparison.OrdinalIgnoreCase)))
                return string.Empty;
            return text;
        }
    }
}

internal sealed class SaveRoot
{
    internal string Label { get; init; } = string.Empty;
    internal string Base { get; init; } = string.Empty;
    internal string Home { get; init; } = string.Empty;
    internal string TitleId { get; init; } = string.Empty;
    internal string SavesDir { get; init; } = string.Empty;
    internal int Slots { get; init; }
    internal DateTime Modified { get; init; }
    internal bool Missing { get; init; }
    internal bool Configured { get; init; }

    internal string ModifiedLabel => Modified == default
        ? "无记录"
        : Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

internal sealed class SaveOperationResult
{
    internal bool Ok { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal string File { get; init; } = string.Empty;
    internal long Bytes { get; init; }
    internal int Imported { get; init; }
    internal int Replaced { get; init; }
    internal string SavesDir { get; init; } = string.Empty;
    internal List<SaveSlot> Slots { get; init; } = [];
    internal List<string> Removed { get; init; } = [];

    internal string? FailureOperation { get; init; }
    internal string? DiagnosticReason { get; init; }
    internal static SaveOperationResult Fail(string error, string? operation = null, string? diagnosticReason = null) =>
        new() { Ok = false, Error = error, FailureOperation = operation, DiagnosticReason = diagnosticReason };
}

/// <summary>
/// Save-game management.
///
/// Every VIctory-family port keeps progress in the layout the engine writes:
///   &lt;home&gt;/data/&lt;titleId&gt;/saves/&lt;provider&gt;/&lt;user&gt;/&lt;slot&gt;~&lt;16hex&gt;/v&lt;N&gt;/{0,1,manifest}
/// <c>0</c> is the save blob, <c>1</c> the header (title at 0x24, UTF-16LE),
/// <c>manifest</c> is repeated [u32 LE length][UTF-8] strings.
/// This module only reads that layout and copies whole directories around; it
/// never parses or edits the save payload itself.
/// </summary>
internal sealed record SaveAccess(LauncherPortOperation Operations, Func<LauncherSettings> ReadSettings);

internal static partial class LauncherSaves
{
    // Presentation only. Paths, activation IDs and import mappings stay zero-based.
    internal static string ManualSlotLabel(int zeroBasedSlot) =>
        zeroBasedSlot is >= 0 and < ManualSlotCount
            ? (zeroBasedSlot + 1).ToString("D2", CultureInfo.InvariantCulture)
            : "–";

    internal static string ReservationScope(string repo, int profile, string root) =>
        ActivationDigest(repo.ToUpperInvariant(), profile.ToString(CultureInfo.InvariantCulture),
            Path.TrimEndingDirectorySeparator(root).ToUpperInvariant());

    internal static int ReserveManualSlot(int mask, int slot, bool reserve, bool[] occupied)
    {
        if (slot is < 0 or >= ManualSlotCount || occupied.Length != ManualSlotCount || occupied[slot])
            throw new InvalidOperationException();
        int next = reserve ? mask | (1 << slot) : mask & ~(1 << slot);
        for (int i = 0; i < ManualSlotCount; ++i)
            if (occupied[i]) next &= ~(1 << i);
        return next & ((1 << ManualSlotCount) - 1);
    }

    private static readonly Regex SlotPattern = new(@"^SARC.*~[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 存档槽 id 是否可以被安全地拼进路径：必须是单个名字（不带分隔符、不是 "." / ".."），
    /// 且长得像真实槽位名。所有「用 slotId 拼路径去动文件」的入口都先过这一关。
    /// </summary>
    internal static bool IsSafeSlotId(string? slotId) =>
        !string.IsNullOrEmpty(slotId)
        && SlotPattern.IsMatch(slotId)
        && Path.GetFileName(slotId) == slotId;
    /// <summary>玩家档案与首启设置（Player~* / SettingsProfileSettings~* / SARC*）均按此格式命名，导入/同步时需一并带上。</summary>
    private static readonly Regex ContainerPattern = new(@"^.+~[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^v(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ProviderPattern = new(@"^\d{6,}$", RegexOptions.Compiled);
    private static readonly Regex TitlePattern = new(@"^[0-9A-Fa-f]{6,16}$", RegexOptions.Compiled);

    /// <summary>显式声明数据根的端口把存档写在 <c>&lt;dataDir&gt;/&lt;titleId&gt;/saves</c>。</summary>
    internal static bool UsesDirectDataDir(string? repo) => LauncherPortRegistry.UsesDirectDataDir(repo);

    /// <summary>EngineHook 把存档写在 <c>&lt;ENGINEHOOK_HOME&gt;/saves/&lt;titleId&gt;/saves</c>。</summary>
    internal static bool UsesEngineHookSaveLayout(string? repo) => LauncherPortRegistry.UsesEngineHookSaveLayout(repo);

    /// <summary>解析目录连接点 / 符号链接后的规范路径，避免如 victory → darner 的联接被当成两份重复存档。</summary>
    internal static string CanonicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            string full = Path.GetFullPath(path);
            var current = new DirectoryInfo(full);
            var trailing = new Stack<string>();
            while (current is not null)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var link = Directory.ResolveLinkTarget(current.FullName, returnFinalTarget: true);
                    if (link is not null)
                    {
                        string resolved = link.FullName;
                        while (trailing.Count > 0)
                            resolved = Path.Combine(resolved, trailing.Pop());
                        return Path.GetFullPath(resolved).TrimEnd('\\', '/');
                    }
                }
                trailing.Push(current.Name);
                current = current.Parent;
            }
            return full.TrimEnd('\\', '/');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return path.TrimEnd('\\', '/');
        }
    }

    internal static string SavedGamesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");

    internal static string LocalAppDataDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>manifest = repeated [u32 little-endian length][UTF-8 bytes].</summary>
    internal static List<string> ReadManifest(string file)
    {
        var values = new List<string>();
        byte[] buffer;
        try
        {
            buffer = File.ReadAllBytes(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return values;
        }

        int at = 0;
        while (at + 4 <= buffer.Length && values.Count < 16)
        {
            uint length = BitConverter.ToUInt32(buffer, at);
            at += 4;
            if (length == 0 || length > 512 || at + length > buffer.Length)
                break;
            values.Add(Encoding.UTF8.GetString(buffer, at, (int)length));
            at += (int)length;
        }
        return values;
    }

    /// <summary>The slot title the game shows in its load menu.</summary>
    internal static string ReadTitle(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= 0x24)
                return string.Empty;
            stream.Seek(0x24, SeekOrigin.Begin);
            int want = (int)Math.Min(160, stream.Length - 0x24);
            byte[] buffer = new byte[want];
            int read = stream.Read(buffer, 0, want);
            string text = Encoding.Unicode.GetString(buffer, 0, read);
            int end = text.IndexOf('\0');
            return (end >= 0 ? text[..end] : text).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static (string Name, int Number, string Dir)? HighestVersion(string slotDir)
    {
        (string Name, int Number, string Dir)? best = null;
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(slotDir))
            {
                var match = VersionPattern.Match(Path.GetFileName(dir));
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int number))
                    continue;
                if (best is null || number > best.Value.Number)
                    best = (Path.GetFileName(dir), number, dir);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return best;
    }

    private static SaveSlot? ReadSlot(string slotDir)
    {
        var version = HighestVersion(slotDir);
        if (version is null)
            return null;

        string blob = Path.Combine(version.Value.Dir, "0");
        var info = new FileInfo(blob);
        if (!info.Exists || info.Length == 0)
            return null;

        var manifest = ReadManifest(Path.Combine(version.Value.Dir, "manifest"));
        string title = ReadTitle(Path.Combine(version.Value.Dir, "1"));
        return new SaveSlot
        {
            Id = Path.GetFileName(slotDir),
            Dir = slotDir,
            Version = version.Value.Name,
            HasHeaderTitle = title.Length > 0,
            Title = title.Length > 0 ? title : manifest.FirstOrDefault() ?? Path.GetFileName(slotDir),
            Size = info.Length,
            Modified = info.LastWriteTimeUtc,
            Manifest = manifest,
        };
    }

    // Only the interactive listing repairs missing slots. Scans and MCP previews stay read-only.
    internal static void EnsureReplacementsRecovered(SaveAccess access, string savesDir)
    {
        if (InCnfSaves(savesDir)) return;
        if (!TryLocalSavePath(savesDir, out string root) || InsideSaveContainer(root)) return;
        // A named mutex is reentrant on one thread. Do not recover a pending delete
        // during a settings notification, or race another launcher operation.
        using var lease = access.Operations.TryEnter();
        if (lease is null) return;
        try
        {
            using var mutex = new Mutex(false, SaveMutationMutex);
            if (!TryAcquireSaveMutex(mutex)) return;
            try { RecoverSaveSlots(access, root); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
        {
            LauncherLog.Write("saves", $"存档恢复未完成：{error.Message}");
        }
    }

    internal static List<SaveSlot> ListSlots(string savesDir, SaveAccess? recovery = null)
    {
        var slots = new List<SaveSlot>();
        if (string.IsNullOrWhiteSpace(savesDir) || !Directory.Exists(savesDir))
            return slots;

        if (recovery != null) EnsureReplacementsRecovered(recovery, savesDir);

        foreach (string providerDir in SafeDirectories(savesDir))
        {
            string provider = Path.GetFileName(providerDir);
            if (!ProviderPattern.IsMatch(provider))
                continue;
            foreach (string userDir in SafeDirectories(providerDir))
            {
                foreach (string slotDir in SafeDirectories(userDir))
                {
                    if (!SlotPattern.IsMatch(Path.GetFileName(slotDir)))
                        continue;
                    var slot = ReadSlot(slotDir);
                    if (slot is null)
                        continue;
                    slots.Add(new SaveSlot
                    {
                        Id = slot.Id,
                        Dir = slot.Dir,
                        Version = slot.Version,
                        Title = slot.Title,
                        HasHeaderTitle = slot.HasHeaderTitle,
                        Size = slot.Size,
                        Modified = slot.Modified,
                        Provider = provider,
                        User = Path.GetFileName(userDir),
                        Manifest = slot.Manifest,
                    });
                }
            }
        }
        return slots.OrderByDescending(slot => slot.Modified).ToList();
    }

    private static List<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static SaveRoot? DescribeRootIn(string containerDir, string baseDir, bool directLayout, bool configured,
        string? suffixOverride = null, string? homeOverride = null)
    {
        foreach (string titleDir in SafeDirectories(containerDir))
        {
            if (!TitlePattern.IsMatch(Path.GetFileName(titleDir)))
                continue;
            string savesDir = Path.Combine(titleDir, "saves");
            if (!Directory.Exists(savesDir))
                continue;

            var slots = ListSlotsReadOnly(savesDir);
            DateTime modified = slots.Count == 0 ? default : slots.Max(slot => slot.Modified);
            string name = Path.GetFileName(baseDir);
            string parent = Path.GetFileName(Path.GetDirectoryName(baseDir) ?? string.Empty);
            string suffix = suffixOverride ?? (directLayout ? " (larp / mandy)" : string.Empty);

            return new SaveRoot
            {
                Label = (parent == "Saved Games" ? $"文档 / {name}" : $"本地 / {name}") + suffix,
                Base = baseDir,
                Home = homeOverride ?? (directLayout ? "direct" : name),
                TitleId = Path.GetFileName(titleDir),
                SavesDir = savesDir,
                Slots = slots.Count,
                Modified = modified,
                Configured = configured,
            };
        }
        return null;
    }

    /// <summary>Traditional port layout: &lt;base&gt;/data/&lt;titleId&gt;/saves.</summary>
    internal static SaveRoot? DescribeDataRoot(string baseDir, bool configured = false) =>
        DescribeRootIn(Path.Combine(baseDir, "data"), baseDir, directLayout: false, configured);

    /// <summary>Direct LARP_DATA_DIR layout: &lt;base&gt;/&lt;titleId&gt;/saves.</summary>
    internal static SaveRoot? DescribeDirectRoot(string baseDir, bool configured = false) =>
        DescribeRootIn(baseDir, baseDir, directLayout: true, configured);

    /// <summary>EngineHook layout: &lt;ENGINEHOOK_HOME&gt;/saves/&lt;titleId&gt;/saves.</summary>
    internal static SaveRoot? DescribeEngineHookRoot(string baseDir, bool configured = false) =>
        DescribeRootIn(Path.Combine(baseDir, "saves"), baseDir, directLayout: false, configured,
            suffixOverride: " (EngineHook)", homeOverride: "enginehook");

    /// <summary>A save root is &lt;base&gt;/data/&lt;titleId&gt;/saves, &lt;base&gt;/&lt;titleId&gt;/saves for larp, or &lt;base&gt;/saves/&lt;titleId&gt;/saves for EngineHook.</summary>
    internal static SaveRoot? DescribeRoot(string baseDir, bool configured = false) =>
        DescribeDataRoot(baseDir, configured) ?? DescribeDirectRoot(baseDir, configured) ?? DescribeEngineHookRoot(baseDir, configured);

    /// <summary>Every save root this machine has, newest activity first (junctions deduplicated).</summary>
    internal static List<SaveRoot> DiscoverRoots(LauncherSettings? settings = null)
    {
        var found = new List<SaveRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var bases = new List<string>
        {
            LauncherPaths.DataDir,
            Path.Combine(LauncherPaths.DataDir, "enginehook"),
        };
        if (!string.IsNullOrWhiteSpace(settings?.GameDir))
            bases.Add(settings.GameDir);
        foreach (string home in LauncherPortRegistry.KnownSaveHomes)
        {
            bases.Add(Path.Combine(SavedGamesDir, home));
            bases.Add(Path.Combine(LocalAppDataDir, home));
        }
        foreach (string baseDir in bases)
        {
            if (!Directory.Exists(baseDir))
                continue;
            string canonicalBase = CanonicalPath(baseDir);
            string resolvedBase = canonicalBase.Length > 0 ? canonicalBase : baseDir;
            foreach (var root in new[] { DescribeDataRoot(resolvedBase), DescribeDirectRoot(resolvedBase), DescribeEngineHookRoot(resolvedBase) })
            {
                if (root is null || !seen.Add(CanonicalPath(root.SavesDir)))
                    continue;
                found.Add(root);
            }
        }

        // Forks that rename their home folder still use the same layout.
        foreach (string parent in new[] { SavedGamesDir, LocalAppDataDir })
        {
            foreach (string dir in SafeDirectories(parent))
            {
                string canonicalBase = CanonicalPath(dir);
                if (!Directory.Exists(Path.Combine(canonicalBase, "data")))
                    continue;
                var root = DescribeRoot(canonicalBase);
                if (root is null || !seen.Add(CanonicalPath(root.SavesDir)))
                    continue;
                found.Add(root);
            }
        }

        if (settings?.Saves.Dir is { Length: > 0 } configured &&
            TrySaveTarget(configured, settings, out var custom, out var slots) && seen.Add(custom))
        {
            found.Add(new SaveRoot
            {
                Label = Path.GetFileName(custom), Home = "custom", Base = DataRootOf(custom),
                SavesDir = custom, Configured = true, Slots = slots.Count,
                Modified = slots.Count == 0 ? default : slots[0].Modified,
            });
        }
        return found.OrderByDescending(root => root.Modified).ToList();
    }

    internal static string ProfilesDir => Path.Combine(LauncherPaths.SaveRootDir, "profiles");

    // A slot belongs to a root, provider and player. Equal titles, timestamps or byte
    // counts say nothing about whether two files contain the same progress.
    internal sealed record SlotChoice(string RootDir, string Label, SaveSlot Slot, bool IsActive, bool Ambiguous);
    internal sealed record SlotList(string Current, bool Exists, bool CanBackup, List<SlotChoice> Slots);

    internal static bool IsCurrentChoice(SlotChoice choice)
    {
        if (choice.Ambiguous) return false;
        var matching = ListSlots(choice.RootDir).Where(s => SavePathComparer.Equals(s.Id, choice.Slot.Id)).Take(2).ToList();
        return matching.Count == 1 && SavePathComparer.Equals(matching[0].Dir, choice.Slot.Dir) &&
            matching[0].Version == choice.Slot.Version && matching[0].Size == choice.Slot.Size &&
            matching[0].Modified == choice.Slot.Modified;
    }

    internal static SlotList ReadSlotChoices(LauncherSettings settings, string repo, string currentLabel,
        string activeId, string pendingSource, SaveAccess? recovery = null, Func<List<SaveRoot>>? discover = null)
    {
        string current = ResolveSavesDirFor(settings, repo);
        if (IsCnf(repo)) return ReadCnfChoices(current);
        string primary = CanonicalPath(current);
        string selectedRoot = pendingSource.Length > 0 ? CanonicalPath(pendingSource) : primary;
        var seen = new HashSet<string>(SavePathComparer);
        var result = new List<SlotChoice>();
        void Add(string directory, string label)
        {
            string root = CanonicalPath(directory);
            if (root.Length == 0 || !seen.Add(root)) return;
            var slots = ListSlots(directory, recovery);
            // The on-disk activation format stores root + ID. Never guess between
            // players sharing an ID in one root. Both remain available for export.
            var collisions = slots.GroupBy(s => s.Id, SavePathComparer)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(SavePathComparer);
            foreach (var slot in slots)
            {
                bool ambiguous = collisions.Contains(slot.Id);
                bool active = !ambiguous && SavePathComparer.Equals(root, selectedRoot) &&
                    SavePathComparer.Equals(slot.Id, activeId);
                result.Add(new(directory, label, slot, active, ambiguous));
            }
        }
        Add(current, currentLabel);
        bool canBackup = result.Count > 0;
        if (settings.Saves.Profile == 0 && settings.Saves.Dir.Length == 0)
        {
            foreach (var root in discover?.Invoke() ?? DiscoverRoots(settings))
                Add(root.SavesDir, root.Label);
        }
        return new(current, Directory.Exists(current), canBackup, result);
    }

    internal static string ProfileHome(string parent, int id) =>
        id > 0 ? Path.Combine(parent, id.ToString(CultureInfo.InvariantCulture)) : LauncherPaths.SaveRootDir;

    internal static string ProfileSaves(string home) =>
        Path.Combine(home, "data", "7952987A", "saves");

    internal static string ProfileName(string home, string fallback)
    {
        try
        {
            var file = new FileInfo(Path.Combine(home, "name.txt"));
            if (file.Exists && file.Length <= 256 && SafeSaveEntry(file))
            {
                string name = File.ReadAllText(file.FullName).Trim();
                if (name.Length is > 0 and <= 40 && !name.Any(char.IsControl)) return name;
            }
        }
        catch (Exception error) when (SaveIoError(error)) { }
        return fallback;
    }

    internal static int NextProfile(string parent)
    {
        int id = 1;
        while (Path.Exists(ProfileHome(parent, id)) || Path.Exists(Path.Combine(parent, $"deleted-{id}")))
            id++;
        return id;
    }

    internal static SaveOperationResult RemoveProfile(SaveAccess access, LauncherSettings settings, string parent, Func<bool> persist)
    {
        int id = settings.Saves.Profile;
        if (id <= 0) return SaveOperationResult.Fail("无法删除原始存档");
        using var lease = access.Operations.TryEnter();
        if (lease is null || Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
        try
        {
            using var mutex = new Mutex(false, SaveMutationMutex);
            if (!TryAcquireSaveMutex(mutex)) return FolderBusy();
            try
            {
                string home = ProfileHome(parent, id);
                string removed = Path.Combine(parent, $"deleted-{id}");
                if (!TryLocalSavePath(home, out _)) return SaveOperationResult.Fail("存档目录不可用");
                Directory.Move(home, removed);
                bool saved = false;
                try
                {
                    string prefix = SlotKey(settings.Saves, string.Empty);
                    settings.Saves.Profile = 0;
                    saved = TryChangeSelection(settings, persist, saves =>
                    {
                        foreach (var map in new[] { saves.ActiveSlots, saves.PendingSlotSources, saves.PendingSlotActivations })
                            foreach (string key in map.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                                map.Remove(key);
                    });
                    return saved ? new SaveOperationResult { Ok = true } : SaveOperationResult.Fail("无法保存存档设置");
                }
                finally
                {
                    if (!saved)
                    {
                        settings.Saves.Profile = id;
                        Directory.Move(removed, home);
                    }
                }
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) when (SaveIoError(error)) { return SaveOperationResult.Fail(error.Message); }
    }

    internal static string SlotKey(SaveSettings saves, string repo) =>
        saves.Profile > 0 ? $"profile:{saves.Profile}:{repo}" : repo;

    internal static string SelectedSlot(SaveSettings saves, string repo) =>
        saves.ActiveSlots.TryGetValue(PendingKey(saves, repo), out var slot)
            ? slot ?? string.Empty : saves.Profile > 0 ? string.Empty : saves.ActiveSlot;

    // Both layouts share <home>/data so switching ports keeps the same progress.
    internal static bool RouteProfile(Dictionary<string, string> env, string home, string prefix)
    {
        if (string.Equals(prefix, "ENGINEHOOK", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Directory.Exists(ProfileSaves(home)))
            return false;
        return PortSaveEnvironment.RouteProfile(env, home, prefix);
    }

    internal static string ResolveSavesDir(LauncherSettings? settings)
    {
        if (IsCnf(settings?.Ui.SelectedRepo)) return CnfSavesDir;
        if (settings?.Saves.Profile is > 0)
            return ProfileSaves(ProfileHome(ProfilesDir, settings.Saves.Profile));
        string configured = settings?.Saves.Dir ?? string.Empty;
        if (configured.Length > 0)
            return configured;
        if (!string.IsNullOrWhiteSpace(settings?.Ui.SelectedRepo))
            return ManagedSavesDir(settings.Ui.SelectedRepo);
        // 启动器通过 *_HOME={dataDir} 让端口读写 LauncherPaths.DataDir 下的存档，
        // 即使这里暂时是空的也必须优先作为默认导入/激活目标。
        if (DescribeRoot(LauncherPaths.DataDir) is { } launcherRoot)
            return launcherRoot.SavesDir;
        var roots = DiscoverRoots(settings);
        return roots.Count > 0 ? roots[0].SavesDir : string.Empty;
    }

    internal static string HomeHintFor(string? repo) => LauncherPortRegistry.SaveHomeFor(repo);

    /// <summary>The saves directory a given repo should use.</summary>
    internal static string ResolveSavesDirFor(LauncherSettings? settings, string? repo)
    {
        if (IsCnf(repo)) return CnfSavesDir;
        if (settings?.Saves.Profile is > 0)
            return ProfileSaves(ProfileHome(ProfilesDir, settings.Saves.Profile));
        string configured = settings?.Saves.Dir ?? string.Empty;
        if (configured.Length > 0)
            return configured;

        return string.IsNullOrWhiteSpace(repo) ? ResolveSavesDir(settings) : ManagedSavesDir(repo);
    }

    private static string ManagedSavesDir(string repo) => ResolveTitleSavesDir(ManagedTitleRoot(repo));

    private static string ManagedTitleRoot(string repo) =>
        UsesEngineHookSaveLayout(repo)
            ? Path.Combine(LauncherPaths.DataDir, "enginehook", "saves")
            : UsesDirectDataDir(repo)
                ? LauncherPaths.DataDir
                : Path.Combine(LauncherPaths.DataDir, "data");

    // Never infer the title from another port when this runtime is still empty.
    private static string ResolveTitleSavesDir(string titleRoot)
    {
        string known = Path.Combine(titleRoot, "7952987A", "saves");
        return Directory.Exists(known) ? known : DescribeDirectRoot(titleRoot)?.SavesDir ?? known;
    }

    /// <summary>根据启动计划的 *_DATA_DIR / *_HOME 环境变量解析游戏进程实际读取的 saves 目录。</summary>
    internal static string ResolveRuntimeSavesDir(IReadOnlyDictionary<string, string> env, string defaultDataDir)
    {
        if (!PortSaveEnvironment.TryDataRoot(env, out var root)) return string.Empty;
        if (root is not null) return ResolveTitleSavesDir(root);

        foreach ((string key, string value) in env)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && key.Equals("ENGINEHOOK_HOME", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveTitleSavesDir(Path.Combine(value, "saves"));
            }
        }

        string homeDir = defaultDataDir;
        foreach ((string key, string value) in env)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && key.EndsWith("_HOME", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("XDG_CACHE_HOME", StringComparison.OrdinalIgnoreCase))
            {
                homeDir = value;
                break;
            }
        }

        return ResolveTitleSavesDir(Path.Combine(homeDir, "data"));
    }

    internal static string DataRootOf(string savesDir) => Path.GetDirectoryName(savesDir) ?? string.Empty;

    internal static string BackupDirOf(LauncherSettings? settings)
    {
        string configured = settings?.Saves.BackupDir ?? string.Empty;
        if (IsCnf(settings?.Ui.SelectedRepo))
            return Path.Combine(configured.Length > 0 ? configured : LauncherPaths.SaveBackupDir, "cnf-v2");
        if (settings?.Saves.Profile is > 0)
        {
            string root = configured.Length > 0 ? configured : Path.Combine(LauncherPaths.SaveRootDir, "backups");
            return Path.Combine(root, $"profile-{settings.Saves.Profile}");
        }
        return configured.Length > 0 ? configured : LauncherPaths.SaveBackupDir;
    }

    // Recognize legacy second-resolution names as well as the current millisecond format.
    private static readonly Regex BackupNamePattern = new(
        @"^saves-[0-9]{8}-[0-9]{6}(?:[0-9]{3}-[a-f0-9]{4,32})?(?:-.+)?\.zip\z", RegexOptions.IgnoreCase);

    /// <summary>毫秒 + 短随机后缀：同一秒内两次备份不会再撞到同一个文件名。</summary>
    private static string UniqueStamp(DateTime when) =>
        when.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N")[..12];

    internal sealed record BackupInfo(int FileCount, int SlotCount, long TotalUncompressedBytes, string Status)
    {
        internal string? CnfDigest { get; init; }
        internal bool SuspiciouslyEmpty => Status is "empty" or "no_save_slots";
    }

    // CNF binds confirmation to the full archive. Legacy previews use directory metadata.
    internal static BackupInfo InspectBackup(string file)
    {
        try
        {
            using var zip = ZipFile.OpenRead(file);
            if (zip.Entries.Count > LauncherArchive.MaxEntries) return new(0, 0, 0, "invalid_zip");
            if (zip.Entries.Any(e => e.FullName.Replace('\\', '/').StartsWith(CnfArchiveRoot, StringComparison.OrdinalIgnoreCase)))
            {
                var info = InspectCnfArchive(zip);
                using var input = File.OpenRead(file);
                return info with { CnfDigest = Convert.ToHexString(SHA256.HashData(input)) };
            }
            int files = 0;
            long bytes = 0;
            var versions = new Dictionary<string, (int Version, bool HasData)>(StringComparer.OrdinalIgnoreCase);
            var roots = new HashSet<string>(SavePathComparer);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                bool folder = name.EndsWith('/');
                string[] parts = name.Split('/');
                if (name.StartsWith('/') || name.Contains(':') || parts.Contains("..") ||
                    (!folder && !paths.Add(name))) return new(0, 0, 0, "invalid_zip");
                if (!folder)
                {
                    files++;
                    bytes = checked(bytes + entry.Length);
                    if (bytes > LauncherArchive.MaxExpandedBytes) return new(0, 0, 0, "invalid_zip");
                }
                if (parts.Length < 5 || !ProviderPattern.IsMatch(parts[^5]) || parts[^4].Length == 0 ||
                    !IsSafeSlotId(parts[^3]) || VersionPattern.Match(parts[^2]) is not { Success: true } match ||
                    !int.TryParse(match.Groups[1].Value, out int version)) continue;
                string slot = string.Join('/', parts, 0, parts.Length - 2);
                roots.Add(string.Join('/', parts, 0, parts.Length - 5));
                bool progress = parts[^1] == "0" && entry.Length > 0;
                if (!versions.TryGetValue(slot, out var previous) || version > previous.Version ||
                    (version == previous.Version && progress))
                    versions[slot] = (version, progress);
            }
            int slots = versions.Values.Count(v => v.HasData);
            return new(files, slots, bytes, bytes == 0 ? "empty" : slots == 0 ? "no_save_slots" :
                roots.Count > 1 ? "multiple_roots" : "ok");
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException or NotSupportedException)
        {
            return new(0, 0, 0, "invalid_zip");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(0, 0, 0, "unreadable");
        }
    }

    // A slot activation changes the newest payload's timestamp without changing
    // any bytes. Match the restored load order, ignoring absolute timestamps.
    private static IEnumerable<(string Slot, bool Tied)> BackupSlotOrder(ZipArchive archive)
    {
        var latest = new Dictionary<string, (int Version, ZipArchiveEntry? Payload)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var parts = entry.FullName.Replace('\\', '/').Split('/');
            if (parts.Length != 5 || !ProviderPattern.IsMatch(parts[0]) || !IsSafeSlotId(parts[2]) ||
                VersionPattern.Match(parts[3]) is not { Success: true } match ||
                !int.TryParse(match.Groups[1].Value, out int version)) continue;
            string slot = string.Join('/', parts, 0, 3);
            var payload = parts[4] == "0" && entry.Length > 0 ? entry : null;
            if (!latest.TryGetValue(slot, out var prev) || version > prev.Version ||
                (version == prev.Version && payload is not null))
                latest[slot] = (version, payload);
        }

        DateTimeOffset? last = null;
        foreach (var item in latest.Where(pair => pair.Value.Payload != null)
            .OrderByDescending(pair => pair.Value.Payload!.LastWriteTime)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var time = item.Value.Payload!.LastWriteTime;
            yield return (item.Key, last == time);
            last = time;
        }
    }

    // Only invoked during an automatic backup, never by listing. Metadata alone is
    // insufficient: same-size progress can change even within a single second.
    private static bool SameBackupContent(string candidate, string existing)
    {
        try
        {
            using var current = ZipFile.OpenRead(candidate);
            using var previous = ZipFile.OpenRead(existing);
            if (current.Entries.Count != previous.Entries.Count ||
                !BackupSlotOrder(current).SequenceEqual(BackupSlotOrder(previous))) return false;
            var left = new byte[65536];
            var right = new byte[left.Length];
            foreach (var entry in current.Entries)
            {
                var other = previous.GetEntry(entry.FullName);
                if (other is null || entry.Length != other.Length || entry.Crc32 != other.Crc32 ||
                    (entry.FullName.StartsWith(CnfArchiveRoot, StringComparison.Ordinal) &&
                        entry.LastWriteTime != other.LastWriteTime)) return false;
                using var a = entry.Open();
                using var b = other.Open();
                int read;
                while ((read = a.Read(left)) != 0)
                {
                    b.ReadExactly(right, 0, read);
                    if (!left.AsSpan(0, read).SequenceEqual(right.AsSpan(0, read))) return false;
                }
                if (b.ReadByte() != -1) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    // Hold the launch/restore lease before scheduling work, even while the pool is busy.
    // A Windows mutex must be acquired and released on the same worker. Never await inside it.
    internal static async Task<SaveOperationResult> RunArchiveAsync(SaveAccess access, Func<SaveOperationResult> write)
    {
        using var lease = access.Operations.TryEnter();
        if (lease is null) return FolderBusy();
        return await Task.Run(() =>
        {
            try
            {
                using var mutex = new Mutex(false, SaveMutationMutex);
                if (!TryAcquireSaveMutex(mutex)) return FolderBusy();
                try { return write(); }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
            {
                return SaveOperationResult.Fail(error.Message, "SaveArchive");
            }
        }).ConfigureAwait(false);
    }

    private static readonly object BackupGate = new();

    /// <summary>Stage a complete archive beside its destination before replacing an export or publishing a backup.</summary>
    private static SaveOperationResult ZipDirectory(string sourceDir, string file, bool backup = false, bool automatic = false,
        Func<SaveOperationResult?>? beforePublish = null, string? cnfSlot = null)
    {
        string? temporary = null;
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
            bool cnf = SavePathComparer.Equals(sourceDir, CnfSavesDir);
            if (InCnfSaves(file) || (cnf && !TryLocalSavePath(dir, out _, allowMissing: true)))
                return SaveOperationResult.Fail("存档导出位置无效。", "SaveInvalid");
            LauncherPaths.EnsureDir(dir);
            string staging = Path.Combine(dir, $".vi-save-{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = staging;
                if (cnf) WriteCnfArchive(sourceDir, output, cnfSlot);
                else ZipFile.CreateFromDirectory(sourceDir, output, CompressionLevel.Optimal, includeBaseDirectory: false);
            }
            var info = InspectBackup(staging);
            if (info.Status != (cnf ? "cnf" : "ok"))
                return SaveOperationResult.Fail(info.SuspiciouslyEmpty ? "没有找到包含游戏进度的存档槽，未生成备份。" : "无法验证存档压缩包，未保存。");
            if (automatic)
            {
                var now = DateTime.UtcNow;
                foreach (var prior in ListBackups(dir))
                {
                    if (prior.At < now.AddMinutes(-1)) break;
                    if (prior.At > now || !BackupNamePattern.IsMatch(prior.Name)) continue;
                    if (SameBackupContent(staging, prior.File))
                        return beforePublish?.Invoke() ?? new SaveOperationResult { Ok = true, File = prior.File, Bytes = prior.Bytes };
                }
            }
            if (beforePublish?.Invoke() is { } failure) return failure;
            File.Move(staging, file, overwrite: !backup);
            temporary = null;
            return new SaveOperationResult { Ok = true, File = file, Bytes = new FileInfo(file).Length, Imported = info.SlotCount };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return SaveOperationResult.Fail($"压缩失败：{error.Message}");
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static SaveOperationResult Backup(LauncherSettings settings, string? savesDir = null, string label = "",
        bool automatic = false, string? preserveArchive = null, Func<SaveOperationResult?>? beforePublish = null)
    {
        string source = savesDir ?? ResolveSavesDir(settings);
        if (IsCnf(settings.Ui.SelectedRepo) != SavePathComparer.Equals(source, CnfSavesDir))
            return SaveOperationResult.Fail("存档来源已更改。", "SaveInvalid");
        if (source.Length == 0 || !Directory.Exists(source))
            return SaveOperationResult.Fail("没有找到存档目录，请先选择游戏存档位置");

        return BackupTo(source, BackupDirOf(settings), settings.Saves.KeepBackups, label, automatic, preserveArchive, beforePublish);
    }

    private static SaveOperationResult BackupTo(string source, string dir, int keep, string label,
        bool automatic, string? preserveArchive, Func<SaveOperationResult?>? beforePublish)
    {
        if (label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return SaveOperationResult.Fail("备份标签含有无效字符");
        lock (BackupGate)
        {
            string name = $"saves-{UniqueStamp(DateTime.Now)}{(label.Length > 0 ? $"-{label}" : string.Empty)}.zip";
            string target = Path.Combine(dir, name);
            var result = ZipDirectory(source, target, backup: true, automatic: automatic, beforePublish: beforePublish);
            if (!result.Ok) return result;
            return new SaveOperationResult
            {
                Ok = true, File = result.File, Bytes = result.Bytes, SavesDir = source,
                Removed = result.File == target ? PruneBackups(dir, keep, target, preserveArchive) : []
            };
        }
    }

    private static List<string> PruneBackups(string dir, int keep, string latest, string? preserveArchive)
    {
        int limit = Math.Max(1, keep);
        var removed = new List<string>();
        List<FileInfo> files;
        try
        {
            if (!Directory.Exists(dir))
                return removed;
            files = new DirectoryInfo(dir).GetFiles("saves-*.zip")
                .Where(file => BackupNamePattern.IsMatch(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(file => file.FullName.Equals(Path.GetFullPath(latest), StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(file => file.LastWriteTimeUtc).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return removed;
        }

        foreach (var file in files.Skip(limit))
        {
            if (preserveArchive is not null && file.FullName.Equals(Path.GetFullPath(preserveArchive), StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                file.Delete();
                removed.Add(file.Name);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return removed;
    }

    internal static List<(string File, string Name, long Bytes, DateTime At)> ListBackups(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return [];
            return new DirectoryInfo(dir).GetFiles("*.zip")
                .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => (file.FullName, file.Name, file.Length, file.LastWriteTimeUtc))
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Find the saves directory inside an extracted archive. Accepted shapes:
    /// saves/…, &lt;titleId&gt;/saves/…, data/&lt;titleId&gt;/saves/…, &lt;provider&gt;/…
    /// </summary>
    internal static string LocateSavesIn(string extractedDir)
    {
        string direct = Path.Combine(extractedDir, "saves");
        if (Directory.Exists(direct))
            return direct;

        string data = Path.Combine(extractedDir, "data");
        if (Directory.Exists(data))
        {
            foreach (string title in SafeDirectories(data))
            {
                string candidate = Path.Combine(title, "saves");
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }

        foreach (string entry in SafeDirectories(extractedDir))
        {
            string nested = Path.Combine(entry, "saves");
            if (Directory.Exists(nested))
                return nested;
        }

        if (SafeDirectories(extractedDir).Any(dir => ProviderPattern.IsMatch(Path.GetFileName(dir))))
            return extractedDir;

        foreach (string entry in SafeDirectories(extractedDir))
        {
            if (SafeDirectories(entry).Any(dir => ProviderPattern.IsMatch(Path.GetFileName(dir))))
                return entry;
        }
        return string.Empty;
    }

    /// <summary>Import a save archive into the saves directory, backing up first.</summary>
    internal static async Task<SaveOperationResult> ImportArchiveAsync(LauncherSettings settings, string archive,
        string? savesDir, Action<string>? onProgress, CancellationToken cancellation)
    {
        if (!File.Exists(archive))
            return SaveOperationResult.Fail("存档包不存在");

        string target = savesDir ?? ResolveSavesDir(settings);
        if (IsCnf(settings.Ui.SelectedRepo) || InCnfSaves(target))
            return SaveOperationResult.Fail("CNF 存档仅支持查看和导出。", "SaveInvalid");
        if (target.Length == 0)
            return SaveOperationResult.Fail("还没有存档目录：请先选择游戏存档位置，或先启动一次游戏让端口生成存档");

        string work = Path.Combine(Path.GetTempPath(), "vi-launcher-saves", $"{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        LauncherPaths.EnsureDir(work);
        try
        {
            onProgress?.Invoke("正在解压存档包…");
            try
            {
                await ExtractSaveArchiveAsync(archive, work, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                              or NotSupportedException or OperationCanceledException)
            {
                return SaveOperationResult.Fail($"解压失败：{error.Message}");
            }

            string source = LocateSavesIn(work);
            if (source.Length == 0)
                return SaveOperationResult.Fail("这个压缩包里没有找到存档结构（saves/<provider>/…）");

            var slots = ListSlots(source);
            if (slots.Count == 0)
                return SaveOperationResult.Fail("压缩包里没有可识别的存档槽（SARC… 目录）");

            if (settings.Saves.AutoBackup && Directory.Exists(target) && ListSlots(target).Count > 0)
            {
                onProgress?.Invoke("正在备份当前存档…");
                var backup = Backup(settings, target, "before-import", automatic: true, preserveArchive: archive);
                if (!backup.Ok)
                    return backup;
            }

            onProgress?.Invoke($"正在导入 {slots.Count} 个存档…");
            int replaced = 0;
            foreach (string providerDir in SafeDirectories(source))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string destinationUser = Path.Combine(target, provider, Path.GetFileName(userDir));
                    foreach (string entryDir in SafeDirectories(userDir))
                    {
                        string entryName = Path.GetFileName(entryDir);
                        if (!ContainerPattern.IsMatch(entryName) || HighestVersion(entryDir) is null)
                            continue;
                        string destination = Path.Combine(destinationUser, entryName);
                        if (Directory.Exists(destination))
                        {
                            if (SlotPattern.IsMatch(entryName))
                                replaced += 1;
                        }
                        try
                        {
                            ReplaceSaveContainer(entryDir, destination);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                          or NotSupportedException or ArgumentException)
                        {
                            // 复制失败时旧目录原样保留，导入整体中止并报出具体槽位。
                            return SaveOperationResult.Fail(
                                $"复制存档 {entryName} 失败，未做替换（原存档保持不动）：{error.Message}");
                        }
                    }
                }
            }

            return new SaveOperationResult
            {
                Ok = true,
                Imported = slots.Count,
                Replaced = replaced,
                SavesDir = target,
                Slots = ListSlots(target).Where(slot => slots.Any(imported =>
                    imported.Id == slot.Id && imported.Provider == slot.Provider && imported.User == slot.User)).ToList(),
            };
        }
        finally
        {
            LauncherPaths.DeleteTree(work);
        }
    }

    /// <summary>Export one slot set (or the whole saves folder) as a zip.</summary>
    internal static SaveOperationResult Export(LauncherSettings settings, string? savesDir, string destination,
        IReadOnlyCollection<string>? slotIds = null, string? selectedDirectory = null)
    {
        string target = savesDir ?? ResolveSavesDir(settings);
        if (target.Length == 0 || !Directory.Exists(target))
            return SaveOperationResult.Fail("没有找到存档目录");

        string file = destination.Length > 0
            ? destination
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
                $"VI-saves-{UniqueStamp(DateTime.Now)}.zip");

        if (selectedDirectory is not null && slotIds?.Count != 1)
            return SaveOperationResult.Fail("请选择一个具体的存档槽。", "SaveConflict");
        if (IsCnf(settings.Ui.SelectedRepo))
        {
            if (!SavePathComparer.Equals(target, CnfSavesDir) || (slotIds is { Count: > 0 } &&
                (selectedDirectory is null || !ReadCnfChoices(target).Slots.Any(row =>
                    SavePathComparer.Equals(row.Slot.Dir, selectedDirectory) && slotIds.Contains(row.Slot.Id)))))
                return SaveOperationResult.Fail("存档来源已更改。", "SaveInvalid");
            return ZipDirectory(target, file, cnfSlot: selectedDirectory);
        }
        if (slotIds is null || slotIds.Count == 0)
        {
            int totalSlots = ListSlots(target).Count;
            var allResult = ZipDirectory(target, file);
            if (!allResult.Ok)
                return allResult;
            return new SaveOperationResult
            {
                Ok = true,
                File = allResult.File,
                Bytes = allResult.Bytes,
                Imported = totalSlots,
                SavesDir = target,
            };
        }

        string stage = Path.Combine(Path.GetTempPath(), "vi-launcher-saves", $"export-{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        LauncherPaths.EnsureDir(stage);
        try
        {
            var wanted = new HashSet<string>(slotIds, StringComparer.OrdinalIgnoreCase);
            // Bind a card export to its provider/user/slot, even when two players use the same number.
            var exported = new HashSet<string>(SavePathComparer);
            string? selected = selectedDirectory is null ? null : Path.GetFullPath(selectedDirectory);
            var budget = new FolderBudget(default, false);
            foreach (string providerDir in SafeDirectories(target))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string userName = Path.GetFileName(userDir);
                    bool matchedInUser = false;
                    foreach (string slotDir in SafeDirectories(userDir))
                    {
                        string name = Path.GetFileName(slotDir);
                        if (!IsSafeSlotId(name) || !wanted.Contains(name) ||
                            (selected is not null && !SavePathComparer.Equals(selected, Path.GetFullPath(slotDir))))
                            continue;
                        try
                        {
                            if (!exported.Add(name) || LauncherPaths.HasReparsePoint(target, slotDir))
                                return SaveOperationResult.Fail("无法唯一定位选中的存档。", "SaveConflict");
                            ValidateBackupTree(new(slotDir), budget);
                            CopyTree(slotDir, Path.Combine(stage, provider, userName, name));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                          or NotSupportedException or ArgumentException)
                        {
                            return SaveOperationResult.Fail($"导出存档 {name} 失败：{error.Message}");
                        }
                        matchedInUser = true;
                    }
                    // A card exports only the selected slot. Legacy set exports keep
                    // their companion containers for whole-profile restoration.
                    if (matchedInUser && selected is null)
                    {
                        foreach (string siblingDir in SafeDirectories(userDir))
                        {
                            string siblingName = Path.GetFileName(siblingDir);
                            if (SlotPattern.IsMatch(siblingName) || !ContainerPattern.IsMatch(siblingName))
                                continue;
                            try
                            {
                                if (LauncherPaths.HasReparsePoint(target, siblingDir))
                                    return SaveOperationResult.Fail("玩家资料路径无效。", "SaveConflict");
                                ValidateBackupTree(new(siblingDir), budget);
                                CopyTree(siblingDir, Path.Combine(stage, provider, userName, siblingName));
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                              or NotSupportedException or ArgumentException)
                            {
                                return SaveOperationResult.Fail($"导出容器 {siblingName} 失败：{error.Message}");
                            }
                        }
                    }
                }
            }
            if (!exported.SetEquals(wanted))
                return SaveOperationResult.Fail("没有找到选中的存档槽");
            var slotResult = ZipDirectory(stage, file);
            if (!slotResult.Ok)
                return slotResult;
            return new SaveOperationResult
            {
                Ok = true,
                File = slotResult.File,
                Bytes = slotResult.Bytes,
                Imported = exported.Count,
                SavesDir = target,
            };
        }
        catch (InvalidDataException error)
        {
            return SaveOperationResult.Fail(error.Message, "SaveInvalid");
        }
        finally
        {
            LauncherPaths.DeleteTree(stage);
        }
    }

    // A missing override inherits the global selection. An explicit empty override
    // records a deletion, so the next launch cannot restore a slot from another root.
    internal static string ActiveSlotFor(LauncherSettings settings, string repo) =>
        IsCnf(repo) ? string.Empty : SelectedSlot(settings.Saves, repo);

    private static string PendingKey(SaveSettings saves, string repo) =>
        saves.ActiveSlots.ContainsKey(SlotKey(saves, repo)) ? SlotKey(saves, repo) : SlotKey(saves, string.Empty);

    internal static string PendingSlotSourceFor(LauncherSettings settings, string repo)
    {
        if (IsCnf(repo)) return string.Empty;
        string key = PendingKey(settings.Saves, repo);
        return settings.Saves.PendingSlotSources.GetValueOrDefault(key) ?? string.Empty;
    }

    private static bool TryChangeSelection(LauncherSettings settings, Func<bool> persist, Action<SaveSettings> edit)
    {
        var saves = settings.Saves;
        string previous = saves.ActiveSlot;
        var slots = saves.ActiveSlots;
        var sources = saves.PendingSlotSources;
        var intents = saves.PendingSlotActivations;
        saves.ActiveSlots = new(slots, StringComparer.OrdinalIgnoreCase);
        saves.PendingSlotSources = new(sources, StringComparer.OrdinalIgnoreCase);
        saves.PendingSlotActivations = new(intents, StringComparer.OrdinalIgnoreCase);
        edit(saves);
        if (TryPersistActivation(persist)) return true;
        settings.Saves.ActiveSlot = previous;
        settings.Saves.ActiveSlots = slots;
        settings.Saves.PendingSlotSources = sources;
        settings.Saves.PendingSlotActivations = intents;
        return false;
    }

    internal static bool TryMarkActiveSlot(LauncherSettings settings, string repo, string source,
        string slot, Func<bool> persist) => !IsCnf(repo) && !InCnfSaves(source) && TryChangeSelection(settings, persist, saves =>
    {
        // A global pending source is bound to its original slot, even when a
        // different repository is configured before that request is consumed.
        repo = SlotKey(saves, repo);
        if (saves.Profile == 0 && (repo.Length == 0 || !saves.PendingSlotSources.ContainsKey(string.Empty)))
            saves.ActiveSlot = slot;
        if (repo.Length > 0) saves.ActiveSlots[repo] = slot;
        QueueSlotSource(settings, repo, source);
    });

    internal static SaveOperationResult DeleteSelectedSlot(SaveAccess access, LauncherSettings settings, string repo, string currentRoot,
        string source, string slot, Func<bool> persist)
    {
        if (!IsSafeSlotId(slot) || slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !Path.IsPathFullyQualified(source))
            return SaveOperationResult.Fail("没有指定存档", "SaveInvalid");
        using var lease = access.Operations.TryEnter();
        if (lease is null || Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
        try
        {
            using var mutex = new Mutex(false, SaveMutationMutex);
            if (!TryAcquireSaveMutex(mutex)) return FolderBusy();
            try { return DeleteSlotLocked(settings, repo, currentRoot, source, slot, persist); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
        {
            return SaveOperationResult.Fail(error.Message, "SaveDelete");
        }
    }

    private static SaveOperationResult DeleteSlotLocked(LauncherSettings settings, string repo, string currentRoot,
        string source, string slot, Func<bool> persist)
    {
        string root = CanonicalPath(source);
        if (Path.GetDirectoryName(root) is null || !TryFindActivationSlot(root, slot, out string? relative) || relative is null)
            return SaveOperationResult.Fail("无法唯一定位选中的存档。", "SaveConflict");

        var saves = settings.Saves;
        bool SameSlot(string? value) => string.Equals(value, slot, StringComparison.OrdinalIgnoreCase);
        bool SameRoot(string path) => string.Equals(root, CanonicalPath(path), StringComparison.OrdinalIgnoreCase);
        bool Affected(string key) => saves.PendingSlotSources.TryGetValue(key, out string? pending)
            ? SameRoot(pending)
            : key.Equals(SlotKey(saves, repo), StringComparison.OrdinalIgnoreCase) && SameRoot(currentRoot);
        var affected = saves.ActiveSlots.Where(pair => SameSlot(pair.Value) && Affected(pair.Key))
            .Select(pair => pair.Key).ToList();
        bool clearGlobal = saves.Profile == 0 && SameSlot(saves.ActiveSlot) &&
            (saves.PendingSlotSources.ContainsKey(string.Empty) ? Affected(string.Empty)
                : Affected(repo) && SameSlot(ActiveSlotFor(settings, repo)));
        string directory = Path.Combine(root, relative);
        // Fail before touching the selection or any files when a game, sync tool or editor owns a blob.
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (file.IsReadOnly) return SaveOperationResult.Fail("存档文件为只读。", "SaveDelete");
            using var probe = file.Open(FileMode.Open, FileAccess.Read, FileShare.None);
        }

        // History restores whole groups, so a deletion checkpoint must include the other slots too.
        if (!TryLocalSavePath(BackupDirOf(settings), out var backupRoot, allowMissing: true) ||
            SavePathsOverlap(root, backupRoot))
            return SaveOperationResult.Fail("备份位置不可用。", "SaveBackup");
        var initial = SnapshotRestoreTarget(root, default);
        SaveOperationResult? CheckDeleteSource()
        {
            if (Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
            return initial.SequenceEqual(SnapshotRestoreTarget(root, default)) ? null :
                SaveOperationResult.Fail("存档已更改。", "SaveChanged");
        }
        var safety = Backup(settings, root, "before-delete", beforePublish: CheckDeleteSource);
        if (!safety.Ok) return safety.FailureOperation != null ? safety :
            SaveOperationResult.Fail(safety.Error, "SaveBackup");
        if (CheckDeleteSource() is { } changed) return changed;

        // Only the detached copy may be recursively deleted. A failed settings write restores the whole slot.
        string pending = directory + $".rollback-{Guid.NewGuid():N}";
        Directory.Move(directory, pending);
        bool committed = false;
        try
        {
            committed = !(clearGlobal || affected.Count > 0) || TryChangeSelection(settings, persist, updated =>
            {
                foreach (string key in affected)
                {
                    updated.ActiveSlots[key] = string.Empty;
                    updated.PendingSlotSources.Remove(key);
                    updated.PendingSlotActivations.Remove(key);
                }
                if (clearGlobal)
                {
                    updated.ActiveSlot = string.Empty;
                    updated.PendingSlotSources.Remove(string.Empty);
                    updated.PendingSlotActivations.Remove(string.Empty);
                }
            });
        }
        finally
        {
            if (!committed) Directory.Move(pending, directory);
        }
        if (!committed) return SaveOperationResult.Fail("未能保存存档选择。", "SavePersist");

        // A partially cleaned directory must never be mistaken for a recoverable slot.
        string trash = Path.Combine(Path.GetDirectoryName(directory)!, $".vi-deleted-{Guid.NewGuid():N}");
        Directory.Move(pending, trash);
        LauncherPaths.DeleteTree(trash);
        return new SaveOperationResult { Ok = true, SavesDir = root };
    }

    // Even selecting the same slot again constitutes a new user request.
    internal static void QueueSlotSource(LauncherSettings settings, string key, string source)
    {
        settings.Saves.PendingSlotActivations.Remove(key);
        settings.Saves.PendingSlotSources[key] = source;
    }

    internal readonly record struct PendingSelection(int Profile, string Key, string Slot, string? Source, string? Intent);

    internal static PendingSelection PendingSelectionFor(LauncherSettings settings, string repo)
    {
        var saves = settings.Saves;
        string key = PendingKey(saves, repo);
        return new(saves.Profile, key, ActiveSlotFor(settings, repo), saves.PendingSlotSources.GetValueOrDefault(key),
            saves.PendingSlotActivations.GetValueOrDefault(key));
    }

    internal static bool SkipPendingSlot(LauncherSettings settings, string repo, PendingSelection confirmed,
        Func<bool> persist, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (PendingSelectionFor(settings, repo) != confirmed) throw new OperationCanceledException();
        return ClearPendingSlot(settings, repo, persist);
    }

    /// <summary>清除当前仓库（或继承的全局）待同步存档请求，保留磁盘上已有存档不动。</summary>
    internal static bool ClearPendingSlot(LauncherSettings settings, string repo, Func<bool> persist)
    {
        string key = PendingKey(settings.Saves, repo);
        if (!settings.Saves.PendingSlotSources.ContainsKey(key)
            && !settings.Saves.PendingSlotActivations.ContainsKey(key))
            return true;
        return TryChangeSelection(settings, persist, saves =>
        {
            saves.PendingSlotSources.Remove(key);
            saves.PendingSlotActivations.Remove(key);
        });
    }

    private static bool TryPersistActivation(Func<bool> persist)
    {
        try { return persist(); }
        catch (Exception) { return false; }
    }

    // CanonicalPath resolves supported port aliases. Never follow links *inside* the
    // resolved save tree during backup or replacement, including dangling links.
    private static bool TryFindActivationSlot(string root, string slot, out string? relative) =>
        TryFindActivationSlot(root, slot, out relative, out _);

    private static bool TryFindActivationSlot(string root, string slot, out string? relative, out string? failureReason)
    {
        relative = null;
        failureReason = null;
        if (new DirectoryInfo(root).LinkTarget != null)
        {
            failureReason = "root-link";
            return false;
        }
        if (!Directory.Exists(root))
        {
            if (File.Exists(root))
            {
                failureReason = "root-is-file";
                return false;
            }
            return true;
        }
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? dir))
        {
            foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    failureReason = "tree-reparse-point";
                    return false;
                }
                if (item is DirectoryInfo) pending.Push(item.FullName);
            }
        }
        // Unlike ListSlots, count incomplete containers too. A damaged duplicate
        // could otherwise be selected first by the copy or timestamp update.
        foreach (string provider in Directory.EnumerateDirectories(root))
        {
            if (!ProviderPattern.IsMatch(Path.GetFileName(provider))) continue;
            foreach (string user in Directory.EnumerateDirectories(provider))
            {
                string dir = Path.Combine(user, slot);
                if (!Directory.Exists(dir) && !File.Exists(dir)) continue;
                if (relative != null)
                {
                    failureReason = "duplicate-slot";
                    return false;
                }
                if (ReadSlot(dir) is null)
                {
                    failureReason = "incomplete-slot";
                    return false;
                }
                relative = Path.GetRelativePath(root, dir);
            }
        }
        return true;
    }

    private static string ActivationDigest(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', fields))));

    // Windows denies writes/deletes while the read handles are held. Small entries
    // still use content snapshots so other tools can edit them during compression.
    private sealed class ActivationCopy : IDisposable
    {
        private readonly Dictionary<string, FileStream> _files = new(StringComparer.Ordinal);
        private string? _staged;
        private string? _destination;
        private Func<bool>? _unchanged;
        internal bool Unchanged => _unchanged?.Invoke() ?? true;

        internal string Fingerprint(FileInfo file)
        {
            if (!OperatingSystem.IsWindows() || file.Length < 256 * 1024)
            {
                using var input = file.OpenRead();
                return Convert.ToHexString(SHA256.HashData(input));
            }
            if (!_files.ContainsKey(file.FullName))
                _files.Add(file.FullName, file.OpenRead());
            return $"pinned:{file.Length}";
        }

        internal void Stage(string source, string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _destination = destination;
            _staged = destination + ".incoming-" + Guid.NewGuid().ToString("N");
            LauncherPaths.CopyTree(source, _staged);
            token.ThrowIfCancellationRequested();
            TouchSlotFiles(_staged);
            string staged = _staged;
            var files = SnapshotSaveTree(staged, token, this);
            _unchanged = () => files.SequenceEqual(SnapshotSaveTree(staged, token, this));
            var expected = SnapshotSaveTree(source, token).Select(entry => (Path.GetRelativePath(source, entry.Path), entry.Hash));
            var actual = SnapshotSaveTree(staged, token).Select(entry => (Path.GetRelativePath(staged, entry.Path), entry.Hash));
            if (!expected.SequenceEqual(actual)) throw new InvalidDataException("暂存内容与来源不一致");
        }

        internal void Publish(string source, string destination, bool createOnly)
        {
            if (_staged is null)
            {
                ReplaceSaveContainer(source, destination, createOnly, activate: true);
                return;
            }
            if (!SavePathComparer.Equals(destination, _destination)) throw new InvalidDataException("存档目标已更改");
            Release();
            LauncherPaths.ReplaceDirectory(_staged, destination);
            _staged = null;
        }

        private void Release()
        {
            foreach (var stream in _files.Values) stream.Dispose();
            _files.Clear();
        }

        public void Dispose()
        {
            Release();
            if (_staged is not null) LauncherPaths.DeleteTree(_staged);
        }
    }

    // Persist a fresh intent before replacing anything. A matching completion digest
    // allows only the settings commit to be retried, even if the game has since written
    // new progress. A crash without proof of completion requires explicit reselection.
    internal static async Task<SaveOperationResult?> ApplyPendingSlotAsync(LauncherSettings settings, string repo,
        string targetSavesDir, Func<bool> persist, Func<bool>? current = null, CancellationToken token = default, bool createOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (IsCnf(repo) || InCnfSaves(targetSavesDir)) return null;
        var saves = settings.Saves;
        string key = PendingKey(saves, repo);
        string slot = ActiveSlotFor(settings, repo);
        if (!saves.PendingSlotSources.TryGetValue(key, out string? source))
            return null;
        if (!IsSafeSlotId(slot) || string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) ||
            string.IsNullOrWhiteSpace(targetSavesDir) || !Path.IsPathFullyQualified(targetSavesDir) ||
            slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return SaveOperationResult.Fail("待同步的存档路径或槽位无效，请重新选择存档。", "SaveInvalid", "invalid-input");

        SaveOperationResult Conflict(string reason)
        {
            LauncherLog.Write("saves", $"存档同步冲突（{reason}）：slot={slot}");
            return SaveOperationResult.Fail("无法确认存档同步状态，请核对当前游戏进度后重新选择存档。", "SaveConflict", reason);
        }
        static SaveOperationResult PersistFailed() =>
            SaveOperationResult.Fail("未能保存存档同步状态，请检查启动器数据目录后重试。", "SavePersist");

        string operation = "SaveInvalid";
        try
        {
            string from = CanonicalPath(source);
            string to = CanonicalPath(targetSavesDir);
            bool same = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
            // An older build could queue a slot from the original group while a
            // custom profile was active. Never replay such a request on upgrade.
            if (saves.Profile > 0 && !same) return Conflict("cross-profile-source");
            if (Path.GetDirectoryName(from) is null || Path.GetDirectoryName(to) is null)
                return Conflict("volume-root");
            if (!same && (LauncherPaths.IsInside(from, to) || LauncherPaths.IsInside(to, from)))
                return Conflict("overlapping-paths");

            string marker = Path.Combine(LauncherPaths.DataDir, ".vi-slot-" + ActivationDigest(key.ToUpperInvariant()) + ".done");
            string Proof(string id, string relative) => ActivationDigest(id, slot, from, to, relative);
            if (!TryFindActivationSlot(to, slot, out string? targetSlot, out string? targetFailure))
                return Conflict("target-" + (targetFailure ?? "invalid"));
            if (Directory.Exists(marker) || new FileInfo(marker).LinkTarget != null)
                return Conflict("marker-invalid");
            if (saves.PendingSlotActivations.TryGetValue(key, out string? previous))
            {
                var proof = new FileInfo(marker);
                if (!Guid.TryParseExact(previous, "N", out _) || targetSlot is null ||
                    !proof.Exists || proof.Length != 64 || File.ReadAllText(marker) != Proof(previous, targetSlot))
                    return Conflict("interrupted-intent");
            }
            else
            {
                string? sourceSlot = targetSlot;
                if (!same && !TryFindActivationSlot(from, slot, out sourceSlot, out string? sourceFailure))
                    return Conflict("source-" + (sourceFailure ?? "invalid"));
                if (sourceSlot is null)
                    return SaveOperationResult.Fail("在选中的来源目录找不到该存档槽。", "SaveSourceMissing", "source-missing");
                if (!same && createOnly)
                {
                    // An absent exact ID is not sufficient: a damaged save, tombstone or
                    // rollback with the same number still belongs to the runtime player.
                    string destination = Path.Combine(to, sourceSlot);
                    string account = Path.GetDirectoryName(destination)!;
                    if (targetSlot is not null || ContainerNumber(slot) is not int number ||
                        !UniqueFolderProfile(to, Path.GetFileName(Path.GetDirectoryName(account)!), Path.GetFileName(account), token) ||
                        (Directory.Exists(account) && Directory.EnumerateFileSystemEntries(account)
                            .Any(entry => ContainerNumber(Path.GetFileName(entry)) == number)))
                        return Conflict("target-occupied");
                }
                using var copy = new ActivationCopy();
                Func<bool>? unchanged = null;
                if (!same && targetSlot != null)
                {
                    if (!sourceSlot.Equals(targetSlot, StringComparison.OrdinalIgnoreCase))
                        return Conflict("cross-user-slot");
                    operation = "SaveBackup";
                    var expected = PendingSelectionFor(settings, repo);
                    string prior = Path.Combine(to, targetSlot), incoming = Path.Combine(from, sourceSlot);
                    var targetFiles = SnapshotSaveTree(prior, token, copy);
                    var sourceFiles = SnapshotSaveTree(incoming, token, copy);
                    string archive = BackupDirOf(settings);
                    int keep = saves.KeepBackups;
                    var backup = await Task.Run(() =>
                    {
                        var result = BackupTo(to, archive, keep, "before-activate", true, null,
                        () =>
                        {
                            token.ThrowIfCancellationRequested();
                            return null;
                        });
                        if (result.Ok) copy.Stage(incoming, prior, token);
                        return result;
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (current?.Invoke() == false || expected != PendingSelectionFor(settings, repo) ||
                        !ReferenceEquals(settings.Saves, saves) || archive != BackupDirOf(settings) || keep != saves.KeepBackups)
                        throw new OperationCanceledException(token);
                    unchanged = () => TryFindActivationSlot(to, slot, out var destination) && destination == targetSlot &&
                        TryFindActivationSlot(from, slot, out var origin) && origin == sourceSlot &&
                        !Directory.Exists(marker) && new FileInfo(marker).LinkTarget is null &&
                        targetFiles.SequenceEqual(SnapshotSaveTree(prior, token, copy)) &&
                        sourceFiles.SequenceEqual(SnapshotSaveTree(incoming, token, copy)) && copy.Unchanged;
                    if (!unchanged())
                        return Conflict("changed-during-backup");
                    if (!backup.Ok) return SaveOperationResult.Fail(backup.Error, operation);
                }

                string id = Guid.NewGuid().ToString("N");
                saves.PendingSlotActivations[key] = id;
                var intended = PendingSelectionFor(settings, repo);
                if (!TryPersistActivation(persist))
                {
                    if (settings.Saves.PendingSlotActivations.GetValueOrDefault(key) == id)
                        settings.Saves.PendingSlotActivations.Remove(key);
                    return PersistFailed();
                }
                token.ThrowIfCancellationRequested();
                if (current?.Invoke() == false || PendingSelectionFor(settings, repo) != intended)
                    throw new OperationCanceledException(token);
                operation = "SaveCopy";
                if (unchanged?.Invoke() == false)
                    return SaveOperationResult.Fail("同步期间存档已改变，请重新选择存档。", operation);
                var result = ApplySlot(from, to, slot, createOnly || targetSlot is null, copy);
                if (!result.Ok) return SaveOperationResult.Fail(result.Error, operation);
                operation = "SavePersist";
                LauncherPaths.WriteAllTextAtomic(marker, Proof(id, sourceSlot));
            }

            // Normalize() can replace dictionaries during either persistence call.
            string activation = settings.Saves.PendingSlotActivations[key];
            settings.Saves.PendingSlotSources.Remove(key);
            settings.Saves.PendingSlotActivations.Remove(key);
            var cleared = PendingSelectionFor(settings, repo);
            if (!TryPersistActivation(persist))
            {
                if (PendingSelectionFor(settings, repo) == cleared &&
                    !settings.Saves.PendingSlotSources.ContainsKey(key) && !settings.Saves.PendingSlotActivations.ContainsKey(key))
                {
                    settings.Saves.PendingSlotSources[key] = source;
                    settings.Saves.PendingSlotActivations[key] = activation;
                }
                return PersistFailed();
            }
            if (PendingSelectionFor(settings, repo) != cleared) throw new OperationCanceledException(token);
            try { File.Delete(marker); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return new SaveOperationResult { Ok = true, SavesDir = to };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                        or NotSupportedException or ArgumentException)
        {
            return SaveOperationResult.Fail("存档同步失败，请检查存档目录并重新选择存档。", operation);
        }
    }

    // Older settings only recorded a slot ID. A skipped request is still a request
    // for this launch. On subsequent launches, even an unreadable slot owns its path.
    internal static bool TryMigrateLegacySlot(LauncherSettings settings, string repo, string targetSavesDir,
        SaveOperationResult? pending)
    {
        if (pending is not null) return false;
        string slot = ActiveSlotFor(settings, repo);
        if (!IsSafeSlotId(slot) || slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !Path.IsPathFullyQualified(targetSavesDir)) return false;

        IEnumerable<string> Sources()
        {
            yield return ResolveSavesDirFor(settings, repo);
            foreach (var root in DiscoverRoots(settings)) yield return root.SavesDir;
        }

        try
        {
            string target = CanonicalPath(targetSavesDir);
            if (Path.GetDirectoryName(target) is null ||
                !TryFindActivationSlot(target, slot, out var existing) || existing is not null) return false;
            foreach (string candidate in Sources())
            {
                if (!Path.IsPathFullyQualified(candidate)) continue;
                string source = CanonicalPath(candidate);
                if (Path.GetDirectoryName(source) is null || SavePathsOverlap(source, target)) continue;
                if (!TryFindActivationSlot(source, slot, out var relative)) return false;
                if (relative is null) continue;
                string destination = Path.Combine(target, relative);
                if (HasPendingSlotRollback(destination) || File.Exists(destination + ".gone")) return false;
                return EnsureSlotInSavesDir(source, target, slot, createOnly: true).Ok;
            }
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
        {
            LauncherLog.Write("saves", $"已跳过旧存档迁移：{error.Message}");
        }
        return false;
    }

    // Slot order depends on the newest version's payload, not on optional metadata.
    // For a cross-root activation do this on the staged copy, before replacing good progress.
    private static void TouchSlotFiles(string slotDir)
    {
        var version = HighestVersion(slotDir) ?? throw new InvalidDataException("该存档没有可用的版本目录");
        string payload = Path.Combine(version.Dir, "0");
        if (new FileInfo(payload).Length == 0) throw new InvalidDataException("在选中的来源目录找不到该存档槽。");
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(payload, now);
        foreach (string file in Directory.EnumerateFiles(version.Dir))
        {
            if (SavePathComparer.Equals(file, payload)) continue;
            try { File.SetLastWriteTimeUtc(file, now); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Make a slot the one the game offers first.
    /// The load menu sorts by the timestamp the ports write from the file mtime,
    /// so touching the newest version's files is what their own button does.
    /// </summary>
    internal static SaveOperationResult TouchSlot(string savesDir, string slotId)
    {
        if (savesDir.Length == 0 || !IsSafeSlotId(slotId))
            return SaveOperationResult.Fail("没有指定存档");

        foreach (string providerDir in SafeDirectories(savesDir))
        {
            if (!ProviderPattern.IsMatch(Path.GetFileName(providerDir)))
                continue;
            foreach (string userDir in SafeDirectories(providerDir))
            {
                string slotDir = Path.Combine(userDir, slotId);
                if (!Directory.Exists(slotDir))
                    continue;
                try { TouchSlotFiles(slotDir); }
                catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
                {
                    return SaveOperationResult.Fail("存档同步失败，请检查存档目录并重新选择存档。");
                }
                return new SaveOperationResult { Ok = true, SavesDir = savesDir };
            }
        }
        return SaveOperationResult.Fail("没有找到这个存档槽");
    }

    /// <summary>
    /// 把选中的存档槽（以及同用户下缺失的 Player / SettingsProfileSettings 语言配置目录）
    /// 同步到游戏实际运行使用的 <paramref name="targetSavesDir"/> 并刷新时间戳，保证进游戏直接识别并优先载入。
    /// </summary>
    internal static SaveOperationResult EnsureSlotInSavesDir(string sourceSavesDir, string targetSavesDir, string slotId,
        bool createOnly = false)
    {
        using var copy = new ActivationCopy();
        return ApplySlot(sourceSavesDir, targetSavesDir, slotId, createOnly, copy);
    }

    private static SaveOperationResult ApplySlot(string sourceSavesDir, string targetSavesDir, string slotId,
        bool createOnly, ActivationCopy copy)
    {
        if (string.IsNullOrWhiteSpace(targetSavesDir) || InCnfSaves(targetSavesDir) || !IsSafeSlotId(slotId))
            return SaveOperationResult.Fail("没有指定存档");

        string canonicalSource = CanonicalPath(sourceSavesDir);
        string canonicalTarget = CanonicalPath(targetSavesDir);
        if (canonicalSource.Length > 0 && !string.Equals(canonicalSource, canonicalTarget, StringComparison.OrdinalIgnoreCase))
        {
            foreach (string providerDir in SafeDirectories(canonicalSource))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string sourceSlot = Path.Combine(userDir, slotId);
                    if (HighestVersion(sourceSlot) is null)
                        continue;

                    string targetUser = Path.Combine(canonicalTarget, provider, Path.GetFileName(userDir));
                    string targetSlot = Path.Combine(targetUser, slotId);
                    try
                    {
                        copy.Publish(sourceSlot, targetSlot, createOnly);
                    }
                    catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
                    {
                        // 复制没成功就绝不能替换：宁可这一槽没同步，也不能让旧档消失。
                        return SaveOperationResult.Fail($"复制存档槽 {slotId} 失败，未做替换：{error.Message}");
                    }

                    // 同步缺失的玩家与首启设置容器，避免游戏回到选择语言/初始设定界面。
                    foreach (string siblingDir in SafeDirectories(userDir))
                    {
                        string name = Path.GetFileName(siblingDir);
                        if (SlotPattern.IsMatch(name) || !ContainerPattern.IsMatch(name) || HighestVersion(siblingDir) is null)
                            continue;
                        string targetSibling = Path.Combine(targetUser, name);
                        if (!Directory.Exists(targetSibling))
                        {
                            try
                            {
                                ReplaceSaveContainer(siblingDir, targetSibling, createOnly: true);
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                              or NotSupportedException or ArgumentException)
                            {
                                LauncherLog.Write("saves", $"同步容器 {name} 失败（已跳过）：{error.Message}");
                            }
                        }
                    }
                    return new SaveOperationResult { Ok = true, SavesDir = canonicalTarget };
                }
            }
            return SaveOperationResult.Fail("在选中的来源目录找不到该存档槽。");
        }

        return TouchSlot(targetSavesDir, slotId);
    }

    /// <summary>
    /// 把 <paramref name="source"/> 整个复制成 <paramref name="destination"/>。
    /// 复制失败时抛出（不吞异常），并清掉半份副本 —— 旧存档在这之后才可能被替换。
    /// </summary>
    private static void ReplaceSaveContainer(string source, string destination, bool createOnly = false,
        bool activate = false)
    {
        string staged = destination + ".incoming-" + Guid.NewGuid().ToString("N");
        try
        {
            LauncherPaths.CopyTree(source, staged);
            if (activate) TouchSlotFiles(staged);
        }
        catch
        {
            LauncherPaths.DeleteTree(staged);
            throw;
        }

        try
        {
            // A competing writer may have created the slot after our probe.
            if (createOnly) Directory.Move(staged, destination);
            else LauncherPaths.ReplaceDirectory(staged, destination);
        }
        finally
        {
            LauncherPaths.DeleteTree(staged);
        }
    }

    // All save ZIP entry points validate the staged bytes before preview or replacement.
    // Keep the ZIP open for reading across extraction and verification so the two passes
    // see the same file. Other archive formats retain the external extractor's behavior.
    internal static async Task ExtractSaveArchiveAsync(string archive, string work, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var source = archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? File.OpenRead(archive) : null;
        await LauncherArchive.ExtractAsync(archive, work, null, cancellation).ConfigureAwait(false);
        if (source is not null)
            await VerifySaveZipAsync(source, work, cancellation).ConfigureAwait(false);
    }

    // ZipArchive on .NET 8 does not verify payload checksums. Listing backups stays metadata-only.
    private static async Task VerifySaveZipAsync(Stream source, string work, CancellationToken cancellation)
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? 0xEDB88320u : 0u);
            table[i] = value;
        }
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        byte[] buffer = new byte[65536];
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            string relative = entry.FullName.Replace('\\', '/');
            if (relative.EndsWith('/')) continue;
            string file = Path.GetFullPath(Path.Combine(work, relative));
            if (!LauncherPaths.IsInside(work, file))
                throw new InvalidDataException("备份中包含无效路径。");
            uint crc = uint.MaxValue;
            using (var input = File.OpenRead(file))
            {
                if (input.Length != entry.Length) throw new InvalidDataException("备份内容不完整。");
                int count;
                while ((count = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
                    for (int i = 0; i < count; i++)
                        crc = table[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
            }
            if (~crc != entry.Crc32) throw new InvalidDataException("备份内容损坏，未改动当前存档。");
            // Slot selection and ordering use the payload's write time. Restore it only
            // for saves, after validation, including ZIPs extracted by external tools.
            File.SetLastWriteTimeUtc(file, entry.LastWriteTime.UtcDateTime);
        }
    }

    // A restore replaces the entire tree, including profiles and incomplete slots that
    // ListSlots cannot see. Count the root itself to distinguish missing and empty.
    private static List<(string Path, long Modified, string? Hash)> SnapshotRestoreTarget(string target,
        CancellationToken cancellation)
    {
        if (!TryLocalSavePath(target, out var root, allowMissing: true) || InsideSaveContainer(root))
            throw new InvalidDataException("存档目录不可用。");
        return SnapshotSaveTree(root, cancellation);
    }

    private static List<(string Path, long Modified, string? Hash)> SnapshotSaveTree(string root, CancellationToken cancellation, ActivationCopy? copy = null)
    {
        var entries = new List<(string, long, string?)>();
        var budget = new FolderBudget(cancellation, discovery: false);
        void Visit(DirectoryInfo dir, int depth)
        {
            if (depth > 20) throw new InvalidDataException("目标目录层级异常，无法安全备份。");
            entries.Add((dir.FullName, dir.LastWriteTimeUtc.Ticks, null));
            foreach (var item in budget.Read(dir).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!SafeSaveEntry(item) || IsTemporaryContainer(item.Name))
                    throw new InvalidDataException("目标含链接或未完成的替换，请先检查并保全存档。");
                if (item is DirectoryInfo child) Visit(child, depth + 1);
                else
                {
                    var file = (FileInfo)item;
                    budget.CountBytes(file.Length);
                    if (copy is not null)
                        entries.Add((file.FullName, file.LastWriteTimeUtc.Ticks, copy.Fingerprint(file)));
                    else
                    {
                        using var input = file.OpenRead();
                        entries.Add((file.FullName, file.LastWriteTimeUtc.Ticks, Convert.ToHexString(SHA256.HashData(input))));
                    }
                }
            }
        }
        if (Directory.Exists(root)) Visit(new DirectoryInfo(root), 0);
        return entries;
    }

    // Capture before confirmation, not just before extraction. A newly selected
    // source must never be silently consumed by an older restore dialog.
    internal static Func<bool> WatchSelection(LauncherSettings settings)
    {
        var saves = settings.Saves;
        int profile = saves.Profile;
        string active = saves.ActiveSlot;
        var slots = saves.ActiveSlots.ToArray();
        var sources = saves.PendingSlotSources.ToArray();
        var intents = saves.PendingSlotActivations.ToArray();
        static bool Unchanged(Dictionary<string, string> current, KeyValuePair<string, string>[] expected) =>
            current.Count == expected.Length && expected.All(p => current.TryGetValue(p.Key, out var value) && value == p.Value);
        return () => settings.Saves.Profile == profile && settings.Saves.ActiveSlot == active &&
            Unchanged(settings.Saves.ActiveSlots, slots) && Unchanged(settings.Saves.PendingSlotSources, sources) &&
            Unchanged(settings.Saves.PendingSlotActivations, intents);
    }

    private static bool RetireRestoredSelections(LauncherSettings settings, string repo, Func<bool>? persist)
    {
        var saves = settings.Saves;
        string prefix = SlotKey(saves, string.Empty);
        bool AffectsTarget(string key)
        {
            if (saves.Profile > 0) return key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (key.StartsWith("profile:", StringComparison.OrdinalIgnoreCase)) return false;
            // Only retire selections sharing the restored title root or an explicit directory.
            return key.Length == 0 || repo.Length == 0 || saves.Dir.Length > 0 ||
                SavePathComparer.Equals(ManagedTitleRoot(key), ManagedTitleRoot(repo));
        }
        var keys = saves.ActiveSlots.Keys.Concat(saves.PendingSlotSources.Keys)
            .Concat(saves.PendingSlotActivations.Keys).Where(AffectsTarget).Distinct(SavePathComparer).ToArray();
        if (keys.Length == 0 && (saves.Profile > 0 || saves.ActiveSlot.Length == 0)) return true;
        if (persist is null) return false;
        return TryChangeSelection(settings, persist, updated =>
        {
            if (updated.Profile == 0) updated.ActiveSlot = string.Empty;
            foreach (string key in keys)
            {
                updated.ActiveSlots.Remove(key);
                updated.PendingSlotSources.Remove(key);
                updated.PendingSlotActivations.Remove(key);
            }
        });
    }

    /// <summary>Restore a backup zip over the current saves, backing the current ones up first.</summary>
    internal static async Task<SaveOperationResult> RestoreBackupAsync(SaveAccess access, LauncherSettings settings, string archive,
        string? savesDir, Action<string>? onProgress, CancellationToken cancellation, Func<bool>? stillCurrent = null,
        Func<bool>? persistSelection = null, BackupInfo? confirmed = null)
    {
        if (IsCnf(settings.Ui.SelectedRepo))
        {
            try
            {
                return await RunFolderMutationAsync(access, () => RestoreCnf(settings, archive, savesDir, onProgress,
                    cancellation, stillCurrent, confirmed), cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return SaveOperationResult.Fail("已取消还原存档。"); }
        }
        using var lease = access.Operations.TryEnter();
        if (lease is null || Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
        if (!archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(archive))
            return SaveOperationResult.Fail("请选择有效的 ZIP 备份文件。");

        string configured = settings.Saves.Dir;
        string repo = settings.Ui.SelectedRepo;
        var sameSelection = WatchSelection(settings);
        string backupDir = BackupDirOf(settings);
        if (!TryLocalSavePath(savesDir ?? ResolveSavesDir(settings), out string target, allowMissing: true) ||
            IsCnf(repo) || InCnfSaves(target) || InsideSaveContainer(target) || LauncherPaths.IsInside(target, archive))
            return SaveOperationResult.Fail("存档目录不可用，或备份文件位于待替换的存档目录内。", "SaveInvalid");

        var info = InspectBackup(archive);
        if (info.Status == "multiple_roots")
            return SaveOperationResult.Fail("备份包含多个存档目录，请使用导入存档。", "SaveMultipleRoots");
        if (confirmed is not null && confirmed != info)
            return SaveOperationResult.Fail("备份已变化，请重新确认。", "SaveChanged");
        if (info.Status != "ok")
            return SaveOperationResult.Fail(info.SuspiciouslyEmpty
                ? "这份备份没有游戏进度，无法还原。" : "备份文件损坏或无法读取。");

        string workRoot = Path.Combine(Path.GetDirectoryName(target)!, ".vi-launcher-saves");
        string work = Path.Combine(workRoot, $"restore-{Guid.NewGuid():N}");
        try
        {
            var initial = await Task.Run(() => SnapshotRestoreTarget(target, cancellation), cancellation)
                .ConfigureAwait(false);
            bool needsBackup = initial.Count > 1;
            if (needsBackup && (ListSlots(target).Count == 0 ||
                !TryLocalSavePath(backupDir, out var backupRoot, allowMissing: true) || SavePathsOverlap(target, backupRoot)))
                return SaveOperationResult.Fail("无法为非空存档目录建立安全备份，已中止还原。请先检查并保全原文件。", "SaveBackup");

            onProgress?.Invoke("正在解压备份…");
            await ExtractSaveArchiveAsync(archive, work, cancellation).ConfigureAwait(false);

            string source = LocateSavesIn(work);
            if (source.Length == 0)
                return SaveOperationResult.Fail("备份里没有找到存档结构");

            var slots = ListSlots(source);
            if (slots.Count == 0)
                return SaveOperationResult.Fail("备份里没有可识别的存档槽");
            if (slots.Count != info.SlotCount || InspectBackup(archive) != info)
                return SaveOperationResult.Fail("备份内容与预览不符，请重新确认。", "SaveChanged");

            SaveOperationResult? CheckTarget()
            {
                cancellation.ThrowIfCancellationRequested();
                if (!initial.SequenceEqual(SnapshotRestoreTarget(target, cancellation)) ||
                    !sameSelection() || settings.Saves.Dir != configured || settings.Ui.SelectedRepo != repo ||
                    BackupDirOf(settings) != backupDir || stillCurrent?.Invoke() == false ||
                    (savesDir is null && !SavePathComparer.Equals(target, ResolveSavesDir(settings))))
                    return SaveOperationResult.Fail("目录或存档已变化，请重新确认。", "SaveChanged");
                return Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running ? FolderBusy() : null;
            }

            // The shared mutex is thread-affine. No awaits between acquisition and release.
            using var mutex = new Mutex(false, SaveMutationMutex);
            if (!TryAcquireSaveMutex(mutex)) return FolderBusy();
            try
            {
                if (needsBackup) onProgress?.Invoke("正在备份当前存档…");
                if (CheckTarget() is { } failure) return failure;
                if (needsBackup)
                {
                    // Recheck after compression, before publishing the backup or pruning history.
                    var safety = Backup(settings, target, "before-restore", automatic: true, preserveArchive: archive,
                        beforePublish: CheckTarget);
                    if (!safety.Ok)
                        return safety.FailureOperation is not null ? safety :
                            SaveOperationResult.Fail($"恢复前自动备份失败，已中止（当前存档未改动）：{safety.Error}", "SaveBackup");
                    // Publishing and pruning backups can take time even with the launcher lock held.
                    if (CheckTarget() is { } changed) return changed;
                }
                cancellation.ThrowIfCancellationRequested();
                // Persist invalidation before replacing progress. If the process dies
                // between these commits, a stale launch cannot overwrite a restored slot.
                if (!RetireRestoredSelections(settings, repo, persistSelection))
                    return SaveOperationResult.Fail("未能取消旧存档选择，已停止还原。", "SavePersist");
                if (initial.Count == 0) Directory.Move(source, target);
                else LauncherPaths.ReplaceDirectory(source, target);
                return new SaveOperationResult
                {
                    Ok = true,
                    Imported = slots.Count,
                    SavesDir = target,
                    Slots = ListSlots(target),
                };
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (OperationCanceledException)
        {
            return SaveOperationResult.Fail("已取消还原存档。");
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException or InvalidOperationException)
        {
            return SaveOperationResult.Fail($"还原存档失败：{error.Message}");
        }
        finally
        {
            LauncherPaths.DeleteTree(work);
        }
    }

    /// <summary>复制整棵目录；失败直接抛给调用方（导出/导入都要能报出"哪一槽没拷成"）。</summary>
    private static void CopyTree(string source, string destination) =>
        LauncherPaths.CopyTree(source, destination);
}
