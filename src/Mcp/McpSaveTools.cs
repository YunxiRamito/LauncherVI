using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

internal static class McpSaveTools
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };

    // No migrations, repairs or fallback to default settings on a corrupt file.
    internal static LauncherSettings ReadSettings()
    {
        try
        {
            using var file = File.OpenRead(LauncherPaths.SettingsFile);
            return (JsonSerializer.Deserialize<LauncherSettings>(file, SettingsJson) ?? throw new InvalidDataException()).Normalize();
        }
        catch (FileNotFoundException) { return new LauncherSettings { WelcomePending = true }.Normalize(); }
    }

    internal static string ActiveRoot(LauncherSettings settings) =>
        LauncherSaves.ResolveSavesDirFor(settings, settings.Ui.SelectedRepo);

    internal static SaveOperationResult Backup(LauncherSettings snapshot, string? repoId, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // managed.Read() returns a fresh disk snapshot. Route both the source and backup rotation together.
        string? source = null;
        if (repoId is not null)
        {
            snapshot.Ui.SelectedRepo = repoId;
            source = LauncherSaves.ResolveSavesDirFor(snapshot, repoId);
        }
        return LauncherSaves.Backup(snapshot, source, label, beforePublish: () =>
        {
            ct.ThrowIfCancellationRequested();
            return null;
        });
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Save titles come from files. Keep them on one line and never let
    // formatting controls reorder the trusted labels in an approval dialog.
    private static string Progress(SaveSlot slot) =>
        string.Concat(slot.CleanTitle.Where(c => !char.IsControl(c) && c is not ('\u2028' or '\u2029') &&
            char.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim();

    private static JsonArray Slots(IEnumerable<SaveSlot> slots)
    {
        var rows = new JsonArray();
        foreach (var slot in slots)
            rows.Add(new JsonObject
            {
                ["id"] = slot.Id, ["slotNumber"] = slot.SlotNumber, ["title"] = Progress(slot), ["version"] = slot.Version,
                ["sizeBytes"] = slot.Size, ["isAutosave"] = slot.IsAutosave,
                ["modifiedUtc"] = slot.Modified == default ? string.Empty : slot.Modified.ToString("o", CultureInfo.InvariantCulture)
            });
        return rows;
    }

    private static McpLocalPath Local(string? raw, McpFilePolicy policy)
    {
        var path = McpLocalPath.Parse((raw ?? "").Replace('/', '\\').TrimEnd('\\'));
        if (policy.Blocks(path) || path.Value.IndexOfAny(['\u2028', '\u2029']) >= 0)
            throw new McpFileFault("unsafe_directory", "Protected location.");
        return path;
    }

    // Accept only save roots from the bounded engine scan. Never return the
    // general directory listing, the profile, the manifest or a blob.
    private static List<SaveFolderScan> Find(string? raw, CancellationToken ct)
    {
        var policy = McpLauncherFilePolicy.Load();
        var path = Local(raw, policy);
        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length);
        var results = new List<SaveFolderScan>();
        foreach (var found in LauncherSaves.ScanSaveFolders(path.Value, ct))
        {
            var root = Local(found.Root, policy);
            if (!McpFilePolicy.AtOrBelow(root.Value, path.Value) && !McpFilePolicy.AtOrBelow(path.Value, root.Value))
                continue;
            using var verified = new McpWindowsFiles.Chain(root, root.Parts.Length);
            results.Add(found);
        }
        return results;
    }

    internal static McpToolResult Scan(JsonObject args, CancellationToken ct)
    {
        if (args.Count != 1 || Text(args["path"]) is not { Length: > 0 } path) return Invalid();
        try
        {
            var roots = new JsonArray();
            foreach (var found in Find(path, ct))
                roots.Add(new JsonObject { ["root"] = found.Root, ["slots"] = Slots(found.Slots) });
            return McpToolResult.Ok(new JsonObject { ["ok"] = true, ["roots"] = roots });
        }
        catch (Exception ex) when (IsPathError(ex)) { return Unsafe(); }
    }

    internal static JsonObject Describe(LauncherSettings settings, IEnumerable<SaveRoot> detected, CancellationToken ct)
    {
        string active = ActiveRoot(settings);
        string configured = settings.Saves.Dir;
        var roots = new JsonArray();
        var seen = new HashSet<string>(Paths);
        var policy = McpLauncherFilePolicy.Load();
        void Add(string root, string label, string baseDir, int count, bool missing = false)
        {
            if (root.Length == 0 || !seen.Add(root)) return;
            roots.Add(new JsonObject
            {
                ["label"] = label, ["base"] = baseDir, ["savesDir"] = root, ["slotCount"] = count,
                ["missing"] = missing, ["configured"] = Paths.Equals(configured, root)
            });
        }
        foreach (var root in detected)
        {
            try
            {
                Local(root.SavesDir, policy);
                Add(root.SavesDir, root.Label, root.Base, root.Slots, root.Missing);
            }
            catch (McpFileFault) { } // Never expose other protected locations.
        }
        List<SaveSlot> slots = [];
        string? candidate = null;
        if (active.Length > 0)
        {
            try
            {
                var path = Local(active, policy);
                if (Directory.Exists(path.Value))
                {
                    bool native = LauncherSaves.IsCnf(settings.Ui.SelectedRepo);
                    slots = native ? LauncherSaves.ReadCnfChoices(path.Value).Slots.Select(row => row.Slot).ToList()
                        : LauncherSaves.ListSlotsReadOnly(path.Value);
                    if (!native && slots.Count == 0 && configured.Length > 0)
                    {
                        var matches = Find(path.Value, ct);
                        foreach (var match in matches)
                            Add(match.Root, Path.GetFileName(match.Root), LauncherSaves.DataRootOf(match.Root), match.Slots.Count);
                        if (matches.Count == 1 && !Paths.Equals(matches[0].Root, path.Value))
                            candidate = matches[0].Root;
                    }
                }
                Add(path.Value, path.Leaf, path.Parent, slots.Count, !Directory.Exists(path.Value));
            }
            catch (Exception ex) when (IsPathError(ex)) { }
        }
        return new JsonObject
        {
            ["activeSavesDir"] = active, ["roots"] = roots, ["candidateSavesDir"] = candidate, ["slots"] = Slots(slots)
        };
    }

    internal static Task<McpToolResult> ImportAsync(JsonObject args, McpFileSession session, SaveAccess saves, CancellationToken ct)
    {
        if (args.Any(p => p.Key is not ("sourceRoot" or "slotIds" or "conflictMode" or "targetSlot" or "targetSlots")) ||
            Text(args["sourceRoot"]) is not { Length: > 0 } source ||
            args["slotIds"] is not JsonArray { Count: > 0 and <= 64 } ids)
            return Task.FromResult(Invalid());
        string? mode = args.ContainsKey("conflictMode") ? Text(args["conflictMode"]) : "skip";
        if (mode is not ("skip" or "replace")) return Task.FromResult(Invalid());
        var requested = new List<string>();
        foreach (var node in ids)
        {
            if (Text(node) is not { } id || !McpLocalPath.SafeName(id) || !LauncherSaves.IsSafeSlotId(id) ||
                requested.Contains(id, Paths)) return Task.FromResult(Invalid());
            requested.Add(id);
        }
        var targets = new List<int>();
        bool ReadNumber(JsonNode? node)
        {
            if (node is not JsonValue number || !number.TryGetValue<int>(out int value) ||
                value is < 0 or >= LauncherSaves.ManualSlotCount || targets.Contains(value)) return false;
            targets.Add(value);
            return true;
        }
        if (args.TryGetPropertyValue("targetSlot", out var single))
        {
            if (ids.Count != 1 || args.ContainsKey("targetSlots") || !ReadNumber(single)) return Task.FromResult(Invalid());
        }
        else if (args.TryGetPropertyValue("targetSlots", out var batch) &&
            (batch is not JsonArray numbers || numbers.Count != ids.Count || !numbers.All(ReadNumber)))
            return Task.FromResult(Invalid());
        bool allocate = targets.Count == 0 && !args.ContainsKey("conflictMode");
        return WithApprovalAsync(session, ct, async (settings, approve) =>
        {
            var policy = McpLauncherFilePolicy.Load();
            var from = Local(source, policy);
            string approvedRoot = ActiveRoot(settings);
            var to = Local(approvedRoot, policy);
            if (McpFilePolicy.AtOrBelow(from.Value, to.Value) || McpFilePolicy.AtOrBelow(to.Value, from.Value) ||
                !ValidTarget(to.Value, settings)) return Unsafe();

            // Pin both roots against replacement until the engine has finished.
            using var sourceChain = new McpWindowsFiles.Chain(from, from.Parts.Length);
            // An unplayed port may have only the launcher data directory. The
            // engine validates that the missing suffix is its default layout.
            // Nobody creates it until the user approves and the engine owns the lock.
            int depth = to.Parts.Length;
            for (var part = new DirectoryInfo(to.Value); !part.Exists && depth > 0; part = part.Parent!) depth--;
            if (depth == 0) return Unsafe();
            using var targetChain = new McpWindowsFiles.Chain(to, depth);
            bool TargetUnchanged()
            {
                if (depth == to.Parts.Length) return true;
                using var appeared = McpWindowsFiles.Open(targetChain.Directory, to.Parts[depth], directoryOnly: true, missingOk: true);
                return appeared is null;
            }
            if (!TargetUnchanged()) return Changed();
            var sourceSlots = LauncherSaves.ListSlotsReadOnly(from.Value);
            var destination = LauncherSaves.ListSlotsReadOnly(to.Value);
            var changes = new List<McpSaveChange>();
            var selected = new List<SaveFolderSelection>();
            var reserved = new HashSet<int>();
            var destinations = new HashSet<string>(Paths);
            var mappings = new JsonArray();
            for (int i = 0; i < requested.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string id = requested[i];
                var matches = sourceSlots.Where(s => Paths.Equals(s.Id, id)).Take(2).ToArray();
                if (matches.Length != 1) return Ambiguous();
                var slot = matches[0];
                int? number = targets.Count == 0 ? null : targets[i];
                if (allocate)
                {
                    number = LauncherSaves.RecommendSaveFolderSlot(to.Value, slot, destination, reserved, ct);
                    if (number is null) return McpToolResult.Fail("no_free_slot", "No safe free manual slot. Select a manual destination explicitly.");
                    reserved.Add(number.Value);
                }
                var mapping = LauncherSaves.MapSaveFolderSlot(to.Value, slot, number, destination, ct);
                var previous = mapping.Existing;
                if (mapping.Blocked || mapping.SlotNumber is null or < 0 or >= LauncherSaves.ManualSlotCount ||
                    previous?.IsAutosave == true || !destinations.Add(mapping.RelativePath) ||
                    (number is not null && mapping.SlotNumber != number))
                    return McpToolResult.Fail("invalid_target_slot", "Select a unique, supported manual slot. Autosave destinations are protected.");
                if (allocate && previous is not null) return Changed();
                bool skip = previous is not null && mode == "skip";
                if (!McpLocalPath.SafeName(slot.Provider) || !McpLocalPath.SafeName(slot.User)) return Unsafe();
                string relative = Path.Combine(slot.Provider, slot.User, slot.Id);
                Local(Path.Combine(from.Value, relative), policy);
                Local(Path.Combine(to.Value, mapping.RelativePath), policy);
                changes.Add(new(
                    new(relative, slot.SlotNumber, slot.IsAutosave, Progress(slot), slot.Version, slot.ModifiedLabel),
                    new(mapping.RelativePath, mapping.SlotNumber, false, previous is null ? "" : Progress(previous),
                        previous?.Version ?? "", previous?.ModifiedLabel ?? ""), skip));
                mappings.Add(new JsonObject
                {
                    ["sourceId"] = slot.Id, ["sourceSlot"] = slot.SlotNumber, ["targetSlot"] = mapping.SlotNumber,
                    ["targetId"] = mapping.Id,
                    ["action"] = skip ? "skipped" : previous is null ? "added" : "replaced"
                });
                if (skip) continue;
                selected.Add(new SaveFolderSelection(from.Value, slot, previous is not null)
                {
                    TargetSlot = number,
                    ConfirmedRelativePath = mapping.RelativePath,
                    ConfirmedSourceHash = LauncherSaves.SaveFolderSlotFingerprint(slot, ct),
                    ConfirmedDestinationHash = mapping.DestinationHash
                });
            }
            if (selected.Count == 0) return Counts(0, 0, changes.Count, mappings);
            if (!await approve(new(from.Value, to.Value, changes.AsReadOnly(), false), ct).ConfigureAwait(false))
                return Declined();
            ct.ThrowIfCancellationRequested();
            var latest = LauncherSaves.ListSlotsReadOnly(from.Value);
            foreach (var item in selected)
            {
                var match = latest.Where(s => Paths.Equals(s.Id, item.Slot.Id)).Take(2).ToArray();
                if (match.Length != 1 || !Paths.Equals(match[0].Dir, item.Slot.Dir) ||
                    LauncherSaves.SaveFolderSlotFingerprint(match[0], ct) != item.ConfirmedSourceHash) return Changed();
            }
            var current = ReadSettings();
            if (!SameTarget(settings, current, approvedRoot) || !ValidTarget(to.Value, current) || !TargetUnchanged()) return Changed();
            if (Guard(current, ct) is { } blocked) return blocked;
            // The engine rechecks both content hashes and conflict presence under the
            // port-operation lock, before backup/staging. Never upgrade skip to replace.
            var result = await LauncherSaves.ImportSaveFoldersAsync(saves, current, to.Value, selected, ct).ConfigureAwait(false);
            if (!result.Ok) return result.FailureOperation switch
            {
                "SaveChanged" or "SaveConflict" => Changed(),
                "SaveBackup" => McpToolResult.Fail("backup_failed", "The safety backup failed. Import stopped."),
                "SaveRecovery" => McpToolResult.Fail("recovery_required", "Review the unfinished import locally before retrying."),
                "SaveBusy" => McpToolResult.Fail("game_running_or_busy", "Close the game and finish any ongoing save operation first."),
                _ => McpToolResult.Fail("import_failed", "Save import failed. Recheck the folders before trying again.")
            };
            // The engine rescans the destination before releasing its operation lock.
            // Match the approved profile as well as the slot number, without exposing paths.
            var visible = result.Slots.Select(s => s.Dir).ToHashSet(Paths);
            for (int i = 0; i < changes.Count; i++)
            {
                if (changes[i].Skip) continue;
                mappings[i]!["verified"] = visible.Contains(Path.Combine(to.Value, changes[i].Target.RelativePath));
            }
            return Counts(result.Imported, result.Replaced, changes.Count - selected.Count, mappings);
        });
    }

    internal static Task<McpToolResult> ChangeDirectoryAsync(JsonObject args, McpFileSession session,
        Func<LauncherSettings, bool> save, CancellationToken ct)
    {
        if (args.Count != 1 || args["directories"] is not JsonObject { Count: 1 } dirs ||
            Text(dirs["savesDir"]) is not { } raw)
            return Task.FromResult(McpToolResult.Fail("invalid_saves_directory", "Pass directories.savesDir alone."));
        return WithApprovalAsync(session, ct, async (settings, approve) =>
        {
            if (settings.Saves.Profile != 0)
                return McpToolResult.Fail("invalid_saves_directory", "Select the original save profile before changing its directory.");
            string approvedRoot = ActiveRoot(settings);
            if (approvedRoot.Length > 0) McpLocalPath.Parse(approvedRoot.Replace('/', '\\').TrimEnd('\\'));
            var target = raw.Length == 0 ? null : Local(raw, McpLauncherFilePolicy.Load());
            using var chain = target is null ? null : new McpWindowsFiles.Chain(target, target.Parts.Length);
            string next = target?.Value ?? "";
            if (next.Length > 0 && !ValidTarget(next, settings)) return Unsafe();
            if (Paths.Equals(settings.Saves.Dir, next))
                return McpToolResult.Ok(new JsonObject { ["ok"] = true, ["status"] = "unchanged" });
            if (!await approve(new(approvedRoot, next, [], true), ct).ConfigureAwait(false)) return Declined();

            var current = ReadSettings();
            if (!SameTarget(settings, current, approvedRoot) || next.Length > 0 && !ValidTarget(next, current)) return Changed();
            if (Guard(current, ct) is { } blocked) return blocked;
            current.Saves.Dir = next;
            if (!save(current))
                return McpToolResult.Fail("save_failed", "Could not save and verify settings.json.");
            return McpToolResult.Ok(new JsonObject
            {
                ["ok"] = true, ["updatedFields"] = new JsonArray("directories.savesDir"),
                ["persistedVerified"] = true, ["verifiedFiles"] = new JsonArray("settings.json"),
                ["settingsBackupPath"] = McpToolHelpers.ExistingBackup("settings.json"),
                ["guiReloadVerified"] = false, ["guiReloadNotified"] = McpToolHelpers.NotifyRunningGuiReloadSettings()
            });
        });
    }

    private static bool ValidTarget(string target, LauncherSettings settings) =>
        McpToolHelpers.TryValidateDirectoryPath(target, "savesDir", out string normalized, out _) &&
        Paths.Equals(target, normalized) && LauncherSaves.IsValidSaveTarget(target, settings);

    private static bool SameTarget(LauncherSettings before, LauncherSettings after, string approvedRoot) =>
        before.Ui.SelectedRepo == after.Ui.SelectedRepo && before.Ui.SelectedVersion == after.Ui.SelectedVersion &&
        before.Saves.Profile == after.Saves.Profile && before.Saves.Dir == after.Saves.Dir && before.Saves.BackupDir == after.Saves.BackupDir &&
        before.Saves.KeepBackups == after.Saves.KeepBackups && Paths.Equals(approvedRoot, ActiveRoot(after));

    private static McpToolResult? Guard(LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LauncherAiSettingsStore.Load().FileAccessMode == McpFileAccessMode.ReadOnly)
            return McpToolResult.Fail("read_only", "Save changes are disabled.");
        // Trying another source cannot change the launcher's process integrity.
        if (LauncherIntegrity.IsLow)
            return McpToolResult.Fail("low_integrity", "Windows is running Launcher VI at low integrity. Stop save changes. Reinstall the launcher in a normal per-user location and reopen it. Do not rescan or ask for another folder.");
        return McpToolHelpers.DetectRunningGameProcesses(settings).Running
            ? McpToolResult.Fail("game_running", "Close the game before changing saves.") : null;
    }

    private static async Task<McpToolResult> WithApprovalAsync(McpFileSession session, CancellationToken ct,
        Func<LauncherSettings, McpSaveApprovalHandler, Task<McpToolResult>> operation)
    {
        if (session.Mode == McpFileAccessMode.ReadOnly) return McpToolResult.Fail("read_only", "Save changes are disabled.");
        if (session.ApproveSave is not { } approve) return Declined();
        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = ReadSettings();
            if (Guard(settings, ct) is { } blocked) return blocked;
            return await operation(settings, approve).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsPathError(ex)) { return Unsafe(); }
        catch (Exception) { return McpToolResult.Fail("save_operation_failed", "The save operation could not be verified."); }
        finally { session.Gate.Release(); }
    }

    private static bool IsPathError(Exception ex) => ex is McpFileFault or ArgumentException or InvalidDataException
        or IOException or UnauthorizedAccessException or NotSupportedException or JsonException;
    private static McpToolResult Counts(int imported, int replaced, int skipped, JsonArray mappings) => McpToolResult.Ok(new JsonObject
    {
        ["ok"] = true, ["imported"] = imported, ["replaced"] = replaced, ["skipped"] = skipped, ["mappings"] = mappings,
        ["defaultChanged"] = false, ["managePage"] = imported > 0 ? "saves" : null
    });
    private static McpToolResult Unsafe() => McpToolResult.Fail("unsafe_directory", "Use a verified local save folder. Scan to identify an exact root.");
    private static McpToolResult Invalid() => McpToolResult.Fail("invalid_arguments", "Invalid save arguments.");
    private static McpToolResult Ambiguous() => McpToolResult.Fail("missing_or_ambiguous_slot", "Each selected ID must identify exactly one source slot.");
    private static McpToolResult Changed() => McpToolResult.Fail("target_changed", "Save settings or destination changed during confirmation.");
    private static McpToolResult Declined() => McpToolResult.Fail("confirmation_required", "No native approval was received. Do not retry this request.");
}
