using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    private static readonly string ToolPath = Path.Combine(AppContext.BaseDirectory,
        "tools", "BetterRadio", "BetterRadio.VI.exe");

    // Presence is used only to decide whether to offer the integration in the UI.
    public static bool ToolPresent => File.Exists(ToolPath);

    private static bool LocalPath(string? path)
    {
        if (path is not { Length: > 3 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || path.AsSpan(3).IndexOfAny("/:*?\"<>|") >= 0 || path.Any(char.IsControl))
            return false;
        foreach (var part in path[3..].Split('\\'))
        {
            if (part.Length is 0 or > 255 || part[^1] is '.' or ' ') return false;
            var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "AUX" or "NUL" or "PRN" or "CON" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3])))
                return false;
        }
        return true;
    }

    internal static bool ValidDirectory(Target build) => Match(build) is { } info &&
        build.Directory is { Length: <= 192 } && LocalPath(build.Directory) &&
        build.Directory.EndsWith("\\" + info.Suffix, StringComparison.OrdinalIgnoreCase);

    private static void RequireOrdinary(string path, bool directory, bool optional = false)
    {
        FileAttributes attrs;
        try { attrs = File.GetAttributes(path); }
        catch (FileNotFoundException) when (optional) { return; }
        catch (DirectoryNotFoundException) when (optional) { return; }
        if ((attrs & FileAttributes.ReparsePoint) != 0 ||
            ((attrs & FileAttributes.Directory) != 0) != directory)
            throw new InvalidDataException();
    }

    private static void CheckFilePath(string path)
    {
        if (!LocalPath(path) || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException();
        RequireOrdinary(path[..3], true);
        for (int i = 3; i < path.Length; i++)
            if (path[i] == '\\') RequireOrdinary(path[..i], true);
        RequireOrdinary(path, false);
    }

    private static void CheckModPaths(string directory)
    {
        var mods = Path.Combine(directory, "mods");
        RequireOrdinary(mods, true, optional: true);
        RequireOrdinary(Path.Combine(mods, "Better Radio"), true, optional: true);
        var module = Path.Combine(mods, "BetterRadio-GameAudio.dll");
        RequireOrdinary(module, false, optional: true);
        RequireOrdinary(module + ".disabled", false, optional: true);
    }

    // Hold non-writable/non-deletable handles until exit AND both pipes reach EOF.
    private static async Task<FileStream> PinAsync(string path, long length, string hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckFilePath(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != length) throw new InvalidDataException();
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            if (path == ToolPath ? !ValidToolDigest(stream.Length, digest) : hash != digest)
                throw new InvalidDataException();
            CheckFilePath(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private async Task<Output?> ExecuteAsync(Target build, string operation, string action,
        Plan? plan, Approval? approval, IProgress<Step>? progress, CancellationToken token)
    {
        ComponentPair? downloads = null;
        try
        {
            if (!OperatingSystem.IsWindows() || !ValidDirectory(build) || Match(build) is not { } info)
                return null;
            string entry = Path.Combine(build.Directory, build.FileName);
            using var tool = await PinAsync(ToolPath, ToolBytes, ToolHash, token);
            using var runner = await PinAsync(entry, info.Bytes, info.Hash, token);
            CheckModPaths(build.Directory);
            var capabilities = await LaunchAsync(["capabilities"], null, token);
            if (capabilities is not { Code: 0 } || !ValidCapabilities(capabilities.Json)) return null;
            var targets = await LaunchAsync(["targets"], null, token);
            if (targets is not { Code: 0 } || !ValidTargets(targets.Json)) return null;

            string[] args = [operation, build.Repo, build.Version, build.BuildId, build.Directory, build.FileName];
            if (operation == "probe") args = [.. args, "--for", action];
            else if (operation != "status")
            {
                if (plan == null || approval == null || operation != action || plan.Preview.Build != build ||
                    plan.Preview.Action != action || !ValidApproval(plan.Preview, approval)) return null;
                args = [.. args, "--confirm", plan.Digest];
                if (approval.DownloadConsent && NeedsComponents(plan.Preview))
                {
                    downloads = await FetchComponentsAsync(progress, token);
                    approval = new Approval(MusicZip: downloads.Music, FontsZip: downloads.Fonts);
                }
                if (approval.MusicZip != null && approval.FontsZip != null)
                    args = [.. args, "--music-zip", approval.MusicZip, "--fonts-zip", approval.FontsZip];
            }

            using var music = approval?.MusicZip is { } m ? await PinAsync(m, MusicBytes, MusicHash, token) : null;
            using var fonts = approval?.FontsZip is { } f ? await PinAsync(f, FontsBytes, FontsHash, token) : null;
            CheckFilePath(entry);
            CheckModPaths(build.Directory);
            return await LaunchAsync(args, progress, token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or OperationCanceledException or System.ComponentModel.Win32Exception or ArgumentException
            or NotSupportedException or CryptographicException or System.Security.SecurityException)
        {
            return null;
        }
        finally { downloads?.Dispose(); }
    }
}
