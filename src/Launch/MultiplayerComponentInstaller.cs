using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum MultiplayerInstallFailure
{
    InvalidPackage, WrongBuild, UnsafePath, Conflict, RollbackFailed, DownloadFailed, Busy, FileAccess
}

internal sealed class MultiplayerInstallException(MultiplayerInstallFailure failure) : IOException(failure.ToString())
{
    internal MultiplayerInstallFailure Failure { get; } = failure;
}

internal static class MultiplayerComponentInstaller
{
    private const string DownloadUrl = "https://fastermp.app/downloads/sixm-mod-p11.zip";
    private const int MaxArchive = 32 * 1024 * 1024;
    private const int MaxBinary = 64 * 1024 * 1024;
    private const string Client = "sixm.dll", Host = "sixm_host.dll";

    // No archive-provided path is ever used as an output path. A null source chooses the pinned online build.
    internal static Task<int> InstallAsync(string gameDirectory, string? archivePath, int? requiredBuild,
        CancellationToken cancellationToken, Func<Action, Task>? commit = null) => Task.Run(async () =>
    {
        try
        {
            if (requiredBuild is not (null or 214 or 215) || archivePath is null && requiredBuild == 214)
                throw new MultiplayerInstallException(MultiplayerInstallFailure.WrongBuild);

            var root = CheckRoot(gameDirectory);
            var mods = Path.Combine(root, "mods");
            CheckDirectory(mods);
            using var gate = Lock(root);
            using Stream source = archivePath is null
                ? await DownloadAsync(cancellationToken).ConfigureAwait(false)
                : OpenArchive(archivePath);

            int build = MultiplayerComponentHashes.IdentifyArchive(await HashAsync(source, cancellationToken));
            if (build == 0 || archivePath is null && build != 215)
                throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);
            if (requiredBuild is not null && build != requiredBuild)
                throw new MultiplayerInstallException(MultiplayerInstallFailure.WrongBuild);

            source.Position = 0;
            using var zip = new ZipArchive(source, ZipArchiveMode.Read);
            string stage = Path.Combine(root, ".launcher-sixm-" + Guid.NewGuid().ToString("N"));
            CheckDirectory(root);
            Directory.CreateDirectory(stage);
            CheckDirectory(stage);
            try
            {
                await ExtractAsync(zip, stage, Client, cancellationToken);
                await ExtractAsync(zip, stage, Host, cancellationToken);
                if (await InspectPairAsync(stage, cancellationToken) != build)
                    throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);

                CheckDirectory(mods);
                Directory.CreateDirectory(mods);
                CheckDirectory(mods);
                int current = await InspectPairAsync(mods, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (current != build)
                {
                    void Apply() => Publish(mods, stage, current != 0);
                    if (commit == null) Apply();
                    else await commit(Apply);
                }
                return build;
            }
            finally
            {
                // Keep previous builds and any failed recovery evidence. Never recursively remove a directory.
                TryCleanup(stage);
            }
        }
        catch (MultiplayerInstallException) { throw; }
        catch (InvalidDataException) { throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new MultiplayerInstallException(MultiplayerInstallFailure.FileAccess);
        }
    }, cancellationToken);

    private static async Task<MemoryStream> DownloadAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var response = await LauncherHttpAccess.PackageClient.GetAsync(DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxArchive)
                throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[81920];
            var result = new MemoryStream();
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (result.Length + read > MaxArchive)
                    throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);
                result.Write(buffer, 0, read);
            }
            result.Position = 0;
            return result;
        }
        catch (MultiplayerInstallException) { throw; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            throw new MultiplayerInstallException(MultiplayerInstallFailure.DownloadFailed);
        }
    }

    private static FileStream OpenArchive(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !IsRegular(path) || new FileInfo(path).Length > MaxArchive)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);
        return File.OpenRead(path);
    }

    private static async Task ExtractAsync(ZipArchive zip, string directory, string name, CancellationToken token)
    {
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length is <= 0 or > MaxBinary)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.InvalidPackage);
        using var source = entry.Open();
        using var destination = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, token);
    }

    private static async Task<string> HashAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, token));

    internal static async Task<int> InspectPairAsync(string directory, CancellationToken token)
    {
        string client = Path.Combine(directory, Client), host = Path.Combine(directory, Host);
        bool hasClient = IsRegular(client), hasHost = IsRegular(host);
        if (!hasClient && !hasHost)
            return 0;
        if (!hasClient || !hasHost || new FileInfo(client).Length > MaxBinary || new FileInfo(host).Length > MaxBinary)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.Conflict);
        using var first = File.OpenRead(client);
        using var second = File.OpenRead(host);
        var build = MultiplayerComponentHashes.Identify(await HashAsync(first, token), await HashAsync(second, token));
        return build != 0 ? build : throw new MultiplayerInstallException(MultiplayerInstallFailure.Conflict);
    }

    // Commit is short and non-cancellable. File.Move never overwrites a late arrival.
    internal static void Publish(string mods, string stage, bool replace)
    {
        CheckDirectory(mods);
        CheckDirectory(stage);
        var moved = new Stack<(string From, string To)>(4);
        void Move(string from, string to)
        {
            File.Move(from, to);
            moved.Push((from, to));
        }
        try
        {
            if (replace)
            {
                Move(Path.Combine(mods, Client), Path.Combine(stage, Client + ".bak"));
                Move(Path.Combine(mods, Host), Path.Combine(stage, Host + ".bak"));
            }
            Move(Path.Combine(stage, Client), Path.Combine(mods, Client));
            Move(Path.Combine(stage, Host), Path.Combine(mods, Host));
        }
        catch
        {
            bool failed = false;
            while (moved.TryPop(out var item))
            {
                try { File.Move(item.To, item.From); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
            }
            if (failed)
                throw new MultiplayerInstallException(MultiplayerInstallFailure.RollbackFailed);
            throw;
        }
    }

    private static string CheckRoot(string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new MultiplayerInstallException(MultiplayerInstallFailure.UnsafePath);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(full) || Path.GetPathRoot(full) == full)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.UnsafePath);
        CheckDirectory(full);
        return full;
    }

    private static void CheckDirectory(string path)
    {
        for (DirectoryInfo? folder = new(path); folder is not null; folder = folder.Parent)
        {
            if (folder.LinkTarget is not null || folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                File.Exists(folder.FullName))
                throw new MultiplayerInstallException(MultiplayerInstallFailure.UnsafePath);
        }
    }

    private static bool IsRegular(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || Directory.Exists(path) ||
            file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new MultiplayerInstallException(MultiplayerInstallFailure.UnsafePath);
        return file.Exists;
    }

    private static FileStream Lock(string root)
    {
        string path = Path.Combine(root, ".launcher-sixm.lock");
        try
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new MultiplayerInstallException(MultiplayerInstallFailure.Busy);
        }
    }

    private static void TryCleanup(string stage)
    {
        try
        {
            CheckDirectory(stage);
            File.Delete(Path.Combine(stage, Client));
            File.Delete(Path.Combine(stage, Host));
            if (!Directory.EnumerateFileSystemEntries(stage).Any()) Directory.Delete(stage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
