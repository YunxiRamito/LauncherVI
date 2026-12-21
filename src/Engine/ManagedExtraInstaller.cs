using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

internal enum ManagedExtraResult { Failed, Changed, AlreadyInstalled, Installed, MirrorQuota }

internal sealed record ManagedExtraPlan(
    string Repo, string Version, string ExtraId, string Target, string Identity, string InstalledState,
    IReadOnlyList<RepositoryExtras.RequiredFile> Manifest)
{
    internal IReadOnlyList<string> Files => Manifest.Select(item => item.File.FileName).ToArray();
}

/// <summary>
/// Only a local catalog can supply the content and destinations. The host owns the port operation
/// lock, obtains consent for one plan, and resolves the selected installation again on the UI thread.
/// </summary>
internal static class ManagedExtraInstaller
{
    private const int MaxDllBytes = 32 * 1024 * 1024;
    private static readonly HashSet<string> RuntimeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll"
    };

    internal static ManagedExtraPlan? Plan(InstalledPort installed, RepositoryVersion version,
        VersionContractContext context, string extraId)
    {
        if (extraId != "mingw-runtime" || version.Retired || version.InvalidRequiredExtras
            || installed.Source != "repository" || installed.Repo.Length == 0
            || version.Name.Length == 0 || installed.Version != version.Name
            || installed.PortDir != context.InstallDir || !Path.IsPathFullyQualified(installed.PortDir)
            || installed.PortDir.StartsWith(@"\\", StringComparison.Ordinal)
            || installed.Exe != Path.GetFileName(installed.Exe) || installed.Exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !installed.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || version.ContractSource is not { } contract
            || !string.Equals(contract.Repository["repo"]?.ToString(), installed.Repo, StringComparison.OrdinalIgnoreCase)
            || contract.Version["name"]?.ToString() != version.Name
            || contract.Version["extras"] is not JsonArray declared)
            return null;

        // The ordinary optional-component parser skips unusable rows. Here any omitted file
        // or ambiguous declaration invalidates the complete request, including legacy catalogs.
        var declarations = declared.OfType<JsonObject>().Where(item => string.Equals(
            item["id"]?.ToString().Trim(), extraId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var matches = version.Extras.Where(item => item.Id.Equals(extraId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (declarations.Length != 1 || declarations[0]["command"] is not (null or JsonArray { Count: 0 })
            || declarations[0]["source"] is not JsonObject raw
            || raw["files"] is not JsonArray files || files.Count != RuntimeFiles.Count
            || !string.IsNullOrEmpty(raw["dir"]?.ToString())
            || matches.Length != 1 || matches[0] is not { IsMod: false, Target: "{installDir}", Command.Count: 0,
                Source: { Kind: "files", Dir.Length: 0, Url.Length: 0 } source } extra
            || source.Files.Count != RuntimeFiles.Count || !RuntimeFiles.SetEquals(source.Files.Select(file => file.FileName))
            || source.Files.Any(file => file.Dir.Length != 0 || file.SizeBytes is <= 0 or > MaxDllBytes
                || !Uri.TryCreate(file.Url, UriKind.Absolute, out var url) || !url.IsDefaultPort
                || url.Scheme != "https" || url.Host != "dl.ramirinko.top" || url.UserInfo.Length != 0
                || url.Fragment.Length != 0 || url.Query.Length != 0
                || Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath)) != file.FileName))
            return null;

        try
        {
            string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed.PortDir));
            if (!SafeDirectory(target)
                || !RepositoryExtras.RequiredPathExists(Path.Combine(target, installed.Exe), false))
                return null;
            var manifest = RepositoryExtras.RequiredManifest(extra, target, target, default);
            var binding = new
            {
                installed.Repo, installed.Version, installed.Exe, installed.DeployedAt, target,
                Contract = contract.Version, Files = manifest.Select(row => new { row.Path, row.Hash, row.File.Url, row.File.SizeBytes })
            };
            string identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(binding)));
            return new(installed.Repo, version.Name, extra.Id, target, identity,
                RepositoryExtras.InstalledState(extra, target), manifest.AsReadOnly());
        }
        catch (Exception ex) when (RepositoryExtras.IsFileCheckError(ex)) { return null; }
    }

    private static bool SafeDirectory(string target)
    {
        var directory = new DirectoryInfo(target);
        if (directory.Parent is null) return false;
        for (; directory is not null; directory = directory.Parent)
            if (!RepositoryExtras.RequiredPathExists(directory.FullName, true)) return false;
        return true;
    }

    internal static Task<ManagedExtraResult> InstallAsync(ManagedExtraPlan approved, Func<ManagedExtraPlan?> current,
        CancellationToken token) => InstallAsync(approved, current, token, static async (file, path, ct) =>
        {
            using var package = await DownloadPackageCache.AcquireAsync(file.Sha256, ct).ConfigureAwait(false);
            if (package != null && await package.RestoreAsync(path, file.SizeBytes, ct).ConfigureAwait(false)) return;
            await RepositoryExtras.DownloadRoutedAsync(file.Url, path, file.SizeBytes, file.SizeBytes, null, ct, file.Sha256)
                .ConfigureAwait(false);
            if (package != null) await package.StoreAsync(path, file.SizeBytes, ct).ConfigureAwait(false);
        });

    private sealed record Change(RepositoryExtras.RequiredFile Entry, string Temp, string? Original)
    {
        internal string Backup => Temp + ".bak";
    }

    internal static async Task<ManagedExtraResult> InstallAsync(ManagedExtraPlan approved,
        Func<ManagedExtraPlan?> current, CancellationToken token,
        Func<RepositoryExtraFile, string, CancellationToken, Task> download)
    {
        using var online = new OnlineOperation(OnlineFeature.Dependencies, token);
        token.ThrowIfCancellationRequested();
        var plan = current();
        token.ThrowIfCancellationRequested();
        if (plan is null || plan.Identity != approved.Identity) return ManagedExtraResult.Changed;

        var pending = new List<Change>();
        try
        {
            // Keep the caller's synchronization context at this boundary. All file I/O runs
            // off the UI thread, but current() must see the live UI selection after staging.
            bool staged = await Task.Run(async () =>
            {
                foreach (var entry in plan.Manifest)
                {
                    token.ThrowIfCancellationRequested();
                    string? original = await HashAsync(plan.Target, entry.Path, token);
                    if (original == entry.Hash) continue;
                    string temp = Path.Combine(plan.Target, $".runtime-{Guid.NewGuid():N}.tmp");
                    pending.Add(new(entry, temp, original));
                    await download(entry.File, temp, token);
                    if (await HashAsync(plan.Target, temp, token) != entry.Hash
                        || new FileInfo(temp).Length != entry.File.SizeBytes) return false;
                }
                return true;
            }, token);
            token.ThrowIfCancellationRequested();
            if (!staged) return ManagedExtraResult.Failed;
            var latest = current();
            token.ThrowIfCancellationRequested();
            if (latest?.Identity != plan.Identity) return ManagedExtraResult.Changed;
            return await Task.Run(() => CommitAsync(plan, pending, token), token);
        }
        catch (RepositoryMirrorQuotaException)
        {
            token.ThrowIfCancellationRequested();
            return ManagedExtraResult.MirrorQuota;
        }
        catch (Exception ex) when (RepositoryExtras.IsFileCheckError(ex)
            || ex is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return ManagedExtraResult.Failed;
        }
        finally
        {
            foreach (var change in pending)
            {
                Cleanup(plan.Target, change.Temp);
                Cleanup(plan.Target, change.Temp + ".part");
            }
        }
    }

    private static async Task<string?> HashAsync(string target, string path, CancellationToken token)
    {
        if (!SafeDirectory(target)) throw new InvalidDataException();
        return RepositoryExtras.RequiredPathExists(path, false)
            ? await LauncherNet.Sha256Async(path, token).ConfigureAwait(false) : null;
    }

    private static async Task<ManagedExtraResult> CommitAsync(ManagedExtraPlan plan,
        List<Change> changes, CancellationToken token)
    {
        var written = new Stack<Change>();
        try
        {
            foreach (var change in changes)
            {
                if (await HashAsync(plan.Target, change.Entry.Path, token) != change.Original
                    || await HashAsync(plan.Target, change.Temp, token) != change.Entry.Hash)
                    return ManagedExtraResult.Changed;
                token.ThrowIfCancellationRequested();
                if (change.Original is null)
                    File.Move(change.Temp, change.Entry.Path);
                else
                    File.Replace(change.Temp, change.Entry.Path, change.Backup);
                written.Push(change);
            }
            foreach (var entry in plan.Manifest)
                if (await HashAsync(plan.Target, entry.Path, token) != entry.Hash)
                    return ManagedExtraResult.Failed;
            token.ThrowIfCancellationRequested();
            written.Clear();
            foreach (var change in changes)
                if (change.Original is not null) Cleanup(plan.Target, change.Backup);
            return changes.Count == 0 ? ManagedExtraResult.AlreadyInstalled : ManagedExtraResult.Installed;
        }
        finally
        {
            // Undo only our own writes. Never remove an unrecognized replacement or discard
            // the backup if another process prevented a safe restore.
            foreach (var change in written)
            {
                try
                {
                    if (await HashAsync(plan.Target, change.Entry.Path, default) != change.Entry.Hash) continue;
                    if (change.Original is null) File.Delete(change.Entry.Path);
                    else if (await HashAsync(plan.Target, change.Backup, default) == change.Original)
                        File.Move(change.Backup, change.Entry.Path, overwrite: true);
                }
                catch (Exception ex) when (RepositoryExtras.IsFileCheckError(ex)) { }
            }
        }
    }

    private static void Cleanup(string target, string path)
    {
        try
        {
            if (SafeDirectory(target) && RepositoryExtras.RequiredPathExists(path, false)) File.Delete(path);
        }
        catch (Exception ex) when (RepositoryExtras.IsFileCheckError(ex)) { }
    }
}
