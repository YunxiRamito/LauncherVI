#requires -Version 7.2
<#
.SYNOPSIS
Build one .vitheme from a source directory and check it with the launcher's actual importer.
.EXAMPLE
./tools/Build-LauncherSkin.ps1 -Source ./docs/theme-examples/studio-coast -Output ./dist/coast.vitheme
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output,
    [string]$Validator
)
$ErrorActionPreference = 'Stop'
$sourceDir = Get-Item -LiteralPath $Source
if (-not $sourceDir.PSIsContainer -or $sourceDir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Choose a regular source directory.' }
$root = $sourceDir.FullName
if (-not (Test-Path -LiteralPath (Join-Path $root 'theme.json') -PathType Leaf)) { throw 'A root theme.json is required.' }
$outFile = [IO.Path]::GetFullPath($Output, $PWD.ProviderPath)
if ([IO.Path]::GetExtension($outFile) -ne '.vitheme' -or (Test-Path -LiteralPath $outFile)) { throw 'Choose an unused .vitheme output name.' }
if ($outFile.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'The output must be outside the source directory.' }
$base = if ($env:GTAVI_TMP) { $env:GTAVI_TMP } else { [IO.Path]::GetTempPath() }
$work = Join-Path $base ('launcher-skin-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$archive = Join-Path $work 'bundle.vitheme'
$items = [Collections.Generic.List[string]]::new()
function Add-ThemeDirectory([string] $dir) {
    foreach ($entry in Get-ChildItem -LiteralPath $dir -Force) {
        if ($entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Links are not allowed in theme packages.' }
        if ($entry.PSIsContainer) { Add-ThemeDirectory $entry.FullName; continue }
        if ($entry.Length -gt 64MB -or $items.Count -ge 2048) { throw 'The source exceeds the theme file limits.' }
        $items.Add([IO.Path]::GetRelativePath($root, $entry.FullName).Replace('\','/'))
    }
}
try {
    Add-ThemeDirectory $root
    $items.Sort([StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        [long]$expanded = 0
        foreach ($relative in $items) {
            $entry = $zip.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $inputFile = [IO.File]::OpenRead((Join-Path $root $relative))
            try {
                $expanded += $inputFile.Length
                if ($expanded -gt 256MB) { throw 'The uncompressed package exceeds 256 MiB.' }
                $target = $entry.Open()
                try { $inputFile.CopyTo($target) } finally { $target.Dispose() }
            } finally { $inputFile.Dispose() }
        }
    } finally { $zip.Dispose() }
    if ((Get-Item -LiteralPath $archive).Length -gt 128MB) { throw 'The compressed package exceeds 128 MiB.' }
    if (!$Validator) {
        $project = Join-Path $PSScriptRoot '../tests/themepack-store/ThemePackStoreChecks.csproj'
        dotnet build $project --artifacts-path (Join-Path $work build) -p:UseSharedCompilation=false -v:q --disable-build-servers
        if ($LASTEXITCODE) { throw 'Could not build the package validator.' }
        $Validator = (Get-ChildItem -LiteralPath (Join-Path $work 'build/bin') -Recurse -File -Filter 'ThemePackStoreChecks.dll' | Select-Object -First 1).FullName
    }
    dotnet $Validator --validate-theme $archive
    if ($LASTEXITCODE) { throw 'Theme rejected by the Launcher VI package validator.' }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outFile))
    [IO.File]::Move($archive, $outFile, $false)
    Get-Item -LiteralPath $outFile | Select-Object Name, Length, FullName
} finally {
    $resolved = Get-Item -LiteralPath $work
    if ($resolved.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($base)) -and
        $resolved.Name -match '^launcher-skin-[a-f0-9]{32}$' -and -not $resolved.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
    }
}
