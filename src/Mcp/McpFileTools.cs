using System.Text;
using System.Text.Json.Nodes;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

internal static class McpFileTools
{
    internal const int MaxTextBytes = 64 * 1024;
    private const int MaxCopyBytes = 16 * 1024 * 1024;
    private const int MaxEntries = 100;
    private const int MaxExaminedEntries = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool TryGetOperation(string name, out McpFileOperation operation)
    {
        operation = name switch
        {
            "file_list" => McpFileOperation.List,
            "file_read" => McpFileOperation.Read,
            "file_write" => McpFileOperation.Write,
            "file_create_directory" => McpFileOperation.CreateDirectory,
            "file_copy" => McpFileOperation.Copy,
            "file_move" => McpFileOperation.Move,
            "file_delete" => McpFileOperation.Delete,
            _ => (McpFileOperation)(-1)
        };
        return (int)operation >= 0;
    }

    internal static async Task<McpToolResult> ExecuteAsync(McpFileOperation operation, JsonObject args,
        McpFileSession session, Func<McpFilePolicy> getPolicy, CancellationToken cancellation)
    {
        await session.Gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ExecuteCoreAsync(operation, args, session, getPolicy, cancellation), cancellation)
                .ConfigureAwait(false);
        }
        catch (McpFileFault ex) { return McpToolResult.Fail(ex.Code, ex.Message); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (IOException) { return McpToolResult.Fail("io_error", "The file operation could not be completed safely."); }
        catch (UnauthorizedAccessException) { return McpToolResult.Fail("access_denied", "Windows denied access to this file or directory."); }
        catch (Exception) { return McpToolResult.Fail("operation_failed", "The file operation failed without exposing local error details."); }
        finally { session.Gate.Release(); }
    }

    private static async Task<McpToolResult> ExecuteCoreAsync(McpFileOperation operation, JsonObject args,
        McpFileSession session, Func<McpFilePolicy> getPolicy, CancellationToken cancellation)
    {
        bool twoPaths = operation is McpFileOperation.Copy or McpFileOperation.Move;
        bool list = operation == McpFileOperation.List;
        bool writing = operation == McpFileOperation.Write;
        bool moving = operation == McpFileOperation.Move;
        bool deleting = operation == McpFileOperation.Delete;
        if (session.Mode == McpFileAccessMode.ReadOnly && !list && operation != McpFileOperation.Read)
            throw new McpFileFault("read_only", "The current session permits only listing and reading.");

        bool append = false;
        if (writing && args.TryGetPropertyValue("append", out var appendNode) &&
            (appendNode is not JsonValue flag || !flag.TryGetValue(out append))) throw InvalidArguments();
        if (list ? args.Any(p => p.Key is not ("path" or "depth" or "offset" or "keyword")) :
            args.Count != (writing && args.ContainsKey("append") ? 3 : twoPaths || writing ? 2 : 1)) throw InvalidArguments();
        McpLocalPath first = McpLocalPath.Parse(GetString(args, twoPaths ? "source" : "path"));
        McpLocalPath? second = twoPaths ? McpLocalPath.Parse(GetString(args, "destination")) : null;
        byte[]? bytes = writing ? Encode(GetString(args, "text")) : null;
        var policy = getPolicy();
        if (policy.Blocks(first) || (second is not null && policy.Blocks(second)))
            throw new McpFileFault("protected_path", "Launcher security data and protected system or credential locations are blocked.");

        var firstTarget = ApprovalTarget(first, list, twoPaths ? McpFileTargetRole.Source : McpFileTargetRole.Target);
        var secondTarget = second is null ? null : ApprovalTarget(second, list: false, McpFileTargetRole.Destination);
        McpFileApprovalTarget[] targets = secondTarget is null ? [firstTarget] : [firstTarget, secondTarget];

        if (session.Mode != McpFileAccessMode.FullAccess && !session.CanPrompt &&
            (!policy.IsTrusted(first, operation, firstTarget.Role) ||
             (second is not null && !policy.IsTrusted(second, operation, McpFileTargetRole.Destination))))
            throw new McpFileFault("approval_required", "The requested file access requires approval in the launcher.");

        using var target = new BoundPath(first, list, firstTarget);
        using var destination = second is null ? null : new BoundPath(second, list: false, secondTarget!);
        BoundPath[] paths = destination is null ? [target] : [target, destination];
        if (destination is not null && target.Identity.Equals(destination.Identity, StringComparison.OrdinalIgnoreCase))
            throw new McpFileFault("same_path", "Source and destination must be different files.");

        BoundPath output = destination ?? target;
        using var source = operation switch
        {
            McpFileOperation.Read or McpFileOperation.Delete => Open(target.Directory, first.Leaf, read: operation == McpFileOperation.Read, remove: operation == McpFileOperation.Delete),
            McpFileOperation.Copy or McpFileOperation.Move => Open(target.Directory, first.Leaf, read: !moving, remove: moving),
            _ => null
        };
        using var existing = operation is McpFileOperation.Write or McpFileOperation.Copy or McpFileOperation.Move
            ? Open(output.Directory, output.Path.Leaf, read: append, remove: true, missingOk: true)
            : null;
        if (source?.IsDirectory == true && operation is not McpFileOperation.Delete)
            throw new McpFileFault("wrong_type", "Copy and move support ordinary files only.");
        if (existing?.IsDirectory == true)
            throw new McpFileFault("wrong_type", "A directory cannot be overwritten.");

        var externalScopes = paths.Where(path => session.Mode != McpFileAccessMode.FullAccess &&
            !policy.IsTrusted(path.Path, operation, path.ApprovalTarget.Role) &&
            !session.Granted(path.Grant(operation)))
            .Select(path => path.ApprovalTarget).ToArray();
        bool remember = await ApproveExternalAsync(operation, session, targets, externalScopes, cancellation).ConfigureAwait(false);
        if (remember && session.CanRemember(externalScopes.Length))
            session.Remember(paths.Where(path => externalScopes.Contains(path.ApprovalTarget)).Select(path => path.Grant(operation)));
        cancellation.ThrowIfCancellationRequested();

        if (list) return List(target, policy, args, session.Mode, cancellation);
        if (operation == McpFileOperation.CreateDirectory)
        {
            using var created = Create(target.Directory, first.Leaf, directory: true);
            return Success(operation);
        }
        if (operation == McpFileOperation.Read)
        {
            byte[] contents = ReadBytes(source!, MaxTextBytes, cancellation);
            try
            {
                int skip = contents.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
                return Success(operation, new JsonObject { ["encoding"] = "utf-8", ["text"] = Utf8.GetString(contents, skip, contents.Length - skip), ["bytes"] = contents.Length });
            }
            catch (DecoderFallbackException) { throw new McpFileFault("invalid_utf8", "The file is not valid UTF-8 text."); }
        }
        if (deleting)
        {
            await ApproveDestructiveAsync(operation, session, paths, McpFileDestructiveAction.Delete, cancellation).ConfigureAwait(false);
            EnsureSingleLink(source!);
            Delete(source!);
            return Success(operation);
        }
        if (existing is not null)
            await ApproveDestructiveAsync(operation, session, paths, McpFileDestructiveAction.Overwrite, cancellation).ConfigureAwait(false);
        if (append && existing is not null)
        {
            byte[] original = ReadBytes(existing, 1024 * 1024 - bytes!.Length, cancellation);
            try { _ = Utf8.GetCharCount(original); }
            catch (DecoderFallbackException) { throw new McpFileFault("invalid_utf8", "Append requires a UTF-8 text file."); }
            if (original.Contains((byte)0)) throw new McpFileFault("invalid_utf8", "Append requires text.");
            bytes = [.. original, .. bytes];
        }
        cancellation.ThrowIfCancellationRequested();
        if (moving)
        {
            if (!target.Directory.Volume.Equals(output.Directory.Volume, StringComparison.OrdinalIgnoreCase))
                throw new McpFileFault("cross_volume_move", "Copy the file first, then request deletion separately when moving across volumes.");
            bool retained = Install(source!, existing, output);
            return Success(operation, retained ? new JsonObject { ["backupRetained"] = true } : null);
        }

        bytes ??= ReadBytes(source!, MaxCopyBytes, cancellation);
        string stageName = TemporaryName();
        using var stage = Create(output.Directory, stageName, directory: false);
        bool installed = false;
        bool backupRetained;
        try
        {
            RandomAccess.Write(stage.Handle, bytes, 0);
            RandomAccess.FlushToDisk(stage.Handle);
            cancellation.ThrowIfCancellationRequested();
            backupRetained = Install(stage, existing, output);
            installed = true;
        }
        finally
        {
            if (!installed) TryDelete(stage);
        }
        return Success(operation, new JsonObject { ["bytes"] = bytes.Length, ["backupRetained"] = backupRetained });
    }

    private static McpToolResult List(BoundPath target, McpFilePolicy policy, JsonObject args, McpFileAccessMode mode, CancellationToken cancellation)
    {
        int IntOption(string key, int min, int max) => !args.ContainsKey(key) ? min :
            args[key] is JsonValue value && value.TryGetValue<int>(out int number) && number >= min && number <= max
                ? number : throw InvalidArguments();
        int depth = IntOption("depth", 1, 4), skip = IntOption("offset", 0, MaxExaminedEntries - 1);
        string keyword = args.ContainsKey("keyword") ? GetString(args, "keyword") : "";
        if (keyword.Length > 128 || keyword.Contains('\n') || keyword.Contains('\r')) throw InvalidArguments();
        bool extended = depth > 1 || keyword.Length > 0;
        if (extended && mode != McpFileAccessMode.FullAccess &&
            !policy.IsTrusted(target.Path, McpFileOperation.Read, McpFileTargetRole.Target))
            throw new McpFileFault("access_denied", "Recursive listing and content search require a trusted launcher directory.");
        var entries = new JsonArray();
        int examined = 0, matched = 0, budget = 2 * 1024 * 1024;
        bool limited = false, more = false;
        void Visit(Node directory, string prefix, int levels)
        {
            if (examined >= MaxExaminedEntries) { limited = true; return; }
            var (names, cut) = Enumerate(directory, MaxExaminedEntries - examined, cancellation);
            limited |= cut;
            foreach (string name in names)
            {
                if (more) return;
                cancellation.ThrowIfCancellationRequested();
                if (++examined > MaxExaminedEntries) { limited = true; return; }
                if (!McpLocalPath.SafeName(name)) continue;
                string relative = prefix + name;
                string path = target.Path.Value + "\\" + relative;
                if (path.Length > McpLocalPath.MaxLength) continue;
                try
                {
                    var parsed = McpLocalPath.Parse(path);
                    if (policy.Blocks(parsed)) continue;
                    using var child = Open(directory, name);
                    if (child is null) continue;
                    var item = new JsonObject { ["name"] = relative, ["type"] = child.IsDirectory ? "directory" : "file" };
                    if (!child.IsDirectory)
                    {
                        item["bytes"] = child.Length;
                        if (keyword.Length > 0)
                        {
                            if (child.Length > MaxTextBytes || child.Length > budget) { limited = true; continue; }
                            using var file = Open(directory, name, read: true)!;
                            byte[] data = ReadBytes(file, Math.Min(budget, MaxTextBytes), cancellation);
                            budget -= data.Length;
                            if (data.Contains((byte)0)) continue;
                            string text = Utf8.GetString(data);
                            int index = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
                            if (index < 0) continue;
                            item["firstMatchingLine"] = 1 + text.AsSpan(0, index).Count('\n');
                        }
                    }
                    if ((!child.IsDirectory || keyword.Length == 0) && matched++ >= skip)
                    {
                        if (entries.Count >= MaxEntries) { more = true; return; }
                        entries.Add(item);
                    }
                    if (child.IsDirectory && levels > 1)
                    {
                        using var nested = Open(directory, name, directoryOnly: true)!;
                        Visit(nested, relative + "\\", levels - 1);
                    }
                }
                catch (DecoderFallbackException) { }
                catch (McpFileFault) { limited = true; }
            }
        }
        Visit(target.Directory, "", depth);
        return Success(McpFileOperation.List, new JsonObject
        {
            ["entries"] = entries, ["truncated"] = limited || more, ["nextOffset"] = more ? skip + entries.Count : null
        });
    }

    private static bool Install(Node source, Node? existing, BoundPath output)
    {
        EnsureSingleLink(source);
        if (existing is null)
        {
            Rename(source, output.Directory, output.Path.Leaf);
            return false;
        }
        // An unconditional replace would re-resolve the live name, potentially targeting
        // a different file. Park exactly the approved handle and use no-replace renames.
        EnsureSingleLink(existing);
        Rename(existing, output.Directory, TemporaryName());
        try { Rename(source, output.Directory, output.Path.Leaf); }
        catch (McpFileFault)
        {
            try { Rename(existing, output.Directory, output.Path.Leaf); }
            catch (McpFileFault)
            {
                throw new McpFileFault("recovery_required", "The destination changed during replacement. Its prior file was preserved as a .mcp-file-* backup in the destination directory.");
            }
            throw;
        }
        return !TryDelete(existing);
    }

    private static bool TryDelete(Node entry)
    {
        try { Delete(entry); return true; }
        catch (McpFileFault) { return false; }
    }

    private static byte[] ReadBytes(Node node, int maxBytes, CancellationToken cancellation)
    {
        if (node.Length < 0 || node.Length > maxBytes)
            throw new McpFileFault("size_limit", $"This operation supports up to {maxBytes} bytes.");
        byte[] buffer = new byte[(int)node.Length];
        int offset = 0;
        while (offset < buffer.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(node.Handle, buffer.AsSpan(offset), offset);
            if (read <= 0) throw new McpFileFault("file_changed", "The file changed while it was being read.");
            offset += read;
        }
        EnsureSingleLink(node);
        Span<byte> extra = stackalloc byte[1];
        if (RandomAccess.Read(node.Handle, extra, offset) != 0)
            throw new McpFileFault("file_changed", "The file changed while it was being read.");
        return buffer;
    }

    private static void EnsureSingleLink(Node node)
    {
        if (node.HasStreamsRisk) throw new McpFileFault("unsafe_path", "Hard links and files with alternate streams are blocked.");
    }

    private static async ValueTask<bool> ApproveExternalAsync(McpFileOperation operation, McpFileSession session,
        McpFileApprovalTarget[] targets, IReadOnlyList<McpFileApprovalTarget> scopes, CancellationToken cancellation)
    {
        if (scopes.Count == 0) return false;
        bool canRemember = operation != McpFileOperation.Delete && session.CanRemember(scopes.Count) &&
            scopes.All(scope => scope.ScopeDirectory.Length > 3);
        var request = new McpFileApprovalRequest(McpFileApprovalKind.ExternalAccess, operation, McpFileDestructiveAction.None,
            Array.AsReadOnly(targets), Array.AsReadOnly(scopes.ToArray()), canRemember);
        var decision = await session.ApproveAsync(request, cancellation).ConfigureAwait(false);
        if (decision == McpFileApprovalDecision.AllowOnce) return false;
        if (decision == McpFileApprovalDecision.AllowForSession && canRemember) return true;
        throw new McpFileFault("approval_required", "The requested file access requires approval in the launcher.");
    }

    private static async ValueTask ApproveDestructiveAsync(McpFileOperation operation, McpFileSession session,
        BoundPath[] paths, McpFileDestructiveAction action, CancellationToken cancellation)
    {
        if (session.Mode == McpFileAccessMode.FullAccess) return;
        var request = new McpFileApprovalRequest(McpFileApprovalKind.Destructive, operation, action,
            Array.AsReadOnly(paths.Select(path => path.ApprovalTarget).ToArray()), Array.Empty<McpFileApprovalTarget>(), false);
        if (await session.ApproveAsync(request, cancellation).ConfigureAwait(false) != McpFileApprovalDecision.AllowOnce)
            throw new McpFileFault("confirmation_required", "Deletion or overwrite requires separate one-time confirmation in the launcher.");
    }

    private static string GetString(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null ? text : throw InvalidArguments();

    private static byte[] Encode(string text)
    {
        try
        {
            if (text.Length <= MaxTextBytes && Utf8.GetByteCount(text) <= MaxTextBytes) return Utf8.GetBytes(text);
        }
        catch (EncoderFallbackException) { throw new McpFileFault("invalid_utf8", "The text is not valid Unicode."); }
        throw new McpFileFault("size_limit", $"UTF-8 text must be at most {MaxTextBytes} bytes.");
    }

    private static string TemporaryName() => $".mcp-file-{Guid.NewGuid():N}";
    private static McpFileFault InvalidArguments() => new("invalid_arguments", "Supply only the documented string arguments for this operation.");

    private static McpToolResult Success(McpFileOperation operation, JsonObject? result = null)
    {
        result ??= new JsonObject();
        result["ok"] = true;
        result["operation"] = operation.ToString();
        return McpToolResult.Ok(result);
    }

    private static McpFileApprovalTarget ApprovalTarget(McpLocalPath path, bool list, McpFileTargetRole role) =>
        new(path.Value, list ? path.Value : path.Parent, role);

    private sealed class BoundPath : IDisposable
    {
        private readonly Chain _chain;
        internal McpLocalPath Path { get; }
        internal McpFileApprovalTarget ApprovalTarget { get; }
        internal Node Directory => _chain.Directory;
        internal string Identity => Directory.Canonical + "\\" + Path.Leaf;

        internal BoundPath(McpLocalPath path, bool list, McpFileApprovalTarget approvalTarget)
        {
            Path = path;
            ApprovalTarget = approvalTarget;
            _chain = new Chain(path, path.Parts.Length - (list ? 0 : 1));
        }

        internal McpFileGrant Grant(McpFileOperation operation) => new(operation, ApprovalTarget.Role,
            ApprovalTarget.ScopeDirectory.ToUpperInvariant(), Directory.Canonical.ToUpperInvariant(), Directory.Id, Directory.Created);
        public void Dispose() => _chain.Dispose();
    }
}
