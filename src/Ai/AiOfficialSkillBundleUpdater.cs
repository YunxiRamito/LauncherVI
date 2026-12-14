using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

internal sealed record AiSkillBundleStatus(string? Version, string? Sha256, DateTimeOffset? CheckedAt, bool IsUpdating, string? Error)
{
    internal static AiSkillBundleStatus Empty => new(null, null, null, false, null);
}

internal static class AiOfficialSkillBundleUpdater
{
    private const int MaxBundleBytes = 1_048_576;
    private const int MaxSkillBytes = AiLocalCapabilities.MaxSkillBytes;
    private const int MaxSkillCount = AiLocalCapabilities.MaxSkillCount;
    private const string StateFileName = "ai-skill-bundle.json";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static AiSkillBundleStatus _status = ReadStatus();

    internal static AiSkillBundleStatus Status => _status;

    internal static string CachedSkillsRoot => Path.Combine(LauncherPaths.DataDir, "ai-skill-cache", "current", ".agents", "skills");

    internal static async Task<AiSkillBundleStatus> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _status = _status with { IsUpdating = true, Error = null };
            string? currentEtag = Directory.Exists(CachedSkillsRoot) ? ReadStateEtag() : null;
            var (manifest, etag) = await AiProtocolClient.GetOfficialSkillManifestAsync(currentEtag, ct).ConfigureAwait(false);
            if (manifest is null)
            {
                _status = _status with { IsUpdating = false, CheckedAt = DateTimeOffset.UtcNow };
                AiLocalCapabilities.ReloadFromCachedSkills();
                return _status;
            }
            ValidateManifest(manifest);
            if (string.Equals(manifest.Version, _status.Version, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(manifest.Sha256, _status.Sha256, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(CachedSkillsRoot) && HasExpectedSkillFiles(manifest))
            {
                WriteState(manifest, etag);
                _status = new(manifest.Version, manifest.Sha256, DateTimeOffset.UtcNow, false, null);
                AiLocalCapabilities.ReloadFromCachedSkills();
                return _status;
            }

            byte[] zip = await AiProtocolClient.DownloadOfficialSkillBundleAsync(manifest, ct).ConfigureAwait(false);
            string hash = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(manifest.Sha256.ToLowerInvariant())))
                throw new InvalidDataException("Skill bundle hash does not match its manifest.");
            InstallBundle(manifest, zip, ct);
            WriteState(manifest, etag);
            AiLocalCapabilities.ReloadFromCachedSkills();
            _status = new(manifest.Version, manifest.Sha256, DateTimeOffset.UtcNow, false, null);
            return _status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _status = _status with { IsUpdating = false };
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _status = _status with { IsUpdating = false, CheckedAt = DateTimeOffset.UtcNow, Error = "skill_update_failed" };
            return _status;
        }
        finally { Gate.Release(); }
    }

    private static void ValidateManifest(AiProtocolClient.AiSkillBundleManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || !string.Equals(manifest.BundleId, "launcher-vi-skills", StringComparison.Ordinal) ||
            manifest.Size is <= 0 or > MaxBundleBytes || manifest.Version.Length is < 4 or > 64 ||
            manifest.Sha256.Length != 64 || manifest.Sha256.Any(c => !Uri.IsHexDigit(c)) ||
            manifest.Skills.Count is < 1 or > MaxSkillCount)
            throw new InvalidDataException("Skill manifest is invalid.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var skill in manifest.Skills)
        {
            if (!ids.Add(skill.Id) || skill.Id.Length is < 1 or > 80 ||
                skill.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
                !string.Equals(skill.Path, $".agents/skills/{skill.Id}/SKILL.md", StringComparison.Ordinal))
                throw new InvalidDataException("Skill manifest contains an invalid entry.");
        }
    }

    private static bool HasExpectedSkillFiles(AiProtocolClient.AiSkillBundleManifest manifest)
    {
        try
        {
            string currentRoot = Path.Combine(LauncherPaths.DataDir, "ai-skill-cache", "current");
            return manifest.Skills.All(skill =>
            {
                string path = Path.GetFullPath(Path.Combine(currentRoot, skill.Path.Replace('/', Path.DirectorySeparatorChar)));
                return File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaxSkillBytes;
            });
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void InstallBundle(AiProtocolClient.AiSkillBundleManifest manifest, byte[] zipBytes, CancellationToken ct)
    {
        string root = Path.Combine(LauncherPaths.DataDir, "ai-skill-cache");
        string staging = Path.Combine(root, "staging-" + Guid.NewGuid().ToString("N"));
        string current = Path.Combine(root, "current");
        try
        {
            Directory.CreateDirectory(staging);
            using var archive = new ZipArchive(new MemoryStream(zipBytes, writable: false), ZipArchiveMode.Read);
            var expected = manifest.Skills.ToDictionary(skill => skill.Path, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (archive.Entries.Count != expected.Count)
                throw new InvalidDataException("Skill bundle entry count does not match its manifest.");
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!expected.ContainsKey(entry.FullName) || !seen.Add(entry.FullName) || entry.Length is <= 0 or > MaxSkillBytes)
                    throw new InvalidDataException("Skill bundle contains an unexpected entry.");
                string destination = Path.GetFullPath(Path.Combine(staging, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(Path.GetFullPath(staging) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Skill bundle path escapes staging.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using Stream input = entry.Open();
                using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                // Bound actual decompressed bytes even if an entry misstates its length.
                byte[] bytes = new byte[(int)entry.Length];
                input.ReadExactly(bytes);
                if (input.ReadByte() != -1)
                    throw new InvalidDataException("Skill bundle entry exceeds its declared size.");
                output.Write(bytes);
            }
            if (seen.Count != expected.Count)
                throw new InvalidDataException("Skill bundle is missing an expected entry.");
            Directory.CreateDirectory(root);
            string backup = current + ".old-" + Guid.NewGuid().ToString("N");
            bool movedCurrent = false;
            try
            {
                if (Directory.Exists(current)) { Directory.Move(current, backup); movedCurrent = true; }
                Directory.Move(staging, current);
            }
            catch
            {
                if (movedCurrent && !Directory.Exists(current) && Directory.Exists(backup)) Directory.Move(backup, current);
                throw;
            }
            if (movedCurrent && Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static string? ReadStateEtag()
    {
        try
        {
            string path = Path.Combine(LauncherPaths.DataDir, StateFileName);
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("etag", out var etag) ? etag.GetString() : null;
        }
        catch { return null; }
    }

    private static AiSkillBundleStatus ReadStatus()
    {
        try
        {
            string path = Path.Combine(LauncherPaths.DataDir, StateFileName);
            if (!File.Exists(path)) return AiSkillBundleStatus.Empty;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            string? version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            string? sha = doc.RootElement.TryGetProperty("sha256", out var h) ? h.GetString() : null;
            return new(version, sha, null, false, null);
        }
        catch { return AiSkillBundleStatus.Empty; }
    }

    private static void WriteState(AiProtocolClient.AiSkillBundleManifest manifest, string? etag)
    {
        string path = Path.Combine(LauncherPaths.DataDir, StateFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var state = new JsonObject
        {
            ["version"] = manifest.Version,
            ["sha256"] = manifest.Sha256,
            ["etag"] = etag,
            ["checkedAt"] = DateTimeOffset.UtcNow.ToString("O")
        };
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, state.ToJsonString(), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}
