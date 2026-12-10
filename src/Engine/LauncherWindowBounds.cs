using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record LauncherWindowBounds(int X, int Y, int Width, int Height, bool IsMaximized);

internal static class LauncherWindowBoundsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "window-bounds.json");

    internal static LauncherWindowBounds? Load()
    {
        try
        {
            string path = FilePath;
            if (!File.Exists(path))
                return null;

            using var stream = File.OpenRead(path);
            if (stream.Length > 4096)
                return null;

            var bounds = JsonSerializer.Deserialize<LauncherWindowBounds>(stream, Json);
            if (bounds is null || bounds.Width <= 0 || bounds.Height <= 0)
                return null;

            return bounds;
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return null;
        }
    }

    internal static bool Save(LauncherWindowBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return false;

        string? temporaryPath = null;
        try
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, bounds, Json);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
