[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory, ParameterSetName = 'Publish')][string]$OriginalHost,
    [Parameter(Mandatory, ParameterSetName = 'Publish')][string]$WorkDir,
    [Parameter(Mandatory, ParameterSetName = 'Verify')][switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$destination = (Resolve-Path -LiteralPath $PublishDir).Path
$source = Join-Path $PSScriptRoot 'LauncherVI.runtime-source.json'
$manifest = Join-Path $PSScriptRoot 'LauncherVI.runtime-files'
$pin = Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
if ($pin.sha512 -cnotmatch '^[0-9a-f]{128}$' -or $pin.url -cne "https://builds.dotnet.microsoft.com/dotnet/Runtime/$($pin.version)/dotnet-runtime-$($pin.version)-win-x64.zip") {
    throw 'Regenerate the pin and file list from official .NET release metadata.'
}
foreach ($app in 'LauncherVI', 'LauncherVI.InfoHost', 'LauncherVI.UpdateHelper') {
    $config = Get-Content -LiteralPath (Join-Path $destination "$app.runtimeconfig.json") -Raw | ConvertFrom-Json
    $framework = @($config.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
    if ($framework.Count -ne 1 -or $framework[0].version -ne $pin.version) {
        throw "Runtime pin $($pin.version) does not match $app."
    }
}
$seen = @{}
foreach ($line in [IO.File]::ReadAllLines($manifest)) {
    if ($line -cnotmatch '^([a-f0-9]{64})  ([A-Za-z0-9][A-Za-z0-9._-]+)$') { throw "Invalid runtime file list" }
    $name = $Matches[2]; $sha = $Matches[1]
    if ($seen.ContainsKey($name)) { throw "Duplicate entry: $name" }; $seen[$name] = $true
    if ((Get-FileHash -LiteralPath (Join-Path $destination $name) -Algorithm SHA256).Hash -ne $sha) { throw "Published runtime differs from the pinned Microsoft archive: $name" }
}
foreach ($file in 'coreclr.dll','clrjit.dll','hostfxr.dll','hostpolicy.dll','System.Private.CoreLib.dll') { if (-not $seen.ContainsKey($file)) { throw "Pinned runtime list is incomplete: $file" } }
if ($PSCmdlet.ParameterSetName -eq 'Verify') {
    Write-Host "PASS: $($seen.Count) runtime files match the .NET $($pin.version) repair catalog."
    return
}
New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
$work = (Resolve-Path -LiteralPath $WorkDir).Path
$newHost = Join-Path $work ('LauncherVI.native-' + [guid]::NewGuid().ToString('N') + '.exe')
try {
    & (Join-Path $PSScriptRoot 'host/Build-Host.ps1') -OutputFile $newHost -OriginalHost $OriginalHost -RepoRoot $root
    if (-not (Test-Path -LiteralPath $newHost -PathType Leaf)) { throw 'Native runtime bootstrap was not built.' }
    # Build a real standalone repair utility: no modern .NET runtime or PS script execution needed at startup.
    $fxCompiler = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $repair = Join-Path $work ('LauncherVI.RuntimeRepair-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        & $fxCompiler /nologo /optimize+ /platform:x64 /target:exe "/out:$repair" /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Net.Http.dll (Join-Path $PSScriptRoot 'repair/RuntimeRepair.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Framework repair utility failed to compile.' }
        Copy-Item -LiteralPath $repair -Destination (Join-Path $destination 'LauncherVI.RuntimeRepair.exe') -Force
    } finally { if (Test-Path -LiteralPath $repair) { [IO.File]::Delete($repair) } }
    Copy-Item -LiteralPath $manifest, $source -Destination $destination -Force
    Copy-Item -LiteralPath $newHost -Destination (Join-Path $destination 'LauncherVI.exe') -Force
} finally {
    if (Test-Path -LiteralPath $newHost) { [IO.File]::Delete($newHost) }
}
