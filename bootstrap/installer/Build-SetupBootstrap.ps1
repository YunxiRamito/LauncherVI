# Produce one Windows x64 GUI executable. The embedded installer is never executed at build time.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputFile,
    [Parameter(Mandatory)][string]$OutputFile
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$inner = Get-Item -LiteralPath $InputFile
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFile)
if ($inner.Extension -ine '.exe' -or [IO.Path]::GetExtension($output) -ine '.exe' -or $inner.FullName -eq $output) {
    throw 'Expected two distinct setup EXE paths.'
}
$product = $inner.VersionInfo.ProductName.Trim()
$version = $inner.VersionInfo.FileVersion.Trim()
if ($product -cnotin 'Launcher VI','Launcher VI Preview' -or $version -cnotmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw 'Missing Launcher VI setup identity.'
}
$compiler = if ($env:LAUNCHER_MINGW_BIN) { Join-Path $env:LAUNCHER_MINGW_BIN 'g++.exe' }
    else { (Get-Command g++.exe -CommandType Application | Select-Object -First 1).Source }
$windres = Join-Path (Split-Path -Parent $compiler) 'windres.exe'
if ((& $compiler -dumpmachine) -cne 'x86_64-w64-mingw32' -or $LASTEXITCODE -or !(Test-Path -LiteralPath $windres)) {
    throw '需要 x64 MinGW-w64 g++ 和 windres。'
}
$parent = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
$work = Join-Path $parent.FullName ('.setup-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
Push-Location -LiteralPath $work
try {
    # Keep the compiler's existing temp root. Paths passed to binutils are relative
    # because the output directory can contain characters outside the ANSI code page.
    Copy-Item -LiteralPath $inner.FullName -Destination 'payload.exe'
    Copy-Item -LiteralPath "$PSScriptRoot/../../assets/launcher-vi.ico" -Destination 'app.ico'
    Copy-Item -LiteralPath "$PSScriptRoot/setup-bootstrap.cpp","$PSScriptRoot/setup.manifest" -Destination .
    $hash = (Get-FileHash -LiteralPath 'payload.exe' -Algorithm SHA256).Hash
    $bytes = $hash -replace '(..)','0x$1,'
    "constexpr unsigned char expectedHash[] = { $bytes };" | Set-Content digest.h -Encoding ascii
    $numbers = $version.Replace('.',',')
    # Some MinGW versions append an asInvoker manifest. Keep the rest of their
    # endfile spec (including CRT teardown) and supply exactly one RT_MANIFEST.
    $specArgs = @()
    $specs = & $compiler -dumpspecs
    $index = [array]::IndexOf($specs,'*endfile:')
    if ($index -ge 0 -and $specs[$index + 1].Contains('default-manifest.o')) {
        $endfile = $specs[$index + 1].Replace('%{!shared:%:if-exists(default-manifest.o%s)}','')
        if ($endfile.Contains('default-manifest.o')) { throw '无法识别 MinGW 的默认清单规则' }
        @('*endfile:', $endfile, '') | Set-Content setup.specs -Encoding ascii
        $specArgs = @('-specs=setup.specs')
    }
    @"
1 24 "setup.manifest"
1 ICON "app.ico"
101 RCDATA "payload.exe"
1 VERSIONINFO
FILEVERSION $numbers
PRODUCTVERSION $numbers
FILEOS 0x40004
FILETYPE 1
BEGIN
  BLOCK "StringFileInfo"
  BEGIN
    BLOCK "040904b0"
    BEGIN
      VALUE "FileDescription", "$product Setup\0"
      VALUE "FileVersion", "$version\0"
      VALUE "ProductName", "$product\0"
      VALUE "ProductVersion", "$version\0"
      VALUE "CompanyName", "ramirinko\0"
    END
  END
  BLOCK "VarFileInfo"
  BEGIN
    VALUE "Translation", 0x409, 1200
  END
END
"@ | Set-Content setup.rc -Encoding ascii
    & $windres -J rc -O coff -i setup.rc -o setup.o
    if ($LASTEXITCODE) { throw '编译安装资源失败' }
    & $compiler @specArgs -std=c++17 -Os -s -Wall -Wextra -Werror -municode -mwindows -static -finput-charset=UTF-8 '-Wl,--dynamicbase,--nxcompat,--high-entropy-va' setup-bootstrap.cpp setup.o -lbcrypt -lole32 -lshell32 -ladvapi32 -luuid -o setup.exe
    if ($LASTEXITCODE) { throw '构建安装入口失败' }
    $built = Get-Item -LiteralPath 'setup.exe'
    if ($built.Length -le $inner.Length -or $built.VersionInfo.FileVersion -cne $version -or
        $built.VersionInfo.ProductName -cne $product) { throw '成品标识、大小或版本异常' }
    & "$PSScriptRoot/Test-SetupManifest.ps1" -Path $built.FullName
    [IO.File]::Move($built.FullName,$output,$true)
} finally {
    Pop-Location
    foreach ($name in 'payload.exe','app.ico','setup-bootstrap.cpp','setup.manifest','setup.specs','digest.h','setup.rc','setup.o','setup.exe') {
        [IO.File]::Delete((Join-Path $work $name))
    }
    [IO.Directory]::Delete($work,$false)
}
