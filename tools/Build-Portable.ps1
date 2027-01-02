[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '',
    [switch]$SkipPublish,
    [switch]$ZipOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'LauncherVI.csproj'
if ([string]::IsNullOrWhiteSpace($Version)) {
    $projectXml = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $project)
    $Version = [string]($projectXml.SelectSingleNode('/Project/PropertyGroup/FileVersion').'#text')
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw 'Could not determine Version from LauncherVI.csproj FileVersion.'
}
$dist = Join-Path $root 'dist'
$folder = Join-Path $dist 'portable-folder'
$portableZip = Join-Path $dist ("LauncherVI-Portable-$Version-win-x64.zip")
$stub = Join-Path $dist ("LauncherVI-Portable-$Version.exe")
$trust = Join-Path $root 'Updates\trust.preview.json'

$dotnet = $env:LAUNCHER_DOTNET
if ([string]::IsNullOrWhiteSpace($dotnet)) {
    $local = Join-Path $env:LOCALAPPDATA 'LauncherVI-dotnet8\dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $local) { $local } else { 'dotnet' }
}

New-Item -ItemType Directory -Path $dist -Force | Out-Null

if (-not $SkipPublish) {
    & (Join-Path $PSScriptRoot 'Sync-ContributorsSnapshot.ps1') -Root $root
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    Write-Host 'Publishing self-contained Windows x64 payload...'
    & $dotnet publish $project -c $Configuration -r win-x64 --self-contained true -o $folder `
        -p:Platform=x64 `
        -p:WindowsAppSDKSelfContained=true `
        -p:LauncherSelfContained=true `
        -p:LauncherSkipNativeBootstrap=true `
        -p:PublishSingleFile=false `
        -p:UpdateTrustConfigurationFile="$trust" `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

if (-not (Test-Path -LiteralPath (Join-Path $folder 'LauncherVI.exe'))) {
    throw "Publish output is missing LauncherVI.exe under $folder"
}

$runtimeConfig = Join-Path $folder 'LauncherVI.runtimeconfig.json'
if (-not (Test-Path -LiteralPath $runtimeConfig)) {
    throw "Publish output is missing LauncherVI.runtimeconfig.json under $folder"
}
$config = Get-Content -Raw -Encoding UTF8 -LiteralPath $runtimeConfig | ConvertFrom-Json
if (-not $config.runtimeOptions.includedFrameworks) {
    throw 'Portable publish is not self-contained (missing runtimeOptions.includedFrameworks).'
}
$requiredRuntime = @(
    'hostfxr.dll',
    'hostpolicy.dll',
    'coreclr.dll',
    'Microsoft.WindowsAppRuntime.dll',
    'Microsoft.UI.Xaml.dll',
    'Microsoft.WindowsAppRuntime.pri',
    'WinRT.Runtime.dll'
)
foreach ($required in $requiredRuntime) {
    if (-not (Test-Path -LiteralPath (Join-Path $folder $required))) {
        throw "Portable publish missing required runtime file: $required"
    }
}
$payloadSizeMB = [math]::Round(((Get-ChildItem -LiteralPath $folder -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
if ($payloadSizeMB -lt 80) {
    throw "Portable publish payload only $payloadSizeMB MB - runtime appears missing."
}
Write-Host ("Verified self-contained portable folder: {0:N1} MB" -f $payloadSizeMB)

if (Get-ChildItem -LiteralPath $folder -Recurse -File -Force -Filter '*.pdb' | Select-Object -First 1) {
    throw 'Portable payload contains private debug symbols. Rebuild without symbols.'
}
Write-Host 'Compressing the standalone portable zip...'
if (Test-Path -LiteralPath $portableZip) { Remove-Item -LiteralPath $portableZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($folder, $portableZip, [IO.Compression.CompressionLevel]::Optimal, $false)

$zipSize = (Get-Item -LiteralPath $portableZip).Length
$zipHash = (Get-FileHash -LiteralPath $portableZip -Algorithm SHA256).Hash
$zipShaFile = "$portableZip.sha256"
Set-Content -LiteralPath $zipShaFile -Value ("{0}  {1}" -f $zipHash, (Split-Path $portableZip -Leaf)) -Encoding ASCII
Write-Host ("Portable ZIP: {0} ({1:N1} MB)" -f $portableZip, ($zipSize / 1MB))
Write-Host ("ZIP SHA256:   {0}" -f $zipHash)

if (-not $ZipOnly) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $csc)) { throw "The .NET Framework C# compiler was not found at $csc" }

    $stubSource = Join-Path $PSScriptRoot 'PortableStub.cs'
    $icon = Join-Path $root 'assets\launcher-vi.ico'
    if (-not (Test-Path -LiteralPath $icon)) { throw "Application icon is missing: $icon" }

    if (Test-Path -LiteralPath $stub) { Remove-Item -LiteralPath $stub -Force }
    Write-Host 'Building the single-file portable executable...'
    & $csc /nologo /target:winexe /platform:x64 /optimize+ `
        "/win32icon:$icon" `
        "/out:$stub" `
        "/resource:$portableZip,LauncherVI.Payload.zip" `
        /r:System.Windows.Forms.dll `
        /r:System.Drawing.dll `
        /r:System.IO.Compression.dll `
        /r:System.IO.Compression.FileSystem.dll `
        $stubSource
    if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }

    $size = (Get-Item -LiteralPath $stub).Length
    $hash = (Get-FileHash -LiteralPath $stub -Algorithm SHA256).Hash
    $shaFile = "$stub.sha256"
    Set-Content -LiteralPath $shaFile -Value ("{0}  {1}" -f $hash, (Split-Path $stub -Leaf)) -Encoding ASCII
    Write-Host ("Portable EXE: {0}" -f $stub)
    Write-Host ("Size: {0:N1} MB" -f ($size / 1MB))
    Write-Host ("SHA256: {0}" -f $hash)
    Write-Host ("Checksum file: {0}" -f $shaFile)
}
