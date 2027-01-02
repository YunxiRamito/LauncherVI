[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'LauncherVI.csproj'
$prereqProject = Join-Path $root 'bootstrap\Prereq\LauncherVI.Prereq.csproj'
$scratch = if ($env:GTAVI_TMP) { $env:GTAVI_TMP }
    elseif ($env:RUNNER_TEMP) { $env:RUNNER_TEMP }
    else { Join-Path (Split-Path $root -Parent) '.preview' }
$publishRoot = Join-Path $scratch ('vi-rt-' + [IO.Path]::GetRandomFileName())
$appDir = Join-Path $publishRoot 'app'
$prereqDir = Join-Path $publishRoot 'prereq'
$dotnet = if ($env:LAUNCHER_DOTNET) { $env:LAUNCHER_DOTNET } elseif ($env:DOTNET_ROOT) { Join-Path $env:DOTNET_ROOT 'dotnet.exe' } else { 'dotnet' }

New-Item -ItemType Directory -Path $publishRoot | Out-Null

Write-Host '== Publish self-contained Windows App SDK + .NET app'
& $dotnet publish $project -c $Configuration -r win-x64 --self-contained true `
    -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:LauncherSelfContained=true `
    -p:LauncherSkipNativeBootstrap=true -p:PublishSingleFile=false -o $appDir `
    "-p:UpdateTrustConfigurationFile=$((Resolve-Path (Join-Path $root 'Updates\trust.preview.json')).Path)" -v minimal
if ($LASTEXITCODE -ne 0) { throw "App publish failed with exit code $LASTEXITCODE" }

Write-Host '== Publish prerequisite checker'
& $dotnet publish $prereqProject -c $Configuration -o $prereqDir -p:Platform=x64 -v minimal
if ($LASTEXITCODE -ne 0) { throw "Prerequisite publish failed with exit code $LASTEXITCODE" }

$runtimeConfig = Join-Path $appDir 'LauncherVI.runtimeconfig.json'
if (-not (Test-Path $runtimeConfig)) { throw 'Missing LauncherVI.runtimeconfig.json.' }
$config = Get-Content $runtimeConfig -Raw | ConvertFrom-Json
if (-not $config.runtimeOptions.includedFrameworks) { throw 'App publish is not self-contained.' }
& (Join-Path $root 'bootstrap/Publish-Host.ps1') -PublishDir $appDir -VerifyOnly
$requiredRuntime = @(
    'hostfxr.dll',
    'hostpolicy.dll',
    'coreclr.dll',
    'System.Private.CoreLib.dll',
    'Microsoft.Windows.SDK.NET.dll',
    'Microsoft.WindowsAppRuntime.dll',
    'Microsoft.UI.Xaml.dll',
    'Microsoft.WindowsAppRuntime.pri',
    'WinRT.Runtime.dll'
)
foreach ($required in $requiredRuntime) {
    if (-not (Test-Path (Join-Path $appDir $required))) { throw "Missing self-contained runtime file: $required" }
}
$sizeMB = [math]::Round(((Get-ChildItem $appDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ("Self-contained app payload size: {0:N1} MB" -f $sizeMB)
if ($sizeMB -lt 80) { throw "Payload only $sizeMB MB - runtime appears missing." }
. (Join-Path $PSScriptRoot 'LauncherPayload.ps1')
& "$PSScriptRoot/Export-LauncherSymbols.ps1" -AppDirectory $appDir -ArchiveRoot "$publishRoot/private-symbols"
$payload = Split-LauncherPayload -Root $appDir
# This list is validated by Publish-Host above and is independent of the ZIP classifier.
foreach ($line in [IO.File]::ReadAllLines((Join-Path $root 'bootstrap/LauncherVI.runtime-files'))) {
    $name = ($line -split '  ', 2)[1]
    if ($name -notin $payload.Runtime) { throw "Repair file is not classified as runtime: $name" }
}
$fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'LauncherVI.exe')).FileVersion
$fonts = Get-LauncherFontInventory -Payload $payload -Version $fileVersion -Channel 'preview'
$runtime = Get-LauncherRuntimeIdentity -Root $appDir
$reported = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'Microsoft.ui.xaml.dll')).FileVersion
Write-Host "PASS: released WinUI binary and 86 language resources match. Windows reports $(ConvertTo-LauncherRuntimeVersion $reported)."
$zip = Join-Path $publishRoot "LauncherVI-$fileVersion.zip"
$package = Write-LauncherAppOnlyZip -Payload $payload -Destination $zip -CanonicalizeWithDotnet $dotnet
Assert-LauncherAppOnlyZip -Path $zip -Payload $payload -FontInventory $fonts
Write-Host "PASS: $($package.Count) application files including $($fonts.files.Count) font and license resources. Excluded $($payload.Runtime.Count) runtime files."

# Use the published helper and the actual ZIP, but only a disposable test key,
# an isolated install and the test process for the health handshake.
$checks = Join-Path $root 'tests/shared-updater/SharedUpdaterChecks.csproj'
& $dotnet run --project $checks -c $Configuration -- $appDir --app-zip $zip --runtime $runtime
if ($LASTEXITCODE -ne 0) { throw "Shared updater checks failed with exit code $LASTEXITCODE" }
Write-Host "Installed app output: $appDir"
Write-Host "Prerequisite checker output: $prereqDir"
Write-Host 'PASS: bundled .NET + Windows App SDK; no machine-wide Windows App Runtime required.'
