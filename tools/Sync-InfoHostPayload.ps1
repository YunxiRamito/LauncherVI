# 把 InfoHost 的发布产物并进启动器 payload。
#
# InfoHost 是独立进程（WinUI 自带 Application.Start，一个进程只能有一个 Application），
# 但它自包含发布会带一整套 .NET 运行时 + Windows App SDK + Windows SDK 投影 —— 与启动器
# 自己那份逐字节相同。所以这里只补「启动器 payload 里没有」的文件，其余一律靠共享。
#
# 同名但内容不同的文件**不是警告而是错误**：那是两套 Windows App SDK / .NET 运行时混在
# 同一个目录里，症状是 UI 线程随机抛 RPC_E_WRONG_THREAD 或进程起不来。
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Destination,
    # 只在开发构建（bin\）用：bin 里的运行时文件可能是上一轮构建留下的旧副本，与 InfoHost
    # 刚发布出来的不一致并不影响「装出来的包」；发布路径必须逐个逐字节一致，那是签名清单
    # 覆盖的东西，也是两边真的共享同一份运行时的证据。
    [switch]$AllowExistingMismatch
)

$ErrorActionPreference = 'Stop'

$source = (Resolve-Path -LiteralPath $Source).Path
if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
}
$destination = (Resolve-Path -LiteralPath $Destination).Path

# 少了任何一个，InfoHost 起来就只会静默退出（拿不到 pri → 白窗口 / 找不到依赖 → 直接死）。
$required = @(
    'LauncherVI.InfoHost.exe',
    'LauncherVI.InfoHost.dll',
    'LauncherVI.InfoHost.deps.json',
    'LauncherVI.InfoHost.runtimeconfig.json',
    'LauncherVI.InfoHost.pri',
    'App.xbf',
    'Markdig.dll'
)

$sourcePrefix = $source.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$copied = [Collections.Generic.List[string]]::new()
$shared = 0
$missing = [Collections.Generic.List[string]]::new()

foreach ($requiredName in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $source $requiredName) -PathType Leaf)) {
        $missing.Add($requiredName)
    }
}
if ($missing.Count -gt 0) {
    throw ("InfoHost 发布产物里缺少 " + ($missing -join ', ') + "：$source`n" +
        '这是 Publish 没有真的跑起来（或 LauncherInfoHostPublishDir 里是旧产物）。')
}

# InfoHost 自身产物：开发目录增量构建时已存在旧版本，必须始终覆盖更新，不能当成「共享运行时」跳过。
$infoHostOwned = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($ownedName in @(
    'LauncherVI.InfoHost.exe',
    'LauncherVI.InfoHost.dll',
    'LauncherVI.InfoHost.pdb',
    'LauncherVI.InfoHost.deps.json',
    'LauncherVI.InfoHost.runtimeconfig.json',
    'LauncherVI.InfoHost.pri'
)) {
    [void]$infoHostOwned.Add($ownedName)
}

foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
    $relative = $file.FullName.Substring($sourcePrefix.Length)
    $target = Join-Path $destination $relative

    if (-not $infoHostOwned.Contains($relative) -and (Test-Path -LiteralPath $target -PathType Leaf)) {
        $existing = Get-Item -LiteralPath $target -Force
        $sameLength = $existing.Length -eq $file.Length
        if ($sameLength -and
            (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
            $shared++
            continue
        }
        if (-not $AllowExistingMismatch) {
            throw ("InfoHost 与启动器 payload 里的同名文件内容不一致：$relative`n" +
                "  启动器：$target ($($existing.Length) 字节)`n" +
                "  InfoHost：$($file.FullName) ($($file.Length) 字节)`n" +
                '两套运行时/SDK 混在同一目录会随机崩。检查两边是不是用了同一个 WindowsAppSDK 版本与同一份 LauncherSelfContained 设置。')
        }
        $shared++
        continue
    }

    $parent = Split-Path -Path $target -Parent
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    $copied.Add($relative)
}

Write-Host ("   InfoHost：共享 {0} 个文件 / 自带 {1} 个（{2:N2} MB）" -f $shared, $copied.Count,
    (($copied | ForEach-Object { (Get-Item -LiteralPath (Join-Path $destination $_)).Length } | Measure-Object -Sum).Sum / 1MB))
