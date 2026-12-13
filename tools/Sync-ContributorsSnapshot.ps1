# Fetches the latest community contributors & Manage-access creators snapshot from vi/vix
# into Resources/seed/contributors.json so every Launcher VI release ships an up-to-date offline fallback.
param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'

$target = Join-Path $Root 'Resources\seed\contributors.json'
$endpoints = @(
    'https://vi.ramirinko.top/api/about/contributors',
    'https://vix.ramirinko.top/api/about/contributors'
)

$saved = $false
foreach ($url in $endpoints) {
    try {
        $raw = Invoke-RestMethod -Uri $url -TimeoutSec 8 -Headers @{ 'User-Agent' = 'LauncherVI-Build/1.0'; 'Accept' = 'application/json' }
        if ($null -ne $raw -and $null -ne $raw.contributors -and $raw.contributors.Count -gt 0) {
            $dir = Split-Path $target -Parent
            if (-not (Test-Path -LiteralPath $dir)) {
                New-Item -ItemType Directory -Path $dir -Force | Out-Null
            }
            $json = ($raw | ConvertTo-Json -Depth 6) + "`n"
            [System.IO.File]::WriteAllText($target, $json, [System.Text.UTF8Encoding]::new($false))
            Write-Host "Synced contributors snapshot ($($raw.contributors.Count) entries, source=$($raw.creatorsSource)) from $url"
            $saved = $true
            break
        }
    }
    catch {
        Write-Warning "Failed to refresh contributors snapshot from ${url}: $($_.Exception.Message)"
    }
}

if (-not $saved) {
    if (Test-Path -LiteralPath $target) {
        Write-Warning "Using existing contributors snapshot at $target"
    }
    else {
        throw "Could not fetch contributors snapshot and no local fallback exists at $target"
    }
}
