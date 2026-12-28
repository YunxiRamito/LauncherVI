[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $ExecutablePath = (Join-Path $PSScriptRoot 'LauncherVI.exe')
)

$ErrorActionPreference = 'Stop'
$resolvedExecutable = (Resolve-Path -LiteralPath $ExecutablePath -ErrorAction Stop).Path
if (-not (Test-Path -LiteralPath $resolvedExecutable -PathType Leaf)) {
    throw "Launcher executable not found: $resolvedExecutable"
}

if ([Diagnostics.FileVersionInfo]::GetVersionInfo($resolvedExecutable).ProductVersion -match '-(alpha|beta|rc)\.') {
    throw 'Launcher VI Preview cannot take over the stable ramirinkovi:// protocol.'
}

$schemeKey = 'HKCU:\Software\Classes\ramirinkovi'
$commandKey = Join-Path $schemeKey 'shell\open\command'
$openCommand = '"{0}" "%1"' -f $resolvedExecutable
$description = 'URL:Launcher VI Protocol'

if (Test-Path -LiteralPath $schemeKey) {
    $existingDescription = (Get-Item -LiteralPath $schemeKey).GetValue('')
    if ($existingDescription -ne $description) {
        throw 'The ramirinkovi scheme is already owned by another application; refusing to replace it.'
    }
}

if (-not $PSCmdlet.ShouldProcess($schemeKey, 'Register Launcher VI URL protocol for the current user')) {
    return
}

New-Item -Path $schemeKey -Force | Out-Null
Set-Item -LiteralPath $schemeKey -Value $description
New-ItemProperty -LiteralPath $schemeKey -Name 'URL Protocol' -Value '' -PropertyType String -Force | Out-Null
New-Item -Path $commandKey -Force | Out-Null
Set-Item -LiteralPath $commandKey -Value $openCommand

Write-Output "Registered ramirinkovi:// for the current user: $resolvedExecutable"
