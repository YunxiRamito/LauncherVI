using System.IO;
using System.Text.Json;

namespace LauncherVI.Engine;

/// <summary>
/// A durable intent, not a source of file paths or launch contracts. Retry always gets
/// the build from the catalog and verifies its bytes again under the repository lease.
/// A previous process's backup is retained for inspection, never replayed as code.
/// </summary>
internal sealed class RepositoryInstallIntent : IDisposable
{
    private sealed record Intent(int Schema, string Repo, string Version, string Build, string FileName,
        string Sha256, long Size, string? PreviousHash, string? PreviousStamp, string? Backup);

    private readonly string _path;
    private readonly FileStream _stream;

    private RepositoryInstallIntent(string path, FileStream stream)
    {
        _path = path;
        _stream = stream;
    }

    internal static RepositoryInstallIntent Begin(string root, InstalledBuild target, InstalledBuild? previous,
        string? backup, bool resume)
    {
        string path = Path.Combine(target.Directory, LauncherInstalledBuilds.PendingInstall);
        if (!LauncherPaths.TryResolveInside(root, path, out _) || LauncherPaths.HasReparsePoint(root, target.Directory))
            throw new IOException("安装记录目录无效。");
        var expected = new Intent(1, target.Repo, target.Version, target.BuildId, target.FileName,
            target.Sha256.ToUpperInvariant(), target.SizeBytes, previous?.Sha256, previous?.InstalledAt,
            backup == null ? null : Path.GetRelativePath(root, backup));
        if (!resume)
        {
            // Publish the intent in a single rename before touching the executable.
            string temp = path + "." + Guid.NewGuid().ToString("N");
            var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
            try
            {
                JsonSerializer.Serialize(writer, expected);
                writer.Flush(flushToDisk: true);
                File.Move(temp, path);
                return new(path, writer);
            }
            catch
            {
                writer.Dispose();
                File.Delete(temp);
                throw;
            }
        }

        if (!LauncherPaths.TryResolveFileInside(root, path, out _))
            throw new IOException("安装记录不是普通文件，请检查安装目录。");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
        try
        {
            if (stream.Length is 0 or > 65536) throw new InvalidDataException("安装记录长度无效。");
            var saved = JsonSerializer.Deserialize<Intent>(stream);
            // The process may have died after committing the new index but before
            // clearing the intent. Otherwise require the exact previous owner.
            bool committed = ReferenceEquals(previous, target);
            if (saved == null || saved with { Backup = null, PreviousHash = null, PreviousStamp = null }
                    != expected with { Backup = null, PreviousHash = null, PreviousStamp = null }
                || (!committed && (saved.PreviousHash != expected.PreviousHash ||
                    saved.PreviousStamp != expected.PreviousStamp)))
                throw new InvalidDataException("上次安装未完成且构建或登记已变化，请保留安装目录并核对原版本。");
            if (saved.Backup != null)
                LauncherLog.Write("repository", $"重试中断的安装，保留原暂存区。安装目录：{target.Directory}");
            return new(path, stream);
        }
        catch (Exception error)
        {
            stream.Dispose();
            if (error is JsonException) throw new InvalidDataException("安装记录损坏，已保留原文件。", error);
            throw;
        }
    }

    internal void Complete() => File.Delete(_path);
    public void Dispose() => _stream.Dispose();
}
