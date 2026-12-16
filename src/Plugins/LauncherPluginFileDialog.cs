using System.Runtime.InteropServices;

namespace LauncherVI;

/// <summary>
/// The native file / folder / save dialogs a plugin may open.
///
/// Reuses the dialog COM definitions the theme importer already needed, so there is one
/// definition of the vtable in the program and the plugin dialogs behave exactly like the
/// launcher's own (same starting folder rules, same shell integration, no package identity
/// required).
/// </summary>
internal static class LauncherPluginFileDialog
{
    private const int DialogCancelled = unchecked((int)0x800704C7); // HRESULT_FROM_WIN32(ERROR_CANCELLED)

    private const uint OverwritePrompt = 0x00000002;
    private const uint NoChangeDirectory = 0x00000008;
    private const uint PickFolders = 0x00000020;
    private const uint ForceFileSystem = 0x00000040;
    private const uint PathMustExist = 0x00000800;
    private const uint FileMustExist = 0x00001000;
    private const uint DontAddToRecent = 0x02000000; // FOS_DONTADDTORECENT
    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH

    /// <summary>Shows the dialog and returns the chosen path, or null when the player cancels.</summary>
    internal static string? Show(IntPtr owner, PluginPathKind kind, string title,
        string suggestedFileName, IReadOnlyList<string> patterns,
        bool privateSelection = false, string? initialFolder = null)
    {
        object coclass = kind == PluginPathKind.Save
            ? new FileSaveDialog()
            : new LauncherThemeFilePicker.FileOpenDialog();
        var dialog = (LauncherThemeFilePicker.IFileDialog)coclass;
        try
        {
            dialog.GetOptions(out uint options);
            options |= NoChangeDirectory | ForceFileSystem | PathMustExist;
            if (kind == PluginPathKind.Folder)
                options |= PickFolders;
            else if (kind == PluginPathKind.Save)
                options |= OverwritePrompt;
            else
                options |= FileMustExist;
            if (privateSelection) options |= DontAddToRecent;
            dialog.SetOptions(options);
            if (initialFolder != null && !LauncherThemeFilePicker.TrySetFolder(dialog, initialFolder))
                return null;

            if (!string.IsNullOrWhiteSpace(title))
                dialog.SetTitle(title);

            if (kind == PluginPathKind.Save && !string.IsNullOrWhiteSpace(suggestedFileName))
                dialog.SetFileName(suggestedFileName);

            if (patterns.Count > 0)
            {
                var filters = new LauncherThemeFilePicker.FileTypeFilter[patterns.Count];
                for (int i = 0; i < patterns.Count; i++)
                    filters[i] = new LauncherThemeFilePicker.FileTypeFilter { Name = patterns[i], Pattern = patterns[i] };

                dialog.SetFileTypes((uint)filters.Length, filters);
            }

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
                    return Marshal.PtrToStringUni(name);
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

    /// <summary>Save-dialog coclass; it implements <c>IFileSaveDialog</c>, which derives from <c>IFileDialog</c>.</summary>
    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialog
    {
    }
}
