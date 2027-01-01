using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>复制和导出共用同一份脱敏快照。不读取、不改写原始日志，也不上传。</summary>
internal sealed class LauncherLogShare
{
    internal string Text { get; }

    internal LauncherLogShare(string transcript, string dataDirectory, string gameDirectory)
    {
        Text = LauncherCrashReporter.Redact(transcript, [dataDirectory, gameDirectory]);
    }

    internal string Export(string directory, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string name = $"launcher-export-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.txt";
        string destination = Path.Combine(directory, name);
        string staging = destination + ".tmp";
        // 只清理自己独占创建的暂存文件。即使用户连续导出，也不覆盖之前的副本。
        var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                writer.Write(Text);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staging, destination);
            return destination;
        }
        catch
        {
            try { File.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
