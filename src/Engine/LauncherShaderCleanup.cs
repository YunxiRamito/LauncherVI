using System.IO;
using static LauncherVI.Engine.LauncherPipelineWarmup;

namespace LauncherVI.Engine;

/// <summary>Manual cleanup never removes the cache root: it may be a user-selected shared folder.</summary>
internal static class LauncherShaderCleanup
{
    internal readonly record struct Result(long Bytes, int Files, int Failed);

    internal static Result Clear(string directory, bool larp, params string[] protectedPaths)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.Split('/', '\\').Any(segment => segment is "." or ".."))
            throw new InvalidOperationException();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var folder = new DirectoryInfo(root);
        if (folder.Parent is null || root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException();

        foreach (string path in protectedPaths.Where(Path.IsPathFullyQualified))
            if (LauncherPaths.IsInside(root, path))
                throw new InvalidOperationException();

        // Preflight every target before deleting anything. Never follow a junction or symlink.
        for (DirectoryInfo? parent = folder; parent is not null; parent = parent.Parent)
        {
            try { CheckLink(parent); }
            catch (DirectoryNotFoundException) { return default; }
            catch (FileNotFoundException) { return default; }
        }

        var targets = new List<FileSystemInfo>();
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            string name = entry.Name.ToLowerInvariant();
            if (entry is DirectoryInfo subdir)
            {
                if (name == "shaders" || (larp && (name == LarpBlobsDir || name.StartsWith(LarpBlobsDir + "-", StringComparison.Ordinal))))
                    CollectCache(subdir, name != "shaders");
                else if (name == "pipelines")
                {
                    CheckLink(subdir);
                    foreach (var file in subdir.EnumerateFiles())
                        if (file.Name.ToLowerInvariant() is LibraryFile or DoneFile)
                            AddFile(file);
                }
            }
            else if (name is ShaderIncompleteMarker or PipelineIncompleteMarker || (larp && name == LarpWarmManifestFile))
                AddFile(entry);
        }

        long bytes = 0;
        int files = 0, failed = 0;
        foreach (var target in targets)
        {
            try
            {
                long size = target is FileInfo file ? file.Length : 0;
                target.Delete(); // Children first; non-recursive deletion fails if new files appeared.
                if (target is FileInfo) { files++; bytes += size; }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }
        return new Result(bytes, files, failed);

        void AddFile(FileSystemInfo item)
        {
            CheckLink(item);
            targets.Add(item);
        }

        // A custom cache may also contain source files. Keep their parent directories intact.
        bool CollectCache(DirectoryInfo child, bool blobs)
        {
            CheckLink(child);
            bool removable = true;
            foreach (var nested in child.EnumerateFileSystemInfos())
            {
                if (nested is DirectoryInfo subdir)
                {
                    removable &= CollectCache(subdir, blobs);
                    continue;
                }
                string extension = nested.Extension.ToLowerInvariant();
                bool compiled = blobs
                    ? extension is ".blob" or ".bin" or ".pso"
                    : extension is ".dxil" or ".dxbc" or ".spv" or ".bin" or ".cache" or ".cso";
                if (compiled)
                    AddFile(nested);
                else
                    removable = false;
            }
            if (removable)
                targets.Add(child);
            return removable;
        }

        static void CheckLink(FileSystemInfo item)
        {
            if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException();
        }
    }
}
