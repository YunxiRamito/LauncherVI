# Read the final PE as data only. A source XML check would miss a conflicting linker manifest.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
if (!('LauncherBuild.SetupResources' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace LauncherBuild {
    public static class SetupResources {
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll")]
        static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
        [DllImport("kernel32.dll")]
        static extern uint SizeofResource(IntPtr module, IntPtr resource);
        [DllImport("kernel32.dll")]
        static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
        [DllImport("kernel32.dll")]
        static extern IntPtr LockResource(IntPtr resource);
        [DllImport("kernel32.dll")]
        static extern bool FreeLibrary(IntPtr module);
        public static byte[] ReadManifest(string path) {
            IntPtr module = LoadLibraryExW(path, IntPtr.Zero, 0x22); // data file + image resource
            if (module == IntPtr.Zero) throw new InvalidOperationException("Cannot open setup resources.");
            try {
                var res = FindResourceW(module, (IntPtr)1, (IntPtr)24);
                uint length = res == IntPtr.Zero ? 0 : SizeofResource(module, res);
                if (length == 0 || length > 65536) throw new InvalidOperationException("Missing or invalid manifest.");
                var data = LockResource(LoadResource(module, res));
                if (data == IntPtr.Zero) throw new InvalidOperationException("Cannot read setup manifest.");
                var bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                return bytes;
            } finally { FreeLibrary(module); }
        }
    }
}
'@
}
$bytes = [LauncherBuild.SetupResources]::ReadManifest((Get-Item -LiteralPath $Path).FullName)
$xml = [xml][Text.Encoding]::UTF8.GetString($bytes)
$level = $xml.assembly.trustInfo.security.requestedPrivileges.requestedExecutionLevel
if ($level.level -cne 'requireAdministrator' -or $level.uiAccess -cne 'false' -or
    $xml.SelectNodes("//*[local-name()='requestedExecutionLevel']").Count -ne 1) {
    throw '安装器必须包含唯一的 requireAdministrator 清单，且禁用 uiAccess。'
}
Write-Output '安装器 RT_MANIFEST 1 已核验，requireAdministrator，uiAccess=false。'
