using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum ModDeploymentStage { Staging, Validation, Publishing, Registration, Registered }
internal enum ModCompensation { None, Restored, Incomplete }
internal enum ModSnapshotState { NotRequested, Available, Unavailable }

internal sealed record ModDeploymentResult(
    ModDeploymentStage Stage,
    ModCompensation Compensation = ModCompensation.None,
    ModSnapshotState Snapshot = ModSnapshotState.NotRequested,
    string? RecoveryDirectory = null,
    bool ConfigurationWarning = false);

internal static partial class LauncherWorkshopStore
{
    // Keep network/cache leases outside the repository lock. Each operation owns
    // one package, including any supplemental downloads, until its last target.
    private sealed class PackageStage : IDisposable
    {
        private string? _root;
        internal string Root => _root ??= CreateStage();
        internal string Package => Path.Combine(Root, "package.zip");

        private FileStream? _reader;

        // Deny writes and replacement while waiting for the repository lock.
        internal void Pin() => _reader = File.OpenRead(Package);

        internal async Task<(bool Ok, string Error, string Sha256)> DownloadAsync(
            WorkshopItem item, Uri uri, IProgress<double>? progress, CancellationToken cancellation,
            HttpClient? client, string language)
        {
            try
            {
                var result = await DownloadItemAsync(item, uri, Package, progress, cancellation, client, language)
                    .ConfigureAwait(false);
                if (!result.Ok || item.Kind.Equals("plugin", StringComparison.OrdinalIgnoreCase)) return result;
                await AppendLeonidaSubAsync(item, Package, progress, cancellation, client, language).ConfigureAwait(false);
                Pin();
                return result;
            }
            catch (Exception error) when (item.Kind == "mod" &&
                error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException)
            {
                return (false, error.Message, "");
            }
        }

        internal static string FileName(WorkshopItem item, Uri uri)
        {
            string name = Path.GetFileName(uri.AbsolutePath);
            return item.PackageHosting.Length == 0 && !string.IsNullOrWhiteSpace(name) &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                ? name : LauncherPaths.SafeSegment(item.Id) + ".zip";
        }

        internal static string CreateStage()
        {
            string path = Path.Combine(LauncherPaths.CacheDir, "workshop-staging", Guid.NewGuid().ToString("N"));
            if (LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, path) || Occupied(path))
                throw new IOException("Unsafe workshop staging directory.");
            return Directory.CreateDirectory(path).FullName;
        }

        public void Dispose()
        {
            _reader?.Dispose();
            if (_root != null) LauncherPaths.DeleteTree(_root);
        }
    }

    private static string OperationBusy(string language) => Loc(language,
        "启动或安装操作正在进行，请稍后再试。", "啟動或安裝操作正在進行，請稍後再試。",
        "A launch or installation is in progress. Try again later.",
        "起動またはインストール中です。しばらくしてから再試行してください。");

    internal static bool CurrentDeploymentTarget(ModTargetBuild target)
    {
        // Standalone destination resolvers have no selected build.
        if (target.Version.Length == 0 && target.BuildId.Length == 0 && target.FileName.Length == 0) return true;
        var live = LauncherInstalledBuilds.Find(target.Repo, target.Version, target.BuildId);
        return live != null && LauncherWorkshopRegistry.SameNormalizedPath(live.Directory, target.Directory) &&
            live.FileName.Equals(target.FileName, StringComparison.OrdinalIgnoreCase) &&
            LauncherPaths.TryResolveFileInside(live.Directory, live.FileName, out _);
    }

    // The outer operation spans network waits. Never infer lease ownership
    // from IsBusy, which may describe a different launch or update.
    private static async Task<WorkshopOperationResult> PublishModAsync(ModTargetBuild target,
        CancellationToken cancellation, string language, Func<WorkshopOperationResult> publish)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var acquire = AcquireRepoWriteLock;
            using var lease = acquire == null ? null :
                await acquire(target.Repo, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (acquire != null && !CurrentDeploymentTarget(target))
                    return RepairChanged(language) with { Deployment = new(ModDeploymentStage.Validation) };
                var result = publish();
                return result.Deployment != null ? result : result with
                {
                    Deployment = new(result.Ok ? ModDeploymentStage.Registered : ModDeploymentStage.Validation)
                };
            }
        }
        catch (Exception error) when (InventoryError(error))
        {
            return new(false, error.Message) { Deployment = new(ModDeploymentStage.Validation) };
        }
    }

    private static string DeploymentWarning(string language, ModDeploymentResult result)
    {
        string warning = result.Snapshot == ModSnapshotState.Unavailable ? Loc(language,
            "本次更新没有可用的回滚点。", "本次更新沒有可用的回滾點。",
            "No rollback snapshot is available for this update.", "今回の更新には復元用のバックアップがありません。") : "";
        if (result.ConfigurationWarning)
            warning += " " + Loc(language, "部分个人配置未能应用。", "部分個人設定未能套用。",
                "Some personal settings could not be applied.", "一部の個人設定を適用できませんでした。");
        return warning.Trim();
    }

    // The atomic ledger replacement is the commit point. Until then we own
    // only the files we created and the originals we moved out of the way.
    private sealed class ModPublication(string root, string stage)
    {
        private readonly List<(string Original, string Backup)> _backups = [];
        private readonly List<(string Path, string Hash)> _created = [];
        private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
        internal ModDeploymentStage Stage { get; private set; } = ModDeploymentStage.Validation;
        internal ModCompensation Compensation { get; private set; }

        internal void Backup(IEnumerable<string> owned)
        {
            Stage = ModDeploymentStage.Publishing;
            foreach (string path in owned)
            {
                if (!LauncherPaths.TryResolveFileInside(root, path, out _))
                    throw new InvalidDataException("Mod file changed before backup.");
                string backup = Path.Combine(stage, $"prior-{_backups.Count}");
                File.Move(path, backup);
                _backups.Add((path, backup));
            }
        }

        internal void Create(string source, string destination, string digest)
        {
            string parent = Path.GetDirectoryName(destination)!;
            if (LauncherPaths.HasReparsePoint(root, parent))
                throw new InvalidDataException("Mod destination changed during installation.");
            for (var dir = parent; dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                _directories.Add(dir);
            Directory.CreateDirectory(parent);
            // Copy on the destination volume, then publish without replacement.
            // A short write must never leave a partial file in the live slot.
            string pending = Path.Combine(parent, $".vi-{Guid.NewGuid():N}.tmp");
            using var input = File.OpenRead(source);
            var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output) input.CopyTo(output);
                File.Move(pending, destination, overwrite: false);
                _created.Add((destination, digest));
            }
            catch
            {
                File.Delete(pending);
                throw;
            }
        }

        internal void Register(LauncherWorkshopRegistry registry, List<WorkshopInstalledRecord> records,
            WorkshopInstalledRecord? previous, WorkshopInstalledRecord next)
        {
            Stage = ModDeploymentStage.Registration;
            if (previous != null) records.Remove(previous);
            records.Add(next);
            registry.Save(records);
            Stage = ModDeploymentStage.Registered;
        }

        internal void Prune()
        {
            foreach (var (original, _) in _backups)
                if (!File.Exists(original)) PruneEmptyParents(Path.GetDirectoryName(original), root);
        }

        internal void Finish()
        {
            if (Stage is ModDeploymentStage.Publishing or ModDeploymentStage.Registration)
            {
                Compensation = ModCompensation.Restored;
                foreach (var (file, digest) in _created)
                {
                    try
                    {
                        if (!Occupied(file)) continue;
                        if (LauncherPaths.TryResolveFileInside(root, file, out _) &&
                            ComputeFileSha256(file).Equals(digest, StringComparison.OrdinalIgnoreCase))
                            File.Delete(file);
                        else Compensation = ModCompensation.Incomplete;
                    }
                    catch (Exception error) when (InventoryError(error)) { Compensation = ModCompensation.Incomplete; }
                }
                foreach (string dir in _directories.OrderByDescending(d => d.Length))
                {
                    try
                    {
                        if (!LauncherPaths.HasReparsePoint(root, dir) && Directory.Exists(dir))
                            Directory.Delete(dir, recursive: false);
                    }
                    catch (Exception error) when (InventoryError(error)) { Compensation = ModCompensation.Incomplete; }
                }
                foreach (var (original, backup) in _backups)
                {
                    try
                    {
                        string parent = Path.GetDirectoryName(original)!;
                        if (LauncherPaths.HasReparsePoint(root, parent))
                            throw new IOException("Mod destination changed during recovery.");
                        Directory.CreateDirectory(parent);
                        File.Move(backup, original, overwrite: false);
                    }
                    catch (Exception error) when (InventoryError(error)) { Compensation = ModCompensation.Incomplete; }
                }
            }
            if (Compensation == ModCompensation.Incomplete)
                LauncherLog.Write("workshop", $"Mod rollback incomplete, retained staged backups at {stage}");
            else if (stage.Length > 0) LauncherPaths.DeleteTree(stage);
        }
    }
}
