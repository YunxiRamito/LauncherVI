using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LauncherVI.Mcp;

internal static class LocalFileChecks
{
    internal static async Task RunAsync(string workspace, Action<bool, string> check)
    {
        string safe = Directory.CreateDirectory(Path.Combine(workspace, "trusted")).FullName;
        string external = Directory.CreateDirectory(Path.Combine(workspace, "external")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(external, "nested")).FullName;
        string note = Path.Combine(safe, "note.txt");
        string other = Path.Combine(external, "note.txt");
        string nestedNote = Path.Combine(nested, "note.txt");
        File.WriteAllText(note, "base");
        File.WriteAllText(other, "outside");
        File.WriteAllText(nestedNote, "child");
        McpFilePolicy Policy() => new([safe, Path.GetPathRoot(safe)!]);
        var prompts = new List<McpFileApprovalRequest>();
        var replies = new Queue<McpFileApprovalDecision>();
        var ask = new McpFileSession(McpFileAccessMode.Ask, (request, _) =>
        {
            prompts.Add(request);
            return ValueTask.FromResult(replies.TryDequeue(out var reply) ? reply : McpFileApprovalDecision.Deny);
        });
        var noUi = new McpFileSession(McpFileAccessMode.Ask);
        var readOnly = new McpFileSession(McpFileAccessMode.ReadOnly, (_, _) => ValueTask.FromResult(McpFileApprovalDecision.AllowOnce));
        var full = new McpFileSession(McpFileAccessMode.FullAccess, (_, _) => throw new InvalidOperationException("Unexpected prompt"));

        Task<McpToolResult> Run(McpFileSession session, McpFileOperation operation, string path, string? value = null) =>
            McpFileTools.ExecuteAsync(operation, operation is McpFileOperation.Copy or McpFileOperation.Move
                ? new JsonObject { ["source"] = path, ["destination"] = value }
                : operation == McpFileOperation.Write
                    ? new JsonObject { ["path"] = path, ["text"] = value }
                    : new JsonObject { ["path"] = path }, session, Policy, CancellationToken.None);
        async Task Ok(McpFileSession session, McpFileOperation operation, string path, string? value = null)
        {
            var result = await Run(session, operation, path, value);
            check(!result.IsError && result.Payload["ok"]?.GetValue<bool>() == true,
                $"{operation} succeeds in {session.Mode}: {result.Payload["error"]}, {result.Payload["message"]}");
        }
        async Task Error(McpFileSession session, McpFileOperation operation, string path, string code, string? value = null)
        {
            var result = await Run(session, operation, path, value);
            check(result.IsError && result.Payload["error"]?.GetValue<string>() == code,
                $"{operation} in {session.Mode} returns {code}: {result.Payload.ToJsonString()}");
            check(!result.Payload.ToJsonString().Contains(workspace, StringComparison.OrdinalIgnoreCase), "file errors omit local paths");
        }

        check(McpToolDefinitions.BuildToolsArray().OfType<JsonObject>().Count(tool =>
            tool["name"]?.GetValue<string>() is string name && name.StartsWith("file_", StringComparison.Ordinal) &&
            McpToolDefinitions.IsKnownTool(name)) == 7, "all seven file tools are listed and dispatchable");

        await Ok(noUi, McpFileOperation.Read, note);
        await Error(noUi, McpFileOperation.Read, other, "approval_required");
        await Error(noUi, McpFileOperation.Read, Path.Combine(external, "missing", "note.txt"), "approval_required");
        await Error(noUi, McpFileOperation.Delete, note, "confirmation_required");
        await Error(noUi, McpFileOperation.Write, note, "confirmation_required", "blocked");
        await Error(readOnly, McpFileOperation.Write, note, "read_only", "blocked");
        await Ok(readOnly, McpFileOperation.Read, other);
        await Error(readOnly, McpFileOperation.Delete, other, "read_only");

        var approveOnce = new McpFileSession(McpFileAccessMode.Ask, (request, _) =>
            ValueTask.FromResult(request.Kind == McpFileApprovalKind.Destructive ? McpFileApprovalDecision.AllowOnce : McpFileApprovalDecision.Deny));
        var append = new JsonObject { ["path"] = note, ["text"] = "\nsecond", ["append"] = true };
        var denied = await McpFileTools.ExecuteAsync(McpFileOperation.Write, append, noUi, Policy, default);
        check(denied.IsError && File.ReadAllText(note) == "base", "append retains overwrite approval");
        var added = await McpFileTools.ExecuteAsync(McpFileOperation.Write, append, approveOnce, Policy, default);
        check(!added.IsError && File.ReadAllText(note) == "base\nsecond", "approved UTF-8 append preserves the prefix");
        File.WriteAllText(note, "base");
        var search = new JsonObject { ["path"] = external, ["keyword"] = "CHILD", ["depth"] = 2 };
        var found = await McpFileTools.ExecuteAsync(McpFileOperation.List, search, full, Policy, default);
        check(found.Payload["entries"]?[0]?["firstMatchingLine"]?.GetValue<int>() == 1,
            "bounded literal search finds the first matching line in a child");
        check((await McpFileTools.ExecuteAsync(McpFileOperation.List, search, readOnly, Policy, default)).IsError,
            "a single external listing approval does not authorize searching its tree");
        var log = Path.Combine(workspace, "fixture.log");
        File.WriteAllLines(log, Enumerable.Range(0, 10).Select(n => $"2026-12-14 12:01:0{n}.000 [ERROR] sample {n}"));
        check(McpDiagnosticLog.TryParse(new() { ["keyword"] = "error", ["offset"] = 2, ["until"] = "2026-12-14T12:01:06" }, out var query),
            "diagnostic filters are supported");
        var lines = query.Read(log, 2, value => value.Replace("sample", "safe"), out var page);
        check(lines.Count == 2 && lines[0]!.ToString().EndsWith("safe 3") && lines[1]!.ToString().EndsWith("safe 4") &&
            page["nextOffset"]!.GetValue<int>() == 4, "diagnostic time range and offsets apply to sanitized lines");
        check(!McpDiagnosticLog.TryParse(new() { ["offset"] = -1 }, out _), "invalid offset is rejected");
        File.WriteAllText(log, "2026-12-15 00:41:00.123 +08:00 [pid=7] update");
        McpDiagnosticLog.TryParse(new() { ["since"] = "2026-12-14T16:40:59Z", ["until"] = "2026-12-14T16:41:01Z" }, out var utcQuery);
        check(utcQuery.Read(log, 2, text => text, out _).Single()?.ToString() == "2026-12-14T16:41:00.123Z [pid=7] update",
            "update helper explicit offset is respected for filtering and UTC output");

        replies.Enqueue(McpFileApprovalDecision.AllowForSession);
        await Ok(ask, McpFileOperation.Read, other);
        await Ok(ask, McpFileOperation.Read, other);
        check(prompts.Count == 1 && prompts[0].RequestedScopes.Single().ScopeDirectory == external &&
            prompts[0].CanAllowForSession, "session grants the exact directory for the requested operation");
        await Error(ask, McpFileOperation.Read, nestedNote, "approval_required");
        await Error(ask, McpFileOperation.Write, other, "approval_required", "different operation");
        replies.Enqueue(McpFileApprovalDecision.AllowForSession);
        await Error(ask, McpFileOperation.Delete, other, "approval_required");
        check(!prompts[^1].CanAllowForSession, "delete cannot be remembered");
        replies.Enqueue(McpFileApprovalDecision.AllowOnce);
        replies.Enqueue(McpFileApprovalDecision.Deny);
        await Error(ask, McpFileOperation.Delete, other, "confirmation_required");
        check(File.Exists(other) && prompts[^1].DestructiveAction == McpFileDestructiveAction.Delete, "external delete requires independent confirmation");
        replies.Enqueue(McpFileApprovalDecision.AllowForSession);
        replies.Enqueue(McpFileApprovalDecision.AllowOnce);
        await Ok(ask, McpFileOperation.Write, other, "updated");
        await Error(ask, McpFileOperation.Write, other, "confirmation_required", "blocked again");
        check(File.ReadAllText(other) == "updated", "overwrite grant never skips one-time confirmation");

        string duplicate = Path.Combine(safe, "copy.txt");
        string moved = Path.Combine(safe, "moved.txt");
        string empty = Path.Combine(safe, "empty");
        await Ok(noUi, McpFileOperation.Write, moved, "你好鲸鲸");
        await Ok(full, McpFileOperation.Copy, moved, duplicate);
        await Ok(full, McpFileOperation.Move, duplicate, note);
        check(!File.Exists(duplicate) && File.ReadAllText(note) == "你好鲸鲸", "move overwrites using the approved file and updates the destination");
        var read = await Run(full, McpFileOperation.Read, note);
        check(read.Payload["text"]?.GetValue<string>() == "你好鲸鲸", "read returns strict UTF-8 text");
        await Ok(full, McpFileOperation.CreateDirectory, empty);
        await Ok(full, McpFileOperation.Delete, empty);
        await Error(full, McpFileOperation.Delete, safe, "directory_not_empty");
        await Ok(full, McpFileOperation.Delete, moved);
        check(!Directory.Exists(empty) && !File.Exists(moved), "file and empty directory deletion work");

        string protectedFile = Path.Combine(safe, "ai-settings.json.bak");
        File.WriteAllText(protectedFile, "protected sentinel");
        string hardLink = Path.Combine(safe, "ordinary.txt");
        check(CreateHardLinkW(hardLink, protectedFile, IntPtr.Zero), "hardlink fixture created");
        await Error(full, McpFileOperation.Read, hardLink, "unsafe_path");
        await Error(full, McpFileOperation.Write, hardLink, "unsafe_path", "overwritten");
        await Error(full, McpFileOperation.Move, hardLink, "unsafe_path", moved);
        await Error(full, McpFileOperation.Delete, protectedFile, "protected_path");
        var list = await Run(full, McpFileOperation.List, safe);
        check(list.Payload["entries"] is JsonArray entries && entries.OfType<JsonObject>().Select(e => e["name"]?.GetValue<string>()).SequenceEqual(["note.txt"]),
            "listing excludes protected files and hard links");
        check(File.ReadAllText(protectedFile) == "protected sentinel", "protected hardlink target remains intact");
        await Error(full, McpFileOperation.Read, note + ":alternate", "invalid_path");
        await Error(full, McpFileOperation.Read, Path.Combine(safe, "..", "external", "note.txt"), "invalid_path");
        await Error(full, McpFileOperation.Read, @"\\host\share\note.txt", "invalid_path");
        await Error(full, McpFileOperation.Read, @"\\?\C:\abc\note.txt", "invalid_path");
        await Error(full, McpFileOperation.Read, Path.Combine(safe, "COM¹.txt"), "invalid_path");
        await Error(full, McpFileOperation.Write, note, "size_limit", new string('中', 22000));
        await Error(full, McpFileOperation.Read, Path.Combine(Path.GetPathRoot(safe)!, "Windows", "win.ini"), "protected_path");

        string streamFile = Path.Combine(safe, "stream.txt");
        File.WriteAllText(streamFile, "base data");
        using (var stream = CreateFileW(streamFile + ":alternate", 0x40000000, 0, IntPtr.Zero, 2, 0x80, IntPtr.Zero))
            check(!stream.IsInvalid, "alternate stream fixture created");
        await Error(full, McpFileOperation.Read, streamFile, "unsafe_path");
        await Error(full, McpFileOperation.Delete, streamFile, "unsafe_path");
        check(File.ReadAllText(streamFile) == "base data", "stream-bearing files are left intact");

        bool pathWasPinned = false;
        var racing = new McpFileSession(McpFileAccessMode.Ask, (request, _) =>
        {
            if (request.Kind == McpFileApprovalKind.Destructive)
            {
                try { File.Move(note, Path.Combine(safe, "unapproved.txt")); }
                catch (IOException) { pathWasPinned = true; }
            }
            return ValueTask.FromResult(McpFileApprovalDecision.AllowOnce);
        });
        await Ok(racing, McpFileOperation.Write, note, "verified replacement");
        check(pathWasPinned && File.ReadAllText(note) == "verified replacement" && !File.Exists(Path.Combine(safe, "unapproved.txt")),
            "the exact overwrite target remains pinned during the confirmation callback");

        string oldExternal = Path.Combine(workspace, "external-old");
        Directory.Move(external, oldExternal);
        Directory.CreateDirectory(external);
        File.WriteAllText(other, "new directory identity");
        await Error(ask, McpFileOperation.Read, other, "approval_required");

        string junction = Path.Combine(safe, "redirect");
        Directory.CreateDirectory(junction);
        try
        {
            check(SetJunction(junction, external), "NTFS junction fixture created without developer mode");
            await Error(full, McpFileOperation.Read, Path.Combine(junction, "note.txt"), "unsafe_path");
            await Error(full, McpFileOperation.Delete, junction, "unsafe_path");
            check(File.Exists(other), "junction target remains intact");
        }
        finally { Directory.Delete(junction); }
    }

    private static bool SetJunction(string path, string target)
    {
        // REPARSE_DATA_BUFFER, mount-point variant. Both UTF-16 names are NUL-terminated.
        byte[] substitute = System.Text.Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = System.Text.Encoding.Unicode.GetBytes(target);
        byte[] data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        using var bytes = new MemoryStream(data);
        using var header = new BinaryWriter(bytes);
        header.Write(0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
        header.Write((ushort)(data.Length - 8));
        header.Write((ushort)0);
        header.Write((ushort)0);
        header.Write((ushort)substitute.Length);
        header.Write((ushort)(substitute.Length + 2));
        header.Write((ushort)print.Length);
        header.Write(substitute);
        header.Write((ushort)0);
        header.Write(print);
        using var handle = CreateFileW(path, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        return !handle.IsInvalid && DeviceIoControl(handle, 0x000900A4, data, (uint)data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint code, byte[] input,
        uint inputSize, IntPtr output, uint outputSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
