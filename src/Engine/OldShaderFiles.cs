using System.IO;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal sealed record OldShaderSnapshot(string Root, int Files, long Bytes, string Fingerprint);

// Model arguments only select an entry from an existing plan. Never concatenate them into a path.
// Retain any version whose ordering cannot be proven, even if the legacy lexical sort would drop it.
internal static class OldShaderFiles
{
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    internal static string Eligibility(CacheCleanupPlan plan, string port, string version, string current,
        string selected, IEnumerable<string> registered, IEnumerable<string> protectedPaths, out VersionCacheDir? candidate)
    {
        candidate = null;
        if (!Same.Equals(plan.PortsRoot, LauncherPaths.DefaultPortsDir) || !McpLocalPath.SafeName(version))
            return "unknown_layout";
        if (Same.Equals(current, version) || Same.Equals(LauncherPaths.RepoSegment(selected), version) ||
            registered.Any(v => Same.Equals(LauncherPaths.RepoSegment(v), version))) return "current_or_registered";
        if (plan.IsKept(port, version)) return "protected_or_latest";
        var match = plan.Removable.Where(v => Same.Equals(v.PortName, port) && Same.Equals(v.Version, version)).Take(2).ToArray();
        if (match.Length != 1 || !LauncherDataCleanup.IsSafeToDelete(plan, match[0].CacheDir, port, version, out _))
            return "no_exact_cache";
        if (!Parse(version, out var old) || !Parse(current, out var active) || old >= active)
            return "not_proven_older";
        string root = match[0].CacheDir;
        if (protectedPaths.Where(Path.IsPathFullyQualified).Any(p =>
            LauncherPaths.IsInside(p, root) || LauncherPaths.IsInside(root, p))) return "protected_path";
        candidate = match[0];
        return "available";

        static bool Parse(string value, out Version? parsed)
        {
            if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
            parsed = null;
            if (!value.All(c => char.IsAsciiDigit(c) || c == '.')) return false;
            if (!Version.TryParse(value, out var version)) return false;
            parsed = new Version(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
            return true;
        }
    }

    internal static OldShaderSnapshot Preview(VersionCacheDir item, bool larp, CancellationToken ct) =>
        Inspect(item.CacheDir, larp, null, ct);

    internal static (string Status, int Files, long Bytes) Clear(VersionCacheDir item, bool larp,
        OldShaderSnapshot approved, Func<bool> allowed, CancellationToken ct)
    {
        if (!Same.Equals(item.CacheDir, approved.Root) || approved.Files == 0 || !allowed())
            return ("target_changed", 0, 0);
        var pinned = new List<McpWindowsFiles.Node>();
        int files = 0;
        long bytes = 0;
        try
        {
            // Open all targets for delete before touching any file. An active writer, hard link,
            // reparse point, lost permission or changed file invalidates the entire confirmation.
            if (Inspect(item.CacheDir, larp, pinned, ct) != approved || !allowed()) return ("target_changed", 0, 0);
            foreach (var node in pinned)
            {
                if (ct.IsCancellationRequested || (files % 32 == 0 && !allowed()))
                    return (files == 0 ? "cancelled" : "partial", files, bytes);
                McpWindowsFiles.Delete(node);
                files++;
                bytes += node.Length;
            }
            return ("completed", files, bytes);
        }
        catch (McpFileFault e) { return (files == 0 ? e.Code : "partial", files, bytes); }
        finally { foreach (var node in pinned) node.Dispose(); }
    }

    private static OldShaderSnapshot Inspect(string root, bool larp, List<McpWindowsFiles.Node>? pinned, CancellationToken ct)
    {
        var path = McpLocalPath.Parse(root);
        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int remaining = 32_768, files = 0;
        long bytes = 0;
        Visit(chain.Directory, "", 0, blobs: false, inPipelines: false, parentDirName: null);
        return new(root, files, bytes, Convert.ToHexString(hash.GetHashAndReset()));

        void Stamp(McpWindowsFiles.Node node, string relative)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{relative}\0{node.Volume}:{node.Id}:{node.Created}:{node.Length}:{File.GetLastWriteTimeUtc(node.Handle).Ticks}\n"));
        }

        void Visit(McpWindowsFiles.Node dir, string prefix, int depth, bool blobs, bool inPipelines, string? parentDirName)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 12 || remaining <= 0) throw new McpFileFault("scan_limit", "Cache is too large.");
            Stamp(dir, prefix);
            var (names, truncated) = McpWindowsFiles.Enumerate(dir, remaining, ct);
            if (truncated) throw new McpFileFault("scan_limit", "Cache is too large.");
            remaining -= names.Count;
            foreach (string name in names.Order(Same))
            {
                if (name is "." or "..") continue;
                ct.ThrowIfCancellationRequested();
                if (!McpLocalPath.SafeName(name)) throw new McpFileFault("unsafe_path", "Unsupported file.");
                string relative = prefix + name;
                bool isBlobDir = larp && LauncherShaderCleanup.IsBlobDirectoryName(name);
                bool isPipelinesDir = larp && depth == 0 && Same.Equals(name, "pipelines");
                if (depth == 0 && !Same.Equals(name, "shaders") && !isBlobDir && !isPipelinesDir) continue;
                if (inPipelines && !isBlobDir && !LauncherPipelineWarmup.IsLarpWarmManifestFile(name)) continue;
                string extension = Path.GetExtension(name).ToLowerInvariant();
                bool compiled = depth > 0 && (inPipelines
                    ? LauncherPipelineWarmup.IsLarpWarmManifestFile(name)
                    : blobs
                        ? LauncherPipelineWarmup.IsCompiledBlobFileName(name, parentDirName, includeManifests: true)
                        : extension is ".dxil" or ".dxbc" or ".spv" or ".bin" or ".cache" or ".cso");
                var node = McpWindowsFiles.Open(dir, name, remove: compiled && pinned is not null)!;
                bool keep = false;
                try
                {
                    if (node.IsDirectory)
                    {
                        using var folder = McpWindowsFiles.Open(dir, name, directoryOnly: true)!;
                        bool nextBlobs = depth == 0 ? isBlobDir : (inPipelines ? isBlobDir : blobs);
                        Visit(folder, relative + "/", depth + 1, nextBlobs, inPipelines: isPipelinesDir, parentDirName: name);
                    }
                    else if (compiled)
                    {
                        Stamp(node, relative);
                        bytes += node.Length;
                        files++;
                        if (pinned is not null) { pinned.Add(node); keep = true; }
                    }
                }
                finally { if (!keep) node.Dispose(); }
            }
        }
    }
}
