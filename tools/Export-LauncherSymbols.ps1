# Run on a fresh self-contained publish directory, before Inno or ZIP enumeration.
# Preserve the portable PDBs privately, bound to the exact DLLs from this build.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$ArchiveRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$private = [IO.Path]::GetFullPath($ArchiveRoot)
if ($private -eq $app -or $private.StartsWith("$app\", [StringComparison]::OrdinalIgnoreCase)) {
    throw '调试符号归档必须在应用目录之外。'
}
if (([IO.File]::GetAttributes($app) -band [IO.FileAttributes]::ReparsePoint) -or
    (Get-ChildItem -LiteralPath $app -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
    throw '应用输出含联接或符号链接。'
}

$version = [Diagnostics.FileVersionInfo]::GetVersionInfo("$app/LauncherVI.dll").FileVersion
$symbols = @(Get-ChildItem -LiteralPath $app -File -Recurse -Force -Filter '*.pdb' | Sort-Object Name)
if (!$symbols.Count -or 'LauncherVI.pdb' -cnotin $symbols.Name) { throw '缺少主程序的调试符号。' }
$files = foreach ($symbol in $symbols) {
    if ($symbol.DirectoryName -ne $app -or $symbol.Name -cnotmatch '^LauncherVI(\.[A-Za-z0-9]+)?\.pdb$') {
        throw "出现未审核的符号文件 $($symbol.Name)"
    }
    $dll = [IO.Path]::ChangeExtension($symbol.FullName, '.dll')
    $pe = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($dll))
    try {
        $entries = @($pe.ReadDebugDirectory() | Where-Object Type -eq CodeView)
        $pdb = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($symbol.OpenRead())
        try {
            $id = [Reflection.Metadata.BlobContentId]::new($pdb.GetMetadataReader().DebugMetadataHeader.Id)
            if ($entries.Count -ne 1 -or $entries[0].Stamp -ne $id.Stamp -or
                $pe.ReadCodeViewDebugDirectoryData($entries[0]).Guid -ne $id.Guid) {
                throw "调试符号与对应程序集不一致 $($symbol.Name)"
            }
        } finally { $pdb.Dispose() }
    } finally { $pe.Dispose() }
    [ordered]@{
        name = $symbol.Name
        sha256 = (Get-FileHash -LiteralPath $symbol.FullName -Algorithm SHA256).Hash
        dllSha256 = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
    }
}

# Never overwrite a prior build, including a rebuild of the same version.
$root = [IO.Directory]::CreateDirectory($private)
if ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '调试符号归档不得使用目录联接。' }
$archive = Join-Path $private "$version-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $archive
foreach ($file in $files) {
    $target = Join-Path $archive $file.name
    [IO.File]::Move((Join-Path $app $file.name), $target)
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -cne $file.sha256) {
        throw "调试符号归档校验失败 $($file.name)"
    }
}
@{ version = $version; files = @($files) } | ConvertTo-Json -Depth 4 |
    Set-Content -LiteralPath "$archive/index.json" -Encoding utf8NoBOM
Write-Host "已单独归档 $($symbols.Count) 项调试符号至 $archive"
