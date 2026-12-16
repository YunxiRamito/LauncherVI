using System.Runtime.InteropServices;
using System.Security;

namespace LauncherVI;

internal static class LauncherThemeFilePicker
{
    private const string SettingsFileName = "theme-import-folder.txt";
    private const int DialogCancelled = unchecked((int)0x800704C7); // HRESULT_FROM_WIN32(ERROR_CANCELLED)
    private const uint NoChangeDirectory = 0x00000008;
    private const uint ForceFileSystem = 0x00000040;
    private const uint PathMustExist = 0x00000800;
    private const uint FileMustExist = 0x00001000;
    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH
    private static string? _lastSelectedFolder;

    // Show on the WinUI STA. The native dialog does not require package identity or a picker broker.
    internal static string? Pick(IntPtr owner, string commitLabel)
    {
        var dialog = (IFileDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | NoChangeDirectory | ForceFileSystem | PathMustExist | FileMustExist);
            var filter = new FileTypeFilter { Name = "*.vitheme", Pattern = "*.vitheme" };
            dialog.SetFileTypes(1, [filter]);
            dialog.SetOkButtonLabel(commitLabel);
            RestoreFolder(dialog);

            int result = dialog.Show(owner);
            if (result == DialogCancelled)
                return null;
            Marshal.ThrowExceptionForHR(result, new IntPtr(-1));

            dialog.GetResult(out IShellItem item);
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

    private static void RestoreFolder(IFileDialog dialog)
    {
        string? path = _lastSelectedFolder ?? ReadRememberedFolder();
        _ = TrySetFolder(dialog, path); // Theme history is optional.
    }

    internal static bool TrySetFolder(IFileDialog dialog, string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            return false;

        Guid itemId = typeof(IShellItem).GUID;
        int result = SHCreateItemFromParsingName(path, IntPtr.Zero, in itemId, out IShellItem? folder);
        if (folder is null)
            return false;

        try
        {
            return result >= 0 && dialog.SetFolder(folder) >= 0;
        }
        finally
        {
            Marshal.ReleaseComObject(folder);
        }
    }

    private static string? ReadRememberedFolder()
    {
        try
        {
            return GetSettingsPath() is { } path ? File.ReadAllText(path) : null;
        }
        catch (Exception error) when (IsSettingsError(error))
        {
            return null;
        }
    }

    private static void RememberFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
            return;

        _lastSelectedFolder = folder;
        string? temporaryPath = null;
        try
        {
            if (GetSettingsPath() is not { } path)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporaryPath, folder);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception error) when (IsSettingsError(error))
        {
            // Directory history is optional; a write failure must not block importing the selection.
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsSettingsError(error)) { }
            }
        }
    }

    private static string? GetSettingsPath() =>
        Path.Combine(Path.GetDirectoryName(LauncherAppearanceFile.FilePath())!, SettingsFileName);

    private static bool IsSettingsError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or SecurityException;

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct FileTypeFilter
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Pattern;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    internal class FileOpenDialog { }

    // Keep the native vtable order, including unused slots before GetResult.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        // COMDLG_FILTERSPEC*：必须按数组传。以前写成 `in FileTypeFilter`（单个结构体指针），
        // count>1 时原生端会越界读取后面的元素 —— 导入 Mod（zip/dll 三种过滤器）直接 AV 崩溃。
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FileTypeFilter[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        [PreserveSig] int SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out IntPtr name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid riid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint displayName, out IntPtr name);
    }
}
