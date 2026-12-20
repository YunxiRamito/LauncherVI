using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    // This Mod replaces the runner's SDL, unlike a normal proxy that can occupy an empty slot.
    private const string TriggerId = "community.larp-xbox-trigger";
    private const string TriggerPackage = "42c7162f31f56bd760d7c1eeda2a30f2da5331f086f3deffc5a828d84dc615c1";
    private const string TriggerDll = "3ef43aa569faf9397d5b0b3f3b7f71ea27bbbc5d1bea550bef45ac3be3a7f49a";
    private const string Sdl = "SDL3.dll";
    private const string SdlBackup = "SDL3.dll.launchervi-original";
    private const string TriggerDisabled = Sdl + DisabledSuffix;
    private static readonly object TriggerGate = new();

    internal static bool IsXboxTrigger(string id) => string.Equals(id, TriggerId, StringComparison.OrdinalIgnoreCase);

    private static bool OriginalSdl(string repo, string? hash) => hash switch
    {
        "66844f10251cc1c10619ed5d8e4e3224f564900ee6d69ba87d63de782addae40" =>
            repo.ToLowerInvariant() is "skuza-oss/vodka" or "iceboerg00/larp-amd" or "recklessfish/cnf-larp" or "gamingwithhomie/larp",
        "6cffcf8abea2d0368ac7685e1e9bdf02a4f8d02bc33f623801f5898de70c9aa1" =>
            repo.Equals("gamingwithhomie/larp", StringComparison.OrdinalIgnoreCase),
        "2632e21625861a0dc106f2b1abb649e610d8be88534ba74c76a763abe5aefaa3" =>
            repo.Equals("larpcity/larpcity-neo", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    internal static bool SupportsXboxTrigger(ModTargetBuild target)
    {
        string exe = target.FileName.ToLowerInvariant();
        bool match = target.Repo.ToLowerInvariant() switch
        {
            "skuza-oss/vodka" => exe == "vodka.exe",
            "gamingwithhomie/larp" or "recklessfish/cnf-larp" or "larpcity/larpcity-neo" => exe == "larp.exe",
            "iceboerg00/larp-amd" => exe is "larp.exe" or "larp-amd.exe",
            _ => false,
        };
        return match && LauncherPaths.TryResolveFileInside(target.Directory, exe, out _);
    }

    private static bool IsTriggerSlot(string rel) =>
        rel.Equals(Sdl, StringComparison.OrdinalIgnoreCase) || rel.Equals(TriggerDisabled, StringComparison.OrdinalIgnoreCase) ||
        rel.Equals(SdlBackup, StringComparison.OrdinalIgnoreCase);

    private static bool ClaimsTriggerSlot(WorkshopInstalledRecord record, string root) =>
        record.Kind == "mod" && LauncherWorkshopRegistry.SameNormalizedPath(record.InstalledPath, root) &&
        (IsXboxTrigger(record.Id) || record.Files.Any(IsTriggerSlot) || record.DisabledFiles.Any(IsTriggerSlot));

    internal static bool CanInstallXboxTrigger(ModTargetBuild target, IReadOnlyList<WorkshopInstalledRecord>? records = null)
    {
        try
        {
            return SupportsXboxTrigger(target) && records?.Any(r => ClaimsTriggerSlot(r, target.Directory)) != true &&
                OriginalSdl(target.Repo, TriggerHash(target.Directory, Sdl)) &&
                TriggerHash(target.Directory, SdlBackup) == null && TriggerHash(target.Directory, TriggerDisabled) == null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static string? TriggerHash(string root, string file)
    {
        string path = Path.Combine(root, file);
        if (new FileInfo(path).LinkTarget is not null || Directory.Exists(path)) return "conflict";
        if (!File.Exists(path)) return null;
        return LauncherPaths.TryResolveFileInside(root, file, out string resolved) &&
            new FileInfo(resolved).Length is > 0 and <= 3_000_000 ? ComputeFileSha256(resolved) : "conflict";
    }

    private static bool ValidTriggerRecord(WorkshopInstalledRecord record)
    {
        string root = record.InstalledPath;
        string? original = record.FileHashes.GetValueOrDefault(SdlBackup);
        return record.Kind == "mod" && record.SourceType == "workshop" && IsXboxTrigger(record.Id) &&
            record.Version == "1.0.1" && record.Sha256 == TriggerPackage &&
            record.InstallLayout == LauncherWorkshopCatalogParser.LayoutProxyRoot &&
            record.ProxyFiles is [Sdl] && record.Files is [Sdl] && record.FileHashes.GetValueOrDefault(Sdl) == TriggerDll &&
            OriginalSdl(record.TargetRepo, original) && !LauncherPaths.HasReparsePoint(root, root) &&
            (record.Enabled
                ? record.DisabledFiles.Count == 0 && TriggerHash(root, Sdl) == TriggerDll &&
                    TriggerHash(root, SdlBackup) == original && TriggerHash(root, TriggerDisabled) == null
                : record.DisabledFiles is [TriggerDisabled] && TriggerHash(root, TriggerDisabled) == TriggerDll &&
                    TriggerHash(root, Sdl) == original && TriggerHash(root, SdlBackup) == null);
    }

    private static WorkshopOperationResult TriggerConflict(string language) => new(false, Loc(language,
        "请使用支持的仓库和原版 SDL3.dll。若文件或备份已更改，请先核对安装目录。",
        "請使用支援的儲存庫和原版 SDL3.dll。若檔案或備份已變更，請先核對安裝目錄。",
        "Use a supported build with its original SDL3.dll. Check the installation folder for changed files or backups.",
        "対応ビルドと元の SDL3.dll が必要です。ファイルやバックアップの変更を確認してください。"), ProxyConflict: true);

    private static WorkshopOperationResult InstallXboxTrigger(ModTargetBuild target, string payload, string name,
        LauncherWorkshopRegistry registry, string language, bool enabled = true)
    {
        lock (TriggerGate)
        {
            if (!SupportsXboxTrigger(target) || ComputeFileSha256(payload) != TriggerDll)
                return TriggerConflict(language);
            string root = Path.GetFullPath(target.Directory);
            var records = registry.Load();
            var current = records.FirstOrDefault(r => LauncherWorkshopRegistry.MatchesModTarget(r, "mod", TriggerId, target.Repo, root));
            if (records.Any(r => r != current && ClaimsTriggerSlot(r, root))) return TriggerConflict(language);
            if (current is not null)
            {
                // A verified, already installed v1.0.1 needs no second backup or rewrite.
                if (!LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, root) || !ValidTriggerRecord(current))
                    return TriggerConflict(language);
                return new(true, name, root, current);
            }
            string? original = TriggerHash(root, Sdl);
            if (!OriginalSdl(target.Repo, original) || TriggerHash(root, SdlBackup) != null || TriggerHash(root, TriggerDisabled) != null)
                return TriggerConflict(language);
            var record = new WorkshopInstalledRecord
            {
                Id = TriggerId, Kind = "mod", DisplayName = name, Version = "1.0.1", Sha256 = TriggerPackage,
                TargetRepo = target.Repo, TargetVersion = target.Version, TargetBuildId = target.BuildId,
                InstalledPath = root, Files = [Sdl], ProxyFiles = [Sdl], Enabled = enabled,
                InstallLayout = LauncherWorkshopCatalogParser.LayoutProxyRoot,
                FileHashes = new(StringComparer.OrdinalIgnoreCase) { [Sdl] = TriggerDll, [SdlBackup] = original! },
                DisabledFiles = enabled ? [] : [TriggerDisabled], InstalledAt = DateTimeOffset.UtcNow.ToString("O")
            };
            return CommitXboxTrigger(registry, record, payload, enabled, language);
        }
    }

    private static WorkshopOperationResult ChangeXboxTrigger(WorkshopInstalledRecord record, bool? enable,
        LauncherWorkshopRegistry registry, string language)
    {
        lock (TriggerGate)
        {
            var current = registry.FindForTarget("mod", TriggerId, record.TargetRepo, record.InstalledPath);
            if (current is null || !LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, record.InstalledPath) ||
                !ValidTriggerRecord(current)) return TriggerConflict(language);
            if (enable == current.Enabled) return new(true, current.EffectiveDisplayName, current.InstalledPath, current);
            var result = CommitXboxTrigger(registry, current, null, enable, language);
            if (result.Ok && enable.HasValue)
            {
                record.Enabled = current.Enabled;
                record.DisabledFiles = current.DisabledFiles;
            }
            return result;
        }
    }

    // Replace the active DLL and create its backup in a single operation, without an empty DLL slot.
    private static WorkshopOperationResult CommitXboxTrigger(LauncherWorkshopRegistry registry,
        WorkshopInstalledRecord record, string? payload, bool? enable, string language)
    {
        string root = record.InstalledPath;
        string pending = $".launchervi-trigger-{Guid.NewGuid():N}.tmp";
        string temp = Path.Combine(root, pending);
        string active = Path.Combine(root, Sdl);
        string original = Path.Combine(root, SdlBackup);
        string disabled = Path.Combine(root, TriggerDisabled);
        bool committed = false;
        Action? rollback = null;
        try
        {
            if (payload != null)
            {
                File.Copy(payload, temp);
                if (ComputeFileSha256(temp) != TriggerDll) return TriggerConflict(language);
            }
            if (enable == true)
            {
                string incoming = payload != null ? temp : disabled;
                File.Replace(incoming, active, original);
                rollback = () => File.Replace(original, active, incoming);
            }
            else if (payload != null)
            {
                File.Move(temp, disabled);
                rollback = () => File.Move(disabled, temp);
            }
            else if (record.Enabled)
            {
                string outgoing = enable.HasValue ? disabled : temp;
                File.Replace(original, active, outgoing);
                rollback = () => File.Replace(outgoing, active, original);
            }
            else
            {
                File.Move(disabled, temp);
                rollback = () => File.Move(temp, disabled);
            }
            if (enable.HasValue)
            {
                record.Enabled = enable.Value;
                record.DisabledFiles = record.Enabled ? [] : [TriggerDisabled];
                if (!ValidTriggerRecord(record)) return TriggerConflict(language);
                registry.Upsert(record);
            }
            else if (TriggerHash(root, Sdl) != record.FileHashes[SdlBackup] || TriggerHash(root, pending) != TriggerDll ||
                     !registry.RemoveRecord(record))
                return TriggerConflict(language);
            committed = true;
            string message = enable == true
                ? Loc(language, "已启用 Xbox 扳机振动。", "已啟用 Xbox 扳機震動。",
                    "Xbox trigger vibration enabled.", "Xbox トリガー振動を有効にしました。")
                : Loc(language, "已恢复原版 SDL3.dll。", "已還原原版 SDL3.dll。",
                    "Restored the original SDL3.dll.", "元の SDL3.dll を復元しました。");
            return new(true, message, root, record);
        }
        finally
        {
            if (!committed) rollback?.Invoke();
            if (payload != null || committed)
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { LauncherLog.Write("workshop", "Retained Xbox trigger staging file after cleanup failure."); }
            }
        }
    }
}
