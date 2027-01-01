# 一条命令产出 alpha 安装包：发布应用 → 构建运行时助手 → Inno 编译 → 打更新包 → 生成签名清单。
# 用法：pwsh -NoProfile -File tools\build-installer.ps1 -Version <四段 FileVersion>
param(
    [string]$Version = '',
    [string]$Channel = 'preview',
    [string]$TrustFile = 'Updates\trust.preview.json',
    # Optional local rehearsal only. This never changes the signed update payload.
    [string]$FontBaseline = '',
    [switch]$BuildFontPatch,
    [switch]$LegacyUpgrade,
    # 仅在确认再分发许可后传入仓库外的五音目录，源码构建不含媒体。
    [string]$LicensedUiSoundDirectory = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'LauncherVI.csproj'
$projectXml = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $project)
$label = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$isPreview = $label.Contains('-')
if ($LegacyUpgrade -and (!$isPreview -or $BuildFontPatch -or $FontBaseline)) {
    throw '覆盖版只使用完整预览版安装器，不生成更新清单或精简包。'
}
if ($BuildFontPatch -and ($isPreview -or !$FontBaseline)) {
    throw '字体精简包仅适用于已有正式版字体基线的 2.x 后续版本。'
}
if ($isPreview) {
    $trust = Get-Content -LiteralPath (Join-Path $root $TrustFile) -Raw | ConvertFrom-Json
    if ($Channel -cne 'preview' -or $trust.channel -cne 'preview' -or
        $trust.feedUris.Count -ne 0 -or $trust.manifestPublicKeyPem -cne '') {
        throw '手动预览版须使用独立的空更新源配置。'
    }
} elseif ($Channel -ceq 'preview') {
    throw '正式发行必须显式指定正式通道和更新源。'
}
$fileVersion = [string]($projectXml.SelectSingleNode('/Project/PropertyGroup/FileVersion').'#text')
if (-not $Version) { $Version = $fileVersion }
if ($Version -cne $fileVersion -or $Version -cnotmatch '\A(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}\z') {
    throw "更新包必须用项目的四段 FileVersion：$fileVersion。发布标签请传给 sync-gtahub.ps1 的 -Label。"
}
$publish = Join-Path (Split-Path $root -Parent) '.preview\publish'
if ($LegacyUpgrade) { $publish = Join-Path $publish 'legacy-upgrade' }
$appDir = Join-Path $publish 'alpha1-self-contained'
$prereqDir = Join-Path $publish 'prereq'
$setupDir = Join-Path $publish 'setup'
$feedDir = Join-Path $publish 'feed'
$dotnet = if ($env:LAUNCHER_DOTNET) { $env:LAUNCHER_DOTNET } elseif ($env:DOTNET_ROOT) { Join-Path $env:DOTNET_ROOT 'dotnet.exe' } elseif (Test-Path (Join-Path $env:LOCALAPPDATA 'LauncherVI-dotnet8\dotnet.exe')) { Join-Path $env:LOCALAPPDATA 'LauncherVI-dotnet8\dotnet.exe' } else { 'dotnet' }

Write-Host "== 1/5 发布应用（自包含 Windows App SDK + .NET）"
if (!$LegacyUpgrade) { & (Join-Path $PSScriptRoot 'Sync-ContributorsSnapshot.ps1') -Root $root }
if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
& $dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:Platform=x64 `
    -p:WindowsAppSDKSelfContained=true `
    "-p:LauncherLegacyUpgrade=$($LegacyUpgrade.IsPresent)" `
    -p:LauncherSelfContained=true `
    -p:LauncherSkipNativeBootstrap=true `
    -p:PublishSingleFile=false `
    -o $appDir `
    "-p:UpdateTrustConfigurationFile=$((Resolve-Path (Join-Path $root $TrustFile)).Path)" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "启动器构建失败（退出码 $LASTEXITCODE）" }
$builtVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'LauncherVI.exe')).FileVersion
if ($builtVersion -cne $Version) { throw "构建产物版本 $builtVersion 与发布版本 $Version 不一致。" }

# The installer skips the optional native host. Still check that every entry point
# and the shipped .NET files agree with the repair catalog before packaging.
& (Join-Path $root 'bootstrap/Publish-Host.ps1') -PublishDir $appDir -VerifyOnly

# 先验产物再往里打：0.2.1.2 就是没验这一层发出去的 —— setup 与 zip 里只有 82 MB 的
# 框架依赖输出，没装 Windows App Runtime 的机器一启动就弹「无法加载 Windows App Runtime 1.8」。
$requiredRuntime = 'hostfxr.dll', 'coreclr.dll', 'hostpolicy.dll',
    'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.pri'
$missingRuntime = @($requiredRuntime | Where-Object { -not (Test-Path (Join-Path $appDir $_)) })
if ($missingRuntime.Count -gt 0) {
    throw ("发布产物不是自包含的（缺 " + ($missingRuntime -join ', ') + "）：$appDir`n" +
        "这就是「装完之后启动器还要运行时」的样子。检查 -p:LauncherSelfContained / WindowsAppSDKSelfContained " +
        "有没有真的传到主工程，别把框架依赖的输出当自包含包打进去。")
}
$runtimeConfig = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $appDir 'LauncherVI.runtimeconfig.json') | ConvertFrom-Json
if (-not $runtimeConfig.runtimeOptions.includedFrameworks) {
    throw "LauncherVI.runtimeconfig.json 没有 includedFrameworks：这次发布是框架依赖的，不能当自包含包发。"
}
$whaleSprite = 'assets/themeplayer/ai/danmaku-whale-level-2.png'
if (-not (Test-Path -LiteralPath (Join-Path $appDir $whaleSprite) -PathType Leaf)) {
    throw "发布产物缺少 AI 思考动画资源 $whaleSprite"
}
function Copy-LauncherUiSounds([string]$Source, [string]$AppDirectory) {
    $destination = Join-Path $AppDirectory 'assets/sounds'
    if (Test-Path -LiteralPath $destination) { throw '发布目录中存在来源不明的内置音效。' }
    if (!$Source) { return }
    $files = foreach ($id in 'select', 'selected', 'progress', 'back', 'toggle') {
        $file = Get-Item -LiteralPath (Join-Path $Source "$id.mp3") -ErrorAction Stop
        if ($file.PSIsContainer -or $file.Length -eq 0 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "无效的界面音效：$id.mp3"
        }
        $file
    }
    $null = New-Item -ItemType Directory -Path (Join-Path $destination 'gta-vi') -Force
    foreach ($file in $files) {
        $entry = 'assets/sounds/gta-vi/' + $file.Name
        [IO.File]::Copy($file.FullName, (Join-Path $AppDirectory $entry))
        $entry
    }
}

$uiSounds = @(Copy-LauncherUiSounds $LicensedUiSoundDirectory $appDir)
$appFiles = Get-ChildItem $appDir -Recurse -File
Write-Host ("   产物：{0} 个文件 / {1:N1} MB（自包含 ✓）" -f $appFiles.Count, (($appFiles | Measure-Object Length -Sum).Sum / 1MB))

Write-Host "== 2/5 构建运行时助手"
& $dotnet publish (Join-Path $root 'bootstrap\Prereq\LauncherVI.Prereq.csproj') -c Release "-p:LauncherLegacyUpgrade=$($LegacyUpgrade.IsPresent)" -o $prereqDir | Out-Null
if ($LASTEXITCODE -ne 0) { throw "运行库助手构建失败（退出码 $LASTEXITCODE）" }

Write-Host "== 3/5 Inno Setup 编译"
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw '找不到 ISCC.exe，请先安装 Inno Setup 6（winget install JRSoftware.InnoSetup）' }
$innoOptions = @()
$setupName = "LauncherVI-Setup-$Version.exe"
if ($LegacyUpgrade) {
    $innoOptions += '/DLauncherLegacyUpgrade=1'
    $setupName = "LauncherVI-Upgrade-$Version.exe"
} elseif ($isPreview) { $innoOptions += '/DLauncherPreview=1' }
$innerDir = Join-Path $publish 'inno'
& $iscc @innoOptions "/DAppVersion=$Version" "/DAppFiles=$appDir" "/DOutputDir=$innerDir" `
    "/DPrereqExe=$prereqDir\LauncherVI.Prereq.exe" (Join-Path $root 'bootstrap\installer\installer.iss') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "安装包构建失败（退出码 $LASTEXITCODE）" }
& (Join-Path $root 'bootstrap/installer/Build-SetupBootstrap.ps1') -InputFile (Join-Path $innerDir $setupName) -OutputFile (Join-Path $setupDir $setupName)
$setupInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $setupDir $setupName))
# Inno Setup 为版本字符串预留定长空间，读取时忽略末尾填充空格。
if ($setupInfo.FileVersion.TrimEnd() -cne $Version -or $setupInfo.ProductVersion.TrimEnd() -cne $Version) {
    throw "安装包文件版本或产品版本与项目的四段 FileVersion 不一致。"
}

if ($LegacyUpgrade) {
    Write-Host "旧版覆盖安装器已生成：$setupName。仅手动安装，不上传到在线更新源。"
    return
}

Write-Host "== 4/5 自更新包（zip，只放启动器自己的东西）"
. (Join-Path $PSScriptRoot 'LauncherPayload.ps1')
# 自更新包不带运行时（用户明确的硬需求）：zip 里只有启动器自己的东西，.NET 运行时 /
# Windows App SDK / Windows SDK 投影仍然用安装目录里已经装好的那一份，
# 覆盖式更新不会删它们。首次安装靠 setup exe，那份是完整自包含。
$runtimeIdentity = Get-LauncherRuntimeIdentity -Root $appDir
$payloadSplit = Split-LauncherPayload -Root $appDir
$fontInventory = Get-LauncherFontInventory -Payload $payloadSplit -Version $Version -Channel $Channel
$baselineInventory = $null
$requiredFonts = @()
if ($FontBaseline) {
    try {
        $baselineInventory = Read-LauncherFontBaseline -Path $FontBaseline
        $requiredFonts = @(Get-LauncherUnchangedFonts -Current $fontInventory -Baseline $baselineInventory)
    }
    catch { Write-Warning '字体基线无法核实，保留完整字体。' }
}
Write-Host ("   运行时指纹：{0}" -f $runtimeIdentity)
Write-Host ("   载荷分类：启动器自有 {0} 个 / 运行时与 SDK {1} 个（后者不进 zip）" -f
    $payloadSplit.App.Count, $payloadSplit.Runtime.Count)

New-Item -ItemType Directory -Force -Path $feedDir | Out-Null
$zip = Join-Path $feedDir "LauncherVI-$Version.zip"
$zipInfo = Write-LauncherAppOnlyZip -Payload $payloadSplit -Destination $zip
Write-Host ("   更新包：{0} 个文件 / 未压缩 {1:N1} MB -> {2:N1} MB" -f
    $zipInfo.Count, ($zipInfo.Bytes / 1MB), ((Get-Item $zip).Length / 1MB))

# 第二道自包含闸，语义随发布方式改了：
#   以前 zip 就是整套 payload，所以闸是「根上必须有 hostfxr/WindowsAppRuntime」。
#   现在 zip 只带启动器自有文件、运行时取安装目录里那一份，于是同一道闸反过来钉：
#     带了运行时   → 分类跑偏，zip 白胖几百 MB，而且和「不带运行时」的要求直接冲突
#     缺自有文件   → 更新完缺 dll / 缺 InfoHost，用户升上去就是个坏安装
$forbiddenInZip = @(
    'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'Microsoft.WindowsAppRuntime.dll',
    'Microsoft.ui.xaml.dll', 'Microsoft.Windows.SDK.NET.dll', 'onnxruntime.dll', 'DirectML.dll'
)
$requiredInZip = @(
    'LICENSE.md', 'Resources/Horizon/Avenue.png', 'Resources/fonts/Audiowide-Regular.ttf',
    'Resources/Multiplayer/Bayside.png', 'Resources/Multiplayer/Coast.png', 'Resources/Multiplayer/Coupe.png',
    'Resources/Multiplayer/Lettering.png', 'Resources/Multiplayer/Motel.png', 'Resources/Multiplayer/Promenade.png',
    'Resources/Multiplayer/Shorelines.png', 'Resources/Multiplayer/Ursa.png', 'Resources/Multiplayer/Vignettes.png',
    $whaleSprite,
    'licenses/fluentui-system-icons.txt', 'licenses/webwallgl.txt',
    'LauncherVI.exe', 'LauncherVI.dll', 'LauncherVI.deps.json', 'LauncherVI.runtimeconfig.json',
    'LauncherVI.pri', 'src/App/App.xbf', 'App.xbf', 'Markdig.dll',
    'LauncherVI.InfoHost.exe', 'LauncherVI.InfoHost.dll', 'LauncherVI.InfoHost.pri',
    'LauncherVI.UpdateHelper.exe', 'LauncherVI.UpdateHelper.dll', 'LauncherVI.UpdateHelper.files',
    'widgets/com.launcher.danmaku/plugin.json',
    'widgets/com.launcher.danmaku/LauncherV.Danmaku.dll',
    'widgets/com.launcher.danmaku/LauncherV.Danmaku.deps.json',
    'widgets/com.launcher.danmaku/assets/whale/whale_001.png',
    'assets/themeplayer/index.html', 'assets/wallpaper-scene/index.html', 'assets/wallpaper-scene/scene.js', 'assets/wallpaper-scene/video.html', 'Microsoft.Web.WebView2.Core.dll'
)
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try { $zipEntries = @($archive.Entries | ForEach-Object { $_.FullName }) }
finally { $archive.Dispose() }
if ($zipEntries | Where-Object { $_.Replace('\', '/').StartsWith('plugins/com.launcher.danmaku/', [StringComparison]::OrdinalIgnoreCase) }) {
    throw 'Installer payload still contains the obsolete danmaku plugin.'
}
foreach ($requiredEntry in ($requiredInZip + $uiSounds)) {
    if ($zipEntries -notcontains $requiredEntry) { throw "更新包缺少 $requiredEntry（更新完会缺文件）：$zip" }
}
foreach ($entry in $zipEntries) {
    if ($entry.Replace('\', '/').StartsWith('assets/sounds/', [StringComparison]::OrdinalIgnoreCase) -and
        $uiSounds -cnotcontains $entry) {
        throw "更新包包含未指定的界面音效：$entry"
    }
    if ($forbiddenInZip -contains (Split-Path $entry -Leaf)) {
        throw ("更新包里带了运行时文件 {0}：自更新包只放启动器自有文件，运行时用安装目录里那份。" -f $entry +
            '检查 tools\LauncherPayload.ps1 的分类表。')
    }
}

Assert-LauncherZipFonts -Path $zip -Inventory $fontInventory
if ($requiredFonts.Count -eq 6) {
    $testZip = Write-LauncherOfflineFontTestZip -Payload $payloadSplit -Current $fontInventory -Baseline $baselineInventory
    Write-Host ("   字体离线演练通过，压缩后减少 {0:N0} 字节。测试包不签名，不进入 feed。" -f
        ((Get-Item -LiteralPath $zip).Length - (Get-Item -LiteralPath $testZip.Path).Length))
} elseif ($FontBaseline) {
    Write-Host '   字体清单不能复用，跳过精简演练。'
}

Write-Host "== 5/5 签名清单"
$size = (Get-Item $zip).Length
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
$payload = [ordered]@{
    schema      = 1
    version     = $Version
    channel     = $Channel
    packageFile = "LauncherVI-$Version.zip"
    # 客户端拿它比对「本机装着的运行时」：不一致就不用 zip 覆盖，改为提示走安装包。
    runtime     = $runtimeIdentity
    sha256      = $sha
    sizeBytes   = $size
    publishedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
} | ConvertTo-Json -Compress
$payloadBytes = [Text.Encoding]::UTF8.GetBytes($payload)
$keyPath = Join-Path (Split-Path $root -Parent) '.server-access\launcher-update-alpha.private.pem'
if (-not (Test-Path $keyPath)) { throw "缺少更新签名私钥：$keyPath" }
$rsa = [System.Security.Cryptography.RSA]::Create()
$rsa.ImportFromPem((Get-Content -Raw -Encoding UTF8 $keyPath))
$signature = $rsa.SignData($payloadBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.RSASignaturePadding]::Pss)
try {
    # Keep the complete signed upgrade for the 1.2.1 bridge. The optional
    # schema-2 patch belongs to a separate endpoint for later 2.x clients.
    if ($BuildFontPatch -and $requiredFonts.Count -eq 6 -and
        [version]$Version -gt [version]'2.0.0.0' -and
        [version]$baselineInventory.version -ge [version]'2.0.0.0') {
        $patchDir = Join-Path $publish "font-patch-$Version"
        New-Item -ItemType Directory -Path $patchDir -ErrorAction Stop | Out-Null
        $patchPath = Join-Path $patchDir "LauncherVI-$Version.zip"
        Copy-Item -LiteralPath $testZip.Path -Destination $patchPath
        Assert-LauncherZipFonts -Path $patchPath -Inventory $fontInventory -WithoutFonts
        $patch = $payload | ConvertFrom-Json -AsHashtable -DateKind String
        $patch.schema = 2
        $patch.requiredFonts = $requiredFonts
        $patch.sha256 = (Get-FileHash -LiteralPath $patchPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $patch.sizeBytes = (Get-Item -LiteralPath $patchPath).Length
        $patchBytes = [Text.Encoding]::UTF8.GetBytes(($patch | ConvertTo-Json -Depth 5 -Compress))
        $patchSignature = $rsa.SignData($patchBytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pss)
        $patchEnvelope = [ordered]@{
            payload = [Convert]::ToBase64String($patchBytes)
            signature = [Convert]::ToBase64String($patchSignature)
        } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText((Join-Path $patchDir 'manifest.json'), $patchEnvelope + "`n")
    }
} finally { $rsa.Dispose() }
$envelope = [ordered]@{
    payload   = [Convert]::ToBase64String($payloadBytes)
    signature = [Convert]::ToBase64String($signature)
} | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $feedDir 'manifest.json'), $envelope + "`n")
Copy-Item (Join-Path $feedDir 'manifest.json') (Join-Path $feedDir 'manifest-mirror.json') -Force
Write-LauncherFontInventory -Inventory $fontInventory -Path (Join-Path $publish 'font-inventory.json')

Write-Host ""
$setupExe = Get-ChildItem $setupDir -Filter "LauncherVI-Setup-$Version.exe" | Select-Object -First 1
if (-not $setupExe) { throw "安装包没生成：$setupDir 里没有 LauncherVI-Setup-$Version.exe" }
Write-Host ("安装包  : " + $setupExe.FullName + "  ($([math]::Round($setupExe.Length/1MB,1)) MB)")
if ($isPreview) {
    Write-Host "预览版 $label 仅公开完整安装器。签名清单和增量包仅供离线检查。"
    return
}
Write-Host ("更新包  : $zip  ($([math]::Round($size/1MB,1)) MB) [仅用于 R2 在线热更新，不含运行时；独立绿色版请用 tools\Build-Portable.ps1]")
Write-Host ("清单    : " + (Join-Path $feedDir 'manifest.json'))
Write-Host ""
if ([version]$Version -gt [version]'1.2.1.0') {
    Write-Host "旧 manifest.json 必须继续提供 1.2.1.0。首次 2.0 升级使用独立 manifest-v2.json 和含字体的完整应用包，详见 Updates/README.md。"
    return
}
Write-Host "上传到 R2（读 tools\secrets\cloudflare-r2.token）："
Write-Host "  pwsh -NoProfile -File tools\publish-update.ps1 -Version $Version -Channel $Channel -Proxy http://127.0.0.1:7890"
Write-Host ""
Write-Host "同步到 gtahub（读 tools\secrets\gtahub.token，发版时必做）："
Write-Host "  pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890"
Write-Host "  pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version $Version -Prerelease -ChangelogFile <发布说明.md> -Proxy http://127.0.0.1:7890"
