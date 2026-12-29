using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Mcp;

// Open each component relative to an already-open parent. Never reopen an approved
// absolute path for I/O. Handles with no share-delete pin the chain until completion.
internal static class McpWindowsFiles
{
    private const uint ReadData = 0x0001, WriteData = 0x0002, Traverse = 0x0020, ReadAttributes = 0x0080;
    private const uint DeleteAccess = 0x00010000, Synchronize = 0x00100000;
    private const uint DirectoryFile = 1, SynchronousIo = 0x20, NonDirectoryFile = 0x40, OpenReparsePoint = 0x00200000;
    private const uint OpenExisting = 1, CreateExclusive = 2, ShareRead = 1, ShareWrite = 2;
    private const uint DirectoryAccess = ReadData | Traverse;
    private const uint ProhibitedAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
    private const uint DirectoryAttribute = 0x10;
    private const int CaseSensitiveInfo = 23;
    private const int NameNotFound = unchecked((int)0xC0000034);
    private const int NoMoreFiles = unchecked((int)0x80000006);

    internal sealed class Node(SafeFileHandle handle, Information info, string canonical) : IDisposable
    {
        internal SafeFileHandle Handle { get; } = handle;
        internal string Canonical { get; } = canonical;
        internal bool IsDirectory { get; } = (info.Attributes & DirectoryAttribute) != 0;
        internal bool HasStreamsRisk => !IsDirectory && (ReadInformation(Handle).Links != 1 || HasNamedStreams(Handle));
        internal string Volume => Canonical[..(Canonical.IndexOf('}') + 1)];
        internal uint Links => info.Links;
        internal long Length => ((long)info.SizeHigh << 32) | info.SizeLow;
        internal ulong Id => ((ulong)info.IndexHigh << 32) | info.IndexLow;
        internal long Created => ((long)info.CreatedHigh << 32) | info.CreatedLow;
        internal long LastWritten => ((long)info.WrittenHigh << 32) | info.WrittenLow;
        public void Dispose() => Handle.Dispose();
    }

    internal sealed class Chain : IDisposable
    {
        private readonly List<Node> _nodes = [];
        internal Node Directory => _nodes[^1];

        internal Chain(McpLocalPath path, int directoryDepth)
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw Fault("unsupported_filesystem", "File tools require Windows.");
                var volume = new char[64];
                if (GetDriveTypeW(path.Root) != 3 || !GetVolumeNameForVolumeMountPointW(path.Root, volume, (uint)volume.Length))
                    throw Fault("unsupported_filesystem", "File tools require a directly mounted fixed NTFS drive.");
                string rootName = new(volume, 0, Array.IndexOf(volume, '\0'));
                if (!rootName.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !rootName.EndsWith("}\\", StringComparison.Ordinal))
                    throw Fault("unsupported_filesystem", "The local volume could not be verified.");
                SafeFileHandle root = CreateFileW(rootName, DirectoryAccess | ReadAttributes | Synchronize, ShareRead | ShareWrite,
                    IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (root.IsInvalid)
                {
                    root.Dispose();
                    throw Fault("access_denied", "The local volume could not be opened safely.");
                }
                Node rootNode = Inspect(root, rootName.TrimEnd('\\'));
                _nodes.Add(rootNode);
                var fs = new char[32];
                if (!GetVolumeInformationByHandleW(rootNode.Handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, fs, (uint)fs.Length) ||
                    !fs.AsSpan(0, 5).SequenceEqual("NTFS\0"))
                    throw Fault("unsupported_filesystem", "This volume does not support the required NTFS checks.");
                for (int i = 0; i < directoryDepth; i++)
                    _nodes.Add(Open(Directory, path.Parts[i], directoryOnly: true)!);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = _nodes.Count - 1; i >= 0; i--) _nodes[i].Dispose();
        }
    }

    internal static Node? Open(Node parent, string leaf, bool directoryOnly = false, bool read = false,
        bool remove = false, bool missingOk = false) => OpenCore(parent, leaf,
        (directoryOnly ? DirectoryAccess : (read ? ReadData : 0)) | (remove ? DeleteAccess : 0),
        directoryOnly ? DirectoryFile : (read ? NonDirectoryFile : 0), OpenExisting, missingOk);

    internal static Node Create(Node parent, string leaf, bool directory) => OpenCore(parent, leaf,
        DeleteAccess | (directory ? DirectoryAccess : WriteData), directory ? DirectoryFile : NonDirectoryFile,
        CreateExclusive, missingOk: false)!;

    // Only the confirmed data mover may inspect shared port files. Normal file
    // tools, all writes and all delete operations retain single-link enforcement.
    internal static Node OpenPortMigrationSource(Node parent, string leaf, bool read) =>
        OpenCore(parent, leaf, read ? ReadData : 0, read ? NonDirectoryFile : 0,
            OpenExisting, missingOk: false, sharedPortSource: true)!;

    // The launcher's own log stays open for append. Allow that writer only on
    // this fixed read target; never loosen sharing for general file operations.
    internal static Node? OpenLauncherLog(Node logs) =>
        OpenCore(logs, "launcher.log", ReadData, NonDirectoryFile, OpenExisting,
            missingOk: true, liveLog: true);

    private static Node? OpenCore(Node parent, string leaf, uint access, uint type, uint disposition, bool missingOk,
        bool sharedPortSource = false, bool liveLog = false)
    {
        IntPtr text = Marshal.StringToHGlobalUni(leaf);
        IntPtr namePtr = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeName>());
        try
        {
            Marshal.StructureToPtr(new UnicodeName { Length = (ushort)(leaf.Length * 2), MaximumLength = (ushort)((leaf.Length + 1) * 2), Buffer = text }, namePtr, false);
            var attrs = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = parent.Handle.DangerousGetHandle(), Name = namePtr,
                Attributes = 0x1000 | 0x40 // OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE
            };
            int status = NtCreateFile(out SafeFileHandle file, access | ReadAttributes | Synchronize, ref attrs, out _,
                IntPtr.Zero, 0, type == DirectoryFile || liveLog ? ShareRead | ShareWrite : ShareRead, disposition, type | SynchronousIo | OpenReparsePoint, IntPtr.Zero, 0);
            if (status >= 0) return Inspect(file, parent.Canonical + "\\" + leaf, sharedPortSource);
            file?.Dispose();
            if (missingOk && status == NameNotFound) return null;
            throw FromStatus(status);
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
            Marshal.FreeHGlobal(text);
            GC.KeepAlive(parent);
        }
    }

    private static Node Inspect(SafeFileHandle handle, string expected, bool sharedPortSource = false)
    {
        try
        {
            Information info = ReadInformation(handle);
            if (GetFileType(handle) != 1 || (info.Attributes & ProhibitedAttributes) != 0)
                throw Fault("unsafe_path", "Links, reparse points, offline files and devices are blocked.");
            if ((info.Attributes & DirectoryAttribute) == 0)
            {
                if (info.Links == 0 || (!sharedPortSource && info.Links != 1) || HasNamedStreams(handle)) throw Fault("unsafe_path", "Hard links and files with alternate streams are blocked.");
            }
            else if (!GetFileInformationByHandleEx(handle, CaseSensitiveInfo, out uint flags, sizeof(uint)) || flags != 0)
                throw Fault("unsafe_path", "Case-sensitive or unverifiable directories are blocked.");
            var name = new char[1200];
            uint length = GetFinalPathNameByHandleW(handle, name, (uint)name.Length, 1); // FILE_NAME_NORMALIZED | VOLUME_NAME_GUID
            if (length == 0 || length >= name.Length || !string.Equals(new string(name, 0, (int)length).TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase))
                throw Fault("unsafe_path", "The path resolves through an alias or could not be verified.");
            return new Node(handle, info, expected);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static Information ReadInformation(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out Information info))
            throw Fault("access_denied", "File information could not be verified.");
        return info;
    }

    private static bool HasNamedStreams(SafeFileHandle handle)
    {
        // FileStreamInfo is FILE_STREAM_INFO. Only a single unnamed data stream is allowed.
        using var buffer = new NativeBuffer(new byte[128]);
        if (!GetFileInformationByHandleEx(handle, 7, buffer.Pointer, 128)) return true;
        return Marshal.ReadInt32(buffer.Pointer) != 0 || Marshal.ReadInt32(buffer.Pointer, 4) != 14 ||
            Marshal.PtrToStringUni(buffer.Pointer + 24, 7) != "::$DATA";
    }

    internal static void Rename(Node source, Node destinationParent, string leaf)
    {
        // FILE_RENAME_INFORMATION relative to the destination handle, ReplaceIfExists = FALSE.
        int nameOffset = IntPtr.Size == 8 ? 20 : 12;
        int size = nameOffset + leaf.Length * sizeof(char) + sizeof(char);
        byte[] data = new byte[size];
        using var buffer = new NativeBuffer(data);
        Marshal.WriteIntPtr(buffer.Pointer, IntPtr.Size, destinationParent.Handle.DangerousGetHandle());
        Marshal.WriteInt32(buffer.Pointer, IntPtr.Size * 2, leaf.Length * sizeof(char));
        Marshal.Copy(leaf.ToCharArray(), 0, buffer.Pointer + nameOffset, leaf.Length);
        int status = NtSetInformationFile(source.Handle, out _, buffer.Pointer, (uint)size, 10);
        GC.KeepAlive(destinationParent);
        if (status < 0) throw FromStatus(status);
    }

    internal static void Delete(Node node)
    {
        using var buffer = new NativeBuffer([1]);
        int status = NtSetInformationFile(node.Handle, out _, buffer.Pointer, 1, 13);
        if (status < 0) throw FromStatus(status);
    }

    internal static (List<string> Names, bool Truncated) Enumerate(Node directory, int maxExamined, CancellationToken cancellation)
    {
        var names = new List<string>();
        using var buffer = new NativeBuffer(new byte[8192]);
        bool restart = true;
        while (names.Count < maxExamined)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = NtQueryDirectoryFile(directory.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out IoStatus io,
                buffer.Pointer, 8192, 1, false, IntPtr.Zero, restart);
            restart = false;
            if (status == NoMoreFiles) return (names, false);
            if (status < 0) throw FromStatus(status);
            ulong byteCount = io.Information.ToUInt64();
            if (byteCount is < 64 or > 8192) throw Fault("io_error", "Directory information could not be verified.");
            int total = (int)byteCount;
            for (int offset = 0; offset < total;)
            {
                if (offset > total - 64) throw Fault("io_error", "Directory information could not be verified.");
                IntPtr entry = buffer.Pointer + offset;
                int next = Marshal.ReadInt32(entry);
                int length = Marshal.ReadInt32(entry, 60);
                if (next < 0 || next > total - offset || length < 2 || length > (next == 0 ? total - offset : next) - 64 || (length & 1) != 0)
                    throw Fault("io_error", "Directory information could not be verified.");
                names.Add(Marshal.PtrToStringUni(entry + 64, length / sizeof(char))!);
                if (names.Count >= maxExamined) return (names, true);
                if (next == 0) break;
                offset += next;
            }
        }
        return (names, true);
    }

    private static McpFileFault FromStatus(int status) => RtlNtStatusToDosError(status) switch
    {
        2 or 3 => Fault("not_found", "The file or directory was not found."),
        5 or 65 => Fault("access_denied", "Windows denied access to this file or directory."),
        17 => Fault("cross_volume_move", "Moving between volumes is unavailable. Copy the file first, then request deletion separately."),
        32 or 33 or 303 => Fault("file_busy", "The file or directory is busy or changed during the operation."),
        80 or 183 => Fault("already_exists", "The destination already exists or was created during the operation."),
        145 => Fault("directory_not_empty", "Only empty directories can be deleted."),
        267 => Fault("wrong_type", "The requested file or directory has the wrong type."),
        681 or 1463 or 1920 or 1921 or 4390 or 4392 => Fault("unsafe_path", "Links and reparse points are blocked."),
        _ => Fault("io_error", "Windows could not complete the file operation safely.")
    };

    private static McpFileFault Fault(string code, string message) => new(code, message);

    private sealed class NativeBuffer : IDisposable
    {
        internal NativeBuffer(byte[] bytes)
        {
            Pointer = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, Pointer, bytes.Length);
        }
        internal IntPtr Pointer { get; }
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeName { internal ushort Length, MaximumLength; internal IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { internal int Length; internal IntPtr Root, Name; internal uint Attributes; internal IntPtr Security, Qos; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { internal IntPtr Status; internal UIntPtr Information; }
    [StructLayout(LayoutKind.Sequential)] internal struct Information
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        internal uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, [Out] char[] name, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Information info);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint info, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, IntPtr info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeSize, IntPtr serial, IntPtr maxLength, IntPtr flags, [Out] char[] fileSystem, uint fsSize);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attrs,
        out IoStatus status, IntPtr allocation, uint fileAttrs, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, IntPtr info, uint length, int infoClass);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtQueryDirectoryFile(SafeFileHandle file, IntPtr evt, IntPtr apc, IntPtr context, out IoStatus status,
        IntPtr info, uint length, int infoClass, [MarshalAs(UnmanagedType.U1)] bool single, IntPtr fileName, [MarshalAs(UnmanagedType.U1)] bool restart);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern uint RtlNtStatusToDosError(int status);
}
