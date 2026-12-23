using System.IO;

namespace LauncherVI;

internal static class WidgetThemeFont
{
    // Never accept a path or return the installation directory. Match the validated manifest.
    internal static async Task<byte[]?> ReadAsync(LauncherThemePack? pack, string file, CancellationToken ct)
    {
        if (pack is null || string.IsNullOrEmpty(file) || file.Length > 128 ||
            !file.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ||
            file.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
            !pack.OptionalFiles.Contains("media/fonts/" + file, StringComparer.Ordinal))
            return null;

        try
        {
            string path = pack.RootPath;
            foreach (var part in new[] { "", "media", "fonts", file })
            {
                path = Path.Combine(path, part);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }

            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long size = input.Length;
            if (size is < 48 or > 4194304)
                return null;
            var bytes = new byte[(int)size];
            await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return bytes.AsSpan(0, 4).SequenceEqual("wOF2"u8) ? bytes : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
