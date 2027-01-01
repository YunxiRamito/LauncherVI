using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using LauncherVI.Engine;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using StorageFile = Windows.Storage.StorageFile;

namespace LauncherVI;

internal sealed record ActiveWallpaper(
    string Mode,
    WallpaperMediaKind Kind,
    string MainPath,
    string ProjectDir,
    string PreviewPath,
    string WeType,
    string Title,
    int DimPercent,
    int Fps,
    string Fit)
{
    internal DateTime CustomWriteTimeUtc { get; init; }

    internal ActiveWallpaper WithOptions(LauncherAppearanceSettings appearance)
    {
        var (dim, fps, fit) = LauncherWallpaperStore.ReadOptions(appearance);
        return DimPercent == dim && Fps == fps && Fit == fit
            ? this : this with { DimPercent = dim, Fps = fps, Fit = fit };
    }

    // The image brush displays either the actual wallpaper or a temporary poster.
    // Only posters must avoid stretching. The renderer always receives Fit unchanged.
    internal string FallbackFit => Kind == WallpaperMediaKind.Image || Fit == "contain" ? Fit : "cover";
}

internal sealed record ImportedWallpaperResult(
    string StoredFileName,
    WallpaperMediaKind Kind,
    string Title);

internal sealed class WallpaperImport
{
    private bool _busy;

    internal async Task RunAsync(Func<string?> pick, Func<bool> current, Action begin,
        Func<ImportedWallpaperResult, bool> apply, Action<Exception> failed, CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && current();
        if (_busy || !Active()) return;
        _busy = true;
        try
        {
            if (pick() is not { } path || !Active()) return;
            begin();
            if (!Active()) return;
            var imported = await Task.Run(() => LauncherWallpaperStore.ImportCustomFileAsync(path, token), token);
            if (!Active() || !apply(imported))
                await Task.Run(() => LauncherWallpaperStore.RemoveImportedCopy(imported.StoredFileName));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or InvalidDataException or COMException or System.ComponentModel.Win32Exception)
        {
            if (Active()) failed(error);
        }
        finally { _busy = false; }
    }
}

/// <summary>
/// Manages user-imported custom wallpapers (images, GIFs, and videos) under
/// <c>&lt;DataDir&gt;\wallpapers\</c>, plus native Win32 file picking and
/// active wallpaper resolution for both custom files and Wallpaper Engine projects.
/// </summary>
internal static class LauncherWallpaperStore
{
    private const long MaxImageBytes = 32L * 1024 * 1024;
    private const long MaxVideoBytes = 512L * 1024 * 1024;
    private const string FolderMemoryFile = "wallpaper-import-folder.txt";

    private const int DialogCancelled = unchecked((int)0x800704C7);
    private const uint NoChangeDirectory = 0x00000008;
    private const uint ForceFileSystem = 0x00000040;
    private const uint PathMustExist = 0x00000800;
    private const uint FileMustExist = 0x00001000;
    private const uint FileSystemPath = 0x80058000;
    private static string? _lastFolder;

    internal static string WallpapersDir => Path.Combine(LauncherPaths.DataDir, "wallpapers");

    internal static async Task<ImportedWallpaperResult> ImportCustomFileAsync(string sourcePath, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Selected wallpaper file does not exist.", sourcePath);

        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        bool isVideo = LauncherWallpaperEngine.IsVideoFile(sourcePath);
        bool isImage = LauncherWallpaperEngine.IsImageFile(sourcePath);
        if (!isVideo && !isImage)
            throw new NotSupportedException($"Unsupported wallpaper format: {ext}");

        var info = new FileInfo(sourcePath);
        long limit = isVideo ? MaxVideoBytes : MaxImageBytes;
        if (info.Length <= 0 || info.Length > limit)
            throw new InvalidDataException($"Wallpaper file size out of range ({info.Length} bytes, limit {limit}).");

        string dir = WallpapersDir;
        Directory.CreateDirectory(dir);
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Wallpaper storage must be a local directory.");
        string storedName = $"custom-{Guid.NewGuid():N}{ext}";
        string dest = Path.Combine(dir, storedName);
        // Validate the exact bytes that the player will use, off the UI thread.
        // The previous selection and its backup are untouched until this succeeds.
        try
        {
            using (var source = File.OpenRead(sourcePath))
            using (var target = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (source.Length <= 0 || source.Length > limit)
                    throw new InvalidDataException("Wallpaper file size changed.");
                await source.CopyToAsync(target, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await ValidateMediaAsync(dest, isVideo).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            RemoveImportedCopy(storedName);
            throw;
        }

        string title = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(title))
            title = storedName;

        LauncherLog.Write("wallpaper", $"已导入自定义壁纸：{storedName} ({info.Length} bytes, kind={(isVideo ? "video" : "image")})");
        return new ImportedWallpaperResult(storedName, isVideo ? WallpaperMediaKind.Video : WallpaperMediaKind.Image, title);
    }

    private static async Task ValidateMediaAsync(string path, bool video)
    {
        try
        {
            if (video)
            {
                var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
                var composition = new MediaComposition();
                composition.Clips.Add(clip);
                using var frame = await composition.GetThumbnailAsync(TimeSpan.Zero, 64, 64, VideoFramePrecision.NearestKeyFrame);
                if (frame.Size == 0) throw new InvalidDataException("Empty video frame.");
                return;
            }

            using var file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Min(decoder.PixelWidth, 1920u),
                ScaledHeight = Math.Min(decoder.PixelHeight, 1920u)
            };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (pixels.DetachPixelData().Length == 0) throw new InvalidDataException("Empty image.");
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or
            NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(error.Message, error);
        }
    }

    internal static void RemoveImportedCopy(string? storedName)
    {
        if (string.IsNullOrEmpty(storedName) || storedName != Path.GetFileName(storedName) ||
            !storedName.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ||
            (!LauncherWallpaperEngine.IsImageFile(storedName) && !LauncherWallpaperEngine.IsVideoFile(storedName)))
            return;
        string id = Path.GetFileNameWithoutExtension(storedName)["custom-".Length..];
        if (!Guid.TryParseExact(id, "N", out _) && !(id.Length == 14 && id.All(char.IsAsciiDigit))) return;
        string dir = WallpapersDir;
        if (!Directory.Exists(dir))
            return;
        try
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            File.Delete(Path.Combine(dir, storedName));
        }
        catch (Exception error) when (IsIoError(error)) { }
    }

    internal static (int Dim, int Fps, string Fit) ReadOptions(LauncherAppearanceSettings appearance)
    {
        int dim = Math.Clamp(appearance.WallpaperDimPercent, 0, 80);
        int fps = appearance.WallpaperFps switch
        {
            <= 20 => 15,
            >= 45 => 60,
            _ => 30,
        };
        string fit = appearance.WallpaperFit is "cover" or "contain" ? appearance.WallpaperFit : "stretch";
        return (dim, fps, fit);
    }

    internal static Task<ActiveWallpaper?> ResolveActiveAsync(LauncherAppearanceSettings appearance,
        CancellationToken cancellation) => Task.Run(() =>
    {
        try { return ResolveActive(appearance); }
        catch (Exception error) when (IsIoError(error) || error is System.Text.Json.JsonException)
        {
            LauncherLog.Write("wallpaper", $"背景解析失败：{error.GetType().Name}");
            return null;
        }
    }, cancellation);

    internal static ActiveWallpaper? ResolveActive(LauncherAppearanceSettings appearance)
    {
        string mode = (appearance.WallpaperMode ?? string.Empty).Trim().ToLowerInvariant();
        string source = (appearance.WallpaperSource ?? string.Empty).Trim();
        if (mode is not ("we" or "custom") || source.Length == 0)
            return null;

        var (dim, fps, fit) = ReadOptions(appearance);

        if (mode == "custom")
        {
            string full = Path.IsPathFullyQualified(source) ? source : Path.Combine(WallpapersDir, source);
            if (!LauncherWallpaperEngine.IsInsideDirectory(WallpapersDir, full) || !File.Exists(full))
                return null;
            bool isVideo = LauncherWallpaperEngine.IsVideoFile(full);
            bool isImage = LauncherWallpaperEngine.IsImageFile(full);
            if (!isVideo && !isImage)
                return null;
            DateTime writeTime;
            try
            {
                var info = new FileInfo(full);
                long size = info.Length;
                if (size <= 0 || size > (isVideo ? MaxVideoBytes : MaxImageBytes)) return null;
                writeTime = info.LastWriteTimeUtc;
            }
            catch (Exception error) when (IsIoError(error)) { return null; }
            string title = !string.IsNullOrWhiteSpace(appearance.WallpaperTitle)
                ? appearance.WallpaperTitle!
                : Path.GetFileNameWithoutExtension(full);
            return new ActiveWallpaper(
                Mode: "custom",
                Kind: isVideo ? WallpaperMediaKind.Video : WallpaperMediaKind.Image,
                MainPath: full,
                ProjectDir: string.Empty,
                PreviewPath: isImage ? full : string.Empty,
                WeType: isVideo ? "video" : "image",
                Title: title,
                DimPercent: dim,
                Fps: fps,
                Fit: fit) { CustomWriteTimeUtc = writeTime };
        }

        if (mode == "we")
        {
            string projectDir = source;
            if (!Directory.Exists(projectDir))
                return null;
            WallpaperEngineItem? item = LauncherWallpaperEngine.TryReadProject(projectDir);
            if (item is null)
                return null;
            return new ActiveWallpaper(
                Mode: "we",
                Kind: item.Kind,
                MainPath: item.MainPath,
                ProjectDir: item.ProjectDir,
                PreviewPath: item.PreviewPath,
                WeType: item.Type,
                Title: !string.IsNullOrWhiteSpace(appearance.WallpaperTitle) ? appearance.WallpaperTitle! : item.Title,
                DimPercent: dim,
                Fps: fps,
                Fit: fit);
        }

        return null;
    }

    internal static string? PickMediaFile(IntPtr owner, string commitLabel, string allMediaLabel, string videoLabel, string imageLabel)
    {
        var dialog = (LauncherThemeFilePicker.IFileDialog)new LauncherThemeFilePicker.FileOpenDialog();
        try
        {
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | NoChangeDirectory | ForceFileSystem | PathMustExist | FileMustExist);
            LauncherThemeFilePicker.FileTypeFilter[] filters =
            [
                new() { Name = allMediaLabel, Pattern = "*.mp4;*.webm;*.mov;*.m4v;*.mkv;*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp" },
                new() { Name = videoLabel, Pattern = "*.mp4;*.webm;*.mov;*.m4v;*.mkv" },
                new() { Name = imageLabel, Pattern = "*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp" },
            ];
            dialog.SetFileTypes((uint)filters.Length, filters);
            dialog.SetFileTypeIndex(1);
            dialog.SetOkButtonLabel(commitLabel);
            LauncherThemeFilePicker.TrySetFolder(dialog, _lastFolder ?? ReadRememberedFolder());

            int result = dialog.Show(owner);
            if (result == DialogCancelled)
                return null;
            Marshal.ThrowExceptionForHR(result, new IntPtr(-1));

            dialog.GetResult(out LauncherThemeFilePicker.IShellItem item);
            try
            {
                item.GetDisplayName(FileSystemPath, out IntPtr name);
                try
                {
                    string? path = Marshal.PtrToStringUni(name);
                    if (path is not null)
                        RememberFolder(Path.GetDirectoryName(path));
                    return path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(name);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    private static string? ReadRememberedFolder()
    {
        try
        {
            string path = Path.Combine(LauncherPaths.DataDir, FolderMemoryFile);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception error) when (IsIoError(error))
        {
            return null;
        }
    }

    private static void RememberFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return;
        _lastFolder = folder;
        try
        {
            Directory.CreateDirectory(LauncherPaths.DataDir);
            File.WriteAllText(Path.Combine(LauncherPaths.DataDir, FolderMemoryFile), folder);
        }
        catch (Exception error) when (IsIoError(error)) { }
    }

    private static bool IsIoError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException;
}
