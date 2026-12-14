param([Parameter(Mandatory = $true)][string]$AppHost)

$ErrorActionPreference = 'Stop'
$env:TEMP = $env:TMP = Split-Path -Parent $AppHost

# Leave the SDK's manifest, icon, version and managed entry point intact.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class InfoHostResource
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern IntPtr BeginUpdateResource(string file, bool deleteExisting);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern bool UpdateResource(IntPtr handle, IntPtr type, IntPtr id, ushort language, byte[] data, uint length);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern bool EndUpdateResource(IntPtr handle, bool discard);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern IntPtr FindResource(IntPtr module, IntPtr id, IntPtr type);
    [DllImport("kernel32.dll")] public static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] public static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] public static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll")] public static extern bool FreeLibrary(IntPtr module);
}
'@

$sounds = @('message') + @(1..10 | ForEach-Object { "track$_" })
$resources = @{}
for ($index = 0; $index -lt $sounds.Count; $index++) {
    $file = Join-Path $PSScriptRoot ("Audio\" + $sounds[$index] + ".mp3")
    $bytes = [IO.File]::ReadAllBytes($file)
    if (!$bytes.Length) { throw "Empty notification sound: $file" }
    $resources[301 + $index] = $bytes
}

$type = [IntPtr]10 # RT_RCDATA
$update = [InfoHostResource]::BeginUpdateResource($AppHost, $false)
if (!$update.ToInt64()) { throw [ComponentModel.Win32Exception]::new() }
$commit = $false
try {
    foreach ($id in $resources.Keys) {
        $bytes = $resources[$id]
        if (![InfoHostResource]::UpdateResource($update, $type, [IntPtr]$id, 0, $bytes, $bytes.Length)) {
            throw [ComponentModel.Win32Exception]::new()
        }
    }
    $commit = $true
} finally {
    if (![InfoHostResource]::EndUpdateResource($update, !$commit)) {
        throw [ComponentModel.Win32Exception]::new()
    }
}

$module = [InfoHostResource]::LoadLibraryEx($AppHost, [IntPtr]::Zero, 0x22)
if (!$module.ToInt64()) { throw [ComponentModel.Win32Exception]::new() }
try {
    foreach ($id in $resources.Keys) {
        $resource = [InfoHostResource]::FindResource($module, [IntPtr]$id, $type)
        $size = [InfoHostResource]::SizeofResource($module, $resource)
        if ($size -ne $resources[$id].Length) { throw "Bad audio size for RCDATA $id" }
        $pointer = [InfoHostResource]::LockResource([InfoHostResource]::LoadResource($module, $resource))
        if (!$pointer.ToInt64()) { throw "Cannot read RCDATA $id" }
        $bytes = [byte[]]::new($size)
        [Runtime.InteropServices.Marshal]::Copy($pointer, $bytes, 0, $size)
        if (![Linq.Enumerable]::SequenceEqual($bytes, $resources[$id])) { throw "Corrupt audio RCDATA $id" }
    }
} finally {
    [void][InfoHostResource]::FreeLibrary($module)
}
