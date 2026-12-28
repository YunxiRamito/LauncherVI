# 把安装阶段产出的自更新包与签名清单传到 R2（启动器「检查更新」读的就是这里）。
#
# 凭据从 tools\secrets\cloudflare-r2.token 读（不进版本库）；也可以直接用环境变量
# CLOUDFLARE_API_TOKEN 覆盖。用法：
#   pwsh -NoProfile -File tools\publish-update.ps1 -Version <四段 FileVersion>
#   加上 -Proxy http://127.0.0.1:7890 走代理（本机直连 R2 只有 180 KB/s 左右）
#   可选加上 -NotifyGroups（兼容别名 -NotifyGroup8，或 -NotifyDryRun 预览）在 R2 验证通过后调用本地通知钩子批量发送发版公告
param(
    [string]$Version = '',
    [string]$Channel = 'alpha',
    [string]$NotesFile = '',
    [string]$AccountId = 'e4d6390df02bcdd069adf5d4916b4ff3',
    [string]$Bucket = 'launcher-assets',
    [string]$Origin = 'https://dl.ramirinko.top',
    [string]$Proxy = '',
    [int]$Attempts = 6,
    [Alias('NotifyGroup8')]
    [switch]$NotifyGroups,
    [switch]$NotifyDryRun,
    [string]$ReleaseLabel = '',
    [string]$NotifySummary = '',
    [string[]]$NotifyNotes = @(),
    [string]$NotifyGitHubUrl = '',
    [string]$NotifyGtahubUrl = '',
    [string]$NotifyGroupIds = '',
    [int]$NotifyDelayMs = -1,
    [string]$NotifyScript = '',
    [switch]$NoHotUpdate
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$projectXml = [xml](Get-Content -Raw -LiteralPath (Join-Path $root 'LauncherVI.csproj'))
if ($Channel -eq 'preview' -or $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Contains('-')) {
    throw '预览版禁止写入正式更新源。请单独发布预发布安装器。'
}
$projFileVer = [string]($projectXml.SelectSingleNode('/Project/PropertyGroup/FileVersion').'#text')
if (-not $Version) {
    $Version = $projFileVer
}
$resolvedLabel = if ($ReleaseLabel) {
    $ReleaseLabel.Trim()
} else {
    $projVer = [string]($projectXml.SelectSingleNode('/Project/PropertyGroup/Version').'#text')
    if ($projVer -and $Version -ceq $projFileVer) { $projVer.Trim() } else { $Version }
}
if ($Version -cnotmatch '\A(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}\z') {
    throw '更新包版本必须是四段 FileVersion。'
}
$feed = Join-Path (Split-Path $root -Parent) '.preview\publish\feed'

$tokenFile = Join-Path $PSScriptRoot 'secrets\cloudflare-r2.token'
$token = if ($env:CLOUDFLARE_API_TOKEN) { $env:CLOUDFLARE_API_TOKEN.Trim() }
         elseif (Test-Path $tokenFile) { (Get-Content $tokenFile -Raw).Trim() }
         else { '' }
if (-not $token) {
    throw "没有 R2 凭据：放一份到 tools\secrets\cloudflare-r2.token，或设置 CLOUDFLARE_API_TOKEN。"
}

$zip = Join-Path $feed "LauncherVI-$Version.zip"
$manifest = Join-Path $feed 'manifest.json'
$mirror = Join-Path $feed 'manifest-mirror.json'
foreach ($file in @($zip, $manifest, $mirror)) {
    if (-not (Test-Path $file)) { throw "缺少产物：$file（先跑 tools\build-installer.ps1）" }
}

$wrangler = Join-Path (Split-Path $root -Parent) '.preview\wrangler\node_modules\wrangler\bin\wrangler.js'
if (-not (Test-Path $wrangler)) { throw "找不到 wrangler：$wrangler" }
$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if (-not $node) { $node = 'E:\Nodejs\node.exe' }
if (-not (Test-Path $node)) { throw "找不到 node.exe（wrangler 需要它）" }

$env:CLOUDFLARE_API_TOKEN = $token
$env:CLOUDFLARE_ACCOUNT_ID = $AccountId
if ($Proxy) {
    $env:HTTPS_PROXY = $Proxy
    $env:HTTP_PROXY = $Proxy
}

# 安装包也放一份到 R2：官网/群公告直接用这个链接，不用去翻 GitHub Release。
# 除了带版本号的那份，再写一份 LauncherVI-Setup-latest.exe 当固定链接，
# 这样对外只需要记一个地址。
$setupDir = Join-Path (Split-Path $root -Parent) '.preview\publish\setup'
$setupExe = Join-Path $setupDir "LauncherVI-Setup-$Version.exe"
if (-not (Test-Path $setupExe)) { throw "缺少安装包：$setupExe（先跑 tools\build-installer.ps1）" }

$uploads = @(
    @{ Key = "launcher/packages/LauncherVI-$Version.zip"; File = $zip },
    @{ Key = "launcher/setup/LauncherVI-Setup-$Version.exe"; File = $setupExe },
    @{ Key = 'launcher/setup/LauncherVI-Setup-latest.exe'; File = $setupExe },
    @{ Key = 'launcher/manifest.json'; File = $manifest },
    @{ Key = 'launcher/manifest-mirror.json'; File = $mirror }
)

# 可选更新日志（Markdown）：优先用 -NotesFile，否则自动查找 .preview\publish\feed\notes-<Version>.md。
$resolvedNotes = if ($NotesFile) { $NotesFile } else { Join-Path $feed "notes-$Version.md" }
$hasNotes = $false
if ($resolvedNotes -and (Test-Path -LiteralPath $resolvedNotes)) {
    $uploads += @{ Key = "launcher/notes/$Version.md"; File = $resolvedNotes; ContentType = 'text/markdown; charset=utf-8' }
    $hasNotes = $true
} elseif ($NotesFile) {
    throw "找不到更新日志文件：$NotesFile"
}

foreach ($item in $uploads) {
    $sizeMb = [math]::Round((Get-Item $item.File).Length / 1MB, 1)
    $done = $false
    for ($attempt = 1; $attempt -le $Attempts -and -not $done; $attempt++) {
        Write-Host ("==> {0}（{1} MB，第 {2}/{3} 次）" -f $item.Key, $sizeMb, $attempt, $Attempts)
        $wranglerArgs = @($wrangler, 'r2', 'object', 'put', "$Bucket/$($item.Key)", '--file', $item.File)
        if ($item.ContentType) { $wranglerArgs += @('--content-type', $item.ContentType) }
        $output = & $node @wranglerArgs 2>&1
        if ($LASTEXITCODE -eq 0) {
            $done = $true
        }
        else {
            Write-Host ("    失败：{0}" -f (($output | Select-Object -Last 2) -join ' '))
            Start-Sleep -Seconds ([math]::Min(30, 3 * $attempt))
        }
    }
    if (-not $done) { throw "上传失败：$($item.Key)" }
}

# ── 清理旧版本 ───────────────────────────────────────────────────────────
# 只留当前版本：旧 zip 和旧安装包都删掉，否则桶里越攒越大，用户也容易点到旧版。
# wrangler 没有 list，所以走 Cloudflare REST（同一份令牌，需要 R2 读写权限）。
function Get-R2Keys([string]$prefix) {
    $uri = "https://api.cloudflare.com/client/v4/accounts/$AccountId/r2/buckets/$Bucket/objects?prefix=$prefix&per_page=200"
    $response = Invoke-RestMethod -Uri $uri -Headers @{ Authorization = "Bearer $token" } -TimeoutSec 60
    if (-not $response.success) { throw "列不出 $prefix 下的对象" }
    return @($response.result | ForEach-Object { $_.key })
}

function Remove-R2Key([string]$key) {
    $encoded = [uri]::EscapeDataString($key)
    $uri = "https://api.cloudflare.com/client/v4/accounts/$AccountId/r2/buckets/$Bucket/objects/$encoded"
    $response = Invoke-RestMethod -Method Delete -Uri $uri -Headers @{ Authorization = "Bearer $token" } -TimeoutSec 60
    if (-not $response.success) { throw "删不掉 $key" }
}

Write-Host ''
Write-Host '==> 清理旧版本'

$keepPackage = "launcher/packages/LauncherVI-$Version.zip"
foreach ($key in Get-R2Keys 'launcher/packages/') {
    if ($key -eq $keepPackage) { continue }
    Remove-R2Key $key
    Write-Host ("    删除 {0}" -f $key)
}

$keepSetup = @(
    "launcher/setup/LauncherVI-Setup-$Version.exe",
    'launcher/setup/LauncherVI-Setup-latest.exe'
)
foreach ($key in Get-R2Keys 'launcher/setup/') {
    if ($keepSetup -contains $key) { continue }
    Remove-R2Key $key
    Write-Host ("    删除 {0}" -f $key)
}

Write-Host ''
Write-Host '==> 验证公网可读'

function Get-Remote([string]$path) {
    $url = "$Origin/$path"
    try {
        $response = Invoke-WebRequest -Uri $url -Method Head -TimeoutSec 30 -UseBasicParsing
        return [pscustomobject]@{ Url = $url; Ok = $true; Length = $response.Headers['Content-Length'] }
    }
    catch {
        return [pscustomobject]@{ Url = $url; Ok = $false; Length = $null }
    }
}

$manifestRemote = Get-Remote 'launcher/manifest.json'
$mirrorRemote = Get-Remote 'launcher/manifest-mirror.json'
$packageRemote = Get-Remote "launcher/packages/LauncherVI-$Version.zip"
$setupRemote = Get-Remote "launcher/setup/LauncherVI-Setup-$Version.exe"
$latestRemote = Get-Remote 'launcher/setup/LauncherVI-Setup-latest.exe'

$verifyList = @($manifestRemote, $mirrorRemote, $packageRemote, $setupRemote, $latestRemote)
if ($hasNotes) {
    $notesRemote = Get-Remote "launcher/notes/$Version.md"
    $verifyList += $notesRemote
}
foreach ($result in $verifyList) {
    Write-Host ("    {0}  {1}  length={2}" -f ($(if ($result.Ok) { 'OK  ' } else { 'FAIL' })), $result.Url, $result.Length)
}

$expected = (Get-Item $zip).Length
if ($packageRemote.Ok -and $packageRemote.Length -eq "$expected") {
    Write-Host "    包长度一致：$expected 字节"
}
elseif ($packageRemote.Ok) {
    Write-Host ("    注意：包长度 {0} ≠ 本地 {1}（可能还在传播）" -f $packageRemote.Length, $expected)
}

if (-not ($manifestRemote.Ok -and $mirrorRemote.Ok)) { throw '清单没有全部可读，发布未完成。' }
Write-Host ''
Write-Host "完成：channel=$Channel version=$Version label=$resolvedLabel"

# ── 可选：发布后批量推送社区群更新公告（动态拉取官网群号、零硬编码密钥；失败仅警告，不回滚已完成的 R2 推包） ──
$parentToolsDir = Join-Path (Split-Path $root -Parent) 'tools'
$resolvedNotifyScript = if ($NotifyScript) {
    $NotifyScript
} elseif ($env:LAUNCHER_NOTIFY_SCRIPT) {
    $env:LAUNCHER_NOTIFY_SCRIPT
} elseif (Test-Path -LiteralPath (Join-Path $parentToolsDir 'notify-qq-groups.cjs')) {
    Join-Path $parentToolsDir 'notify-qq-groups.cjs'
} else {
    Join-Path $parentToolsDir 'notify-qq-group8.cjs'
}

$fixedSetupUrl = "$Origin/launcher/setup/LauncherVI-Setup-latest.exe"

if ($NotifyGroups -or $NotifyDryRun) {
    Write-Host ''
    Write-Host '==> 社区群批量发版通知'
    if (-not (Test-Path -LiteralPath $resolvedNotifyScript)) {
        Write-Warning "未找到通知脚本：$resolvedNotifyScript（R2 推包已完成，可稍后手动发公告）"
    } else {
        $notifyArgs = @(
            $resolvedNotifyScript,
            'launcher-release',
            '--version', $Version,
            '--label', $resolvedLabel,
            '--channel', $Channel,
            '--download-url', $fixedSetupUrl,
            '--soft-fail'
        )
        if ($hasNotes -and $resolvedNotes) {
            $notifyArgs += @('--notes-file', $resolvedNotes)
        }
        if ($NotifySummary) { $notifyArgs += @('--summary', $NotifySummary) }
        foreach ($note in $NotifyNotes) {
            if ($note) { $notifyArgs += @('--note', $note) }
        }
        if ($NotifyGitHubUrl) { $notifyArgs += @('--github-url', $NotifyGitHubUrl) }
        if ($NotifyGtahubUrl) { $notifyArgs += @('--gtahub-url', $NotifyGtahubUrl) }
        if ($NotifyGroupIds) { $notifyArgs += @('--groups', $NotifyGroupIds) }
        if ($NotifyDelayMs -ge 0) { $notifyArgs += @('--delay-ms', [string]$NotifyDelayMs) }
        if ($NoHotUpdate) { $notifyArgs += @('--hot-update', 'no') }
        if ($NotifyDryRun) { $notifyArgs += '--dry-run' }
        try {
            & $node @notifyArgs
        } catch {
            Write-Warning ("社区群批量通知执行异常（R2 推包已完成，请稍后手动补发）：{0}" -f $_.Exception.Message)
        }
    }
} elseif (Test-Path -LiteralPath $resolvedNotifyScript) {
    $notesHint = if ($hasNotes -and $resolvedNotes) { " --notes-file `"$resolvedNotes`"" } else { '' }
    Write-Host ''
    Write-Host '提示：完成 GitHub / gtahub / 官网更新日志后，可执行社区群批量发版通知（默认动态拉取官网全部群，先加 --dry-run 预览）：'
    Write-Host ("    node `"{0}`" launcher-release --version {1} --label {2}{3} --dry-run" -f $resolvedNotifyScript, $Version, $resolvedLabel, $notesHint)
}
