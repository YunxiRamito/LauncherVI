using System.IO;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal static partial class LauncherSaves
{
    // Read-only availability for the slot picker. Missing progress rows alone
    // are never evidence of free space: damaged saves do not produce rows.
    internal static bool[] OccupiedManualSlots(string root)
    {
        var occupied = new bool[ManualSlotCount];
        try
        {
            if (TryLocalSavePath(root, out var full, allowMissing: true) && !InsideSaveContainer(full) &&
                Directory.Exists(Path.GetPathRoot(full)) && ProbeSlotNumbers(full, occupied, null, null, default))
                return occupied;
        }
        catch (Exception ex) when (SaveIoError(ex) || ex is InvalidDataException)
        {
            // Never offer an empty slot on an unreadable or incomplete scan.
        }
        Array.Fill(occupied, true);
        return occupied;
    }

    private static bool ProbeSlotNumbers(string root, bool[] occupied, SaveSlot? source, string? ownStage,
        CancellationToken ct)
    {
        var budget = new FolderBudget(ct);
        List<FileSystemInfo> entries;
        try { entries = budget.Read(new DirectoryInfo(root)); }
        catch (DirectoryNotFoundException) { return source is null; }

        bool foundProvider = false, foundUser = false, foundSource = false;
        foreach (var entry in entries)
        {
            if (!SafeSaveEntry(entry)) return false;
            if (SavePathComparer.Equals(entry.FullName, ownStage)) continue;
            if (entry is DirectoryInfo stage && IsEmptyImportStage(stage)) continue;
            if (entry is not DirectoryInfo provider)
            {
                if (ProviderPattern.IsMatch(entry.Name) || IsTemporaryContainer(entry.Name) ||
                    ContainerNumber(entry.Name) is not null) return false;
                continue;
            }
            if (!ProviderPattern.IsMatch(entry.Name) || foundProvider) return false;
            foundProvider = true;
            foreach (var account in budget.Read(provider))
            {
                if (!SafeSaveEntry(account)) return false;
                if (account is not DirectoryInfo user) continue;
                if (foundUser || ContainerPattern.IsMatch(user.Name) || IsTemporaryContainer(user.Name)) return false;
                foundUser = true;
                foreach (var item in budget.Read(user))
                {
                    if (ContainerNumber(item.Name) is not int number) continue;
                    if (number < ManualSlotCount) occupied[number] = true;
                    if (source?.SlotNumber != number) continue;
                    if (foundSource || item is not DirectoryInfo || !SafeSaveEntry(item) ||
                        !SavePathComparer.Equals(item.FullName, source.Dir)) return false;
                    foundSource = true;
                }
            }
        }
        return source is null || foundSource;
    }

    // Same-root copies may only *create* a manual slot. Do not weaken the
    // overlapping-root guard on imports or use a replace operation here.
    internal static Task<SaveOperationResult> CopyToEmptySlotAsync(LauncherSettings settings, string root,
        SaveSlot source, int targetSlot, CancellationToken ct = default) =>
        RunFolderMutationAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
            if (targetSlot is < 0 or >= ManualSlotCount || source.SlotNumber == targetSlot ||
                !TrySaveTarget(root, settings, out var full, out var existing) ||
                !SavePathComparer.Equals(CheckedSlotPath(source), Path.Combine(full, source.Provider, source.User, source.Id)))
                return SaveOperationResult.Fail("请选择当前存档中的其他手动空槽。", "SaveInvalid");

            bool Available(string? ownStage)
            {
                var occupied = new bool[ManualSlotCount];
                return TryLocalSavePath(full, out _) && ProbeSlotNumbers(full, occupied, source, ownStage, ct) &&
                    !occupied[targetSlot];
            }

            var mapping = MapSaveFolderSlot(full, source, targetSlot, existing, ct);
            if (mapping.Blocked || mapping.Existing is not null || !Available(null))
                return SaveOperationResult.Fail("存档来源不明确或目标槽位不可用。", "SaveConflict");
            string destination = Path.Combine(full, mapping.RelativePath);
            string stage = Path.Combine(full, $"{StagePrefix}{Guid.NewGuid():N}");
            try
            {
                var copied = CopyOrHashSlot(source, stage, new FolderBudget(ct, false), ct);
                RemapStagedSlot(stage, source, targetSlot, ct);
                if (McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
                if (copied != SaveFolderSlotFingerprint(source, ct) || !Available(stage) ||
                    !TryLocalSavePath(destination, out _, allowMissing: true))
                    return SaveOperationResult.Fail("复制期间存档已更改，请重新扫描。", "SaveChanged");
                ct.ThrowIfCancellationRequested();
                // The entire staged slot is published together. Move fails if
                // the game or another process claims the destination first.
                Directory.Move(stage, destination);
                return new SaveOperationResult { Ok = true, SavesDir = full, Imported = 1, Slots = ListSlotsReadOnly(full) };
            }
            finally
            {
                if (TryLocalSavePath(full, out _)) LauncherPaths.DeleteTree(stage);
            }
        }, ct);
}
