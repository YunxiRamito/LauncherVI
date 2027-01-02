# 发布载荷的两件事，从 build-installer.ps1 里拆出来单独放，方便单独验证：
#
#   1) 运行时指纹 —— 自更新 zip 不带运行时，所以要能判断「清单假设的运行时」和
#      「本机装着的运行时」是不是同一份。算法必须和 Updates\UpdateRuntimeIdentity.cs 完全一致：
#      三个 FileVersion 去掉构建号，逗号归一成点。WinUI 的本地化版本须先核对实发文件。
#   2) 载荷分类 —— 安装包(payload)与更新包(app-only zip)的分工。分类只有三种结果：
#      app / runtime / 未知（未知直接报错，构建失败）。这保证了以后新加的文件不会悄悄
#      漏进更新包（更新完缺文件），也不会把几百 MB 运行时塞进 zip。
#
# 更新包与安装包的分工（用户明确的硬需求）：
#   安装包 LauncherVI-Setup-<ver>.exe：完整自包含 payload，首次安装靠它，运行时全都在。
#   更新包 LauncherVI-<ver>.zip     ：只放启动器自己的东西（exe/dll、插件、资源、
#                                     InfoHost 自身、helper、脚本），运行时与 SDK 一坨留给
#                                     已经装好的那一份 —— 覆盖式更新不会删它们。

Set-StrictMode -Version Latest

$script:LauncherWhaleSprite = 'assets/themeplayer/ai/danmaku-whale-level-2.png'
$script:LauncherModuleFiles = @(
    'LauncherVI.Workshop.dll', 'LauncherVI.Multiplayer.dll',
    'LauncherVI.CloudSave.dll', 'LauncherVI.Repository.dll'
)

# 判断某个相对路径属于「启动器自有」还是「运行时/SDK」。
$script:AppFileNames = @(
    'LICENSE.md'
    'LauncherVI.exe'
    'LauncherVI.dll'
    'LauncherVI.deps.json'
    'LauncherVI.runtimeconfig.json'
    'LauncherVI.pri'
    'LauncherVI.PluginApi.dll'
    'LauncherVI.PluginApi.pri'
    'LauncherVI.PluginApi.xml'
    'LauncherVI.Updates.dll'
    'LauncherVI.UpdateHelper.exe'
    'LauncherVI.UpdateHelper.dll'
    'LauncherVI.UpdateHelper.deps.json'
    'LauncherVI.UpdateHelper.runtimeconfig.json'
    'LauncherVI.UpdateHelper.files'
    'Markdig.dll'
    'App.xbf'
    # WebView2 的托管/原生宿主：主题画布要用，版本跟着代码走，不算「运行时那一坨」。
    'Microsoft.Web.WebView2.Core.dll'
    'Microsoft.Web.WebView2.Core.Projection.dll'
    'WebView2Loader.dll'
    # Win2D（设置抽屉实时模糊）：托管投影与互操作库随代码走，必须进热更新包。
    'Microsoft.Graphics.Canvas.dll'
    'Microsoft.Graphics.Canvas.Interop.dll'
    'Register-LauncherProtocol.ps1'
    'Unregister-LauncherProtocol.ps1'
) + $script:LauncherModuleFiles

$script:AppPrefixes = @(
    'plugins\'
    'widgets\'
    'assets\'
    'src\'
    'Resources\'
    'themepack\'
    'data\'
    '.agents\skills\'
)

$script:AppNamePrefixes = @(
    'LauncherVI.InfoHost.'
    'LauncherVI.ConsoleHost.'
)

$script:RuntimeFileNames = @(
    'coreclr.dll'
    'clrjit.dll'
    'clrgc.dll'
    'clretwrc.dll'
    'hostfxr.dll'
    'hostpolicy.dll'
    'mscordaccore.dll'
    'mscordbi.dll'
    'mscorrc.dll'
    'createdump.exe'
    'mscorlib.dll'
    'netstandard.dll'
    'Microsoft.CSharp.dll'
    'Microsoft.VisualBasic.dll'
    'Microsoft.VisualBasic.Core.dll'
    'Microsoft.DiaSymReader.Native.amd64.dll'
    'WindowsBase.dll'
    'System.dll'
    'System.Core.dll'
    'System.Xml.dll'
    'System.Data.dll'
    'MRM.dll'
    'DWriteCore.dll'
    'dcompi.dll'
    'dwmcorei.dll'
    'DwmSceneI.dll'
    'CoreMessagingXP.dll'
    'marshal.dll'
    'wuceffectsi.dll'
    'WinUIEdit.dll'
    'msquic.dll'
    'RestartAgent.exe'
    'WindowsAppRuntime.png'
    'Microsoft.Windows.SDK.NET.dll'
    'WinRT.Runtime.dll'
    'Microsoft.WinUI.dll'
    'Microsoft.WindowsAppRuntime.pri'
    'DirectML.dll'
    'onnxruntime.dll'
    'onnxruntime_providers_shared.dll'
    'Microsoft.ML.OnnxRuntime.dll'
    'PushNotificationsLongRunningTask.ProxyStub.dll'
    'SessionHandleIPCProxyStub.dll'
)

$script:RuntimePatterns = @(
    '^(System|Microsoft\.Win32)\.[^\\]+\.(dll|exe)$'
    '^System\.IO\.Compression\.Native\.dll$'
    '^mscordaccore_amd64_.*\.dll$'
    '^Microsoft\.Windows\.[^\\]+\.(dll|winmd)$'
    '^Microsoft\.WindowsAppRuntime(\..*)?$'
    '^Microsoft\.UI\..*$'
    '^Microsoft\.Graphics(\..*)?$'
    '^Microsoft\.Foundation\.winmd$'
    '^Microsoft\.Security\..*$'
    '^Microsoft\.Internal\..*$'
    '^Microsoft\.InteractiveExperiences\..*$'
    '^Microsoft\.DirectManipulation\.dll$'
    '^Microsoft\.InputStateManager\.dll$'
    '^WindowsAppSdk\..*$'
    '^WindowsAppRuntime\..*$'
    '^workloads.*\.json$'
    '^NpuDetect\\.*$'
    '^[^\\]+\\[^\\]+\.mui$'
)

function Get-LauncherPayloadClass {
    param([Parameter(Mandatory = $true)][string]$RelativePath)

    $relative = $RelativePath.Replace('/', '\')
    $name = Split-Path -Path $relative -Leaf

    if ($name -like '*.pdb') { return 'unknown' }
    if ($relative -in 'licenses\fluentui-system-icons.txt', 'licenses\webwallgl.txt') { return 'app' }
    if ($script:AppFileNames -contains $name) { return 'app' }
    foreach ($prefix in $script:AppNamePrefixes) {
        if ($name.StartsWith($prefix, [StringComparison]::Ordinal)) { return 'app' }
    }
    foreach ($prefix in $script:AppPrefixes) {
        if ($relative.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return 'app' }
    }
    if ($script:RuntimeFileNames -contains $name) { return 'runtime' }
    foreach ($pattern in $script:RuntimePatterns) {
        if ($relative -match $pattern) { return 'runtime' }
    }
    return 'unknown'
}

# 把发布目录分成 app / runtime 两份；出现无法分类的文件就抛错（构建失败，别静默漏文件）。
function Split-LauncherPayload {
    param([Parameter(Mandatory = $true)][string]$Root)

    $resolved = (Resolve-Path -LiteralPath $Root).Path
    $prefix = $resolved.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $app = [Collections.Generic.List[string]]::new()
    $runtime = [Collections.Generic.List[string]]::new()
    $unknown = [Collections.Generic.List[string]]::new()

    foreach ($file in Get-ChildItem -LiteralPath $resolved -Recurse -File) {
        $relative = $file.FullName.Substring($prefix.Length)
        switch (Get-LauncherPayloadClass -RelativePath $relative) {
            'app' { $app.Add($relative) }
            'runtime' { $runtime.Add($relative) }
            default { $unknown.Add($relative) }
        }
    }

    if ($unknown.Count -gt 0) {
        throw (("发布载荷里有 {0} 个文件分不清是「启动器自有」还是「运行时」：`n  {1}`n" +
            '请在 tools\LauncherPayload.ps1 的分类表里补上它 —— 分不清就代表更新包会漏文件或带着几百 MB 运行时。') -f
            $unknown.Count, ($unknown -join "`n  "))
    }

    [pscustomobject]@{ Root = $resolved; App = $app.ToArray(); Runtime = $runtime.ToArray() }
}

# The release inventory includes the license and history files. A change to any
# of them disqualifies the entire font set from reuse, even when the TTFs match.
$script:LauncherFontNames = @(
    'Audiowide-FONTLOG.txt', 'Audiowide-OFL.txt', 'Audiowide-Regular.ttf',
    'BarlowCondensed-ExtraBold.ttf', 'BarlowCondensed-OFL.txt',
    'DMSerifDisplay-OFL.txt', 'DMSerifDisplay-Regular.ttf',
    'RacingSansOne-FONTLOG.txt', 'RacingSansOne-OFL.txt', 'RacingSansOne-Regular.ttf',
    'RussoOne-FONTLOG.txt', 'RussoOne-OFL.txt', 'RussoOne-Regular.ttf',
    'SmileySans-OFL.txt', 'SmileySans-Oblique.ttf'
)

function Get-LauncherFontInventory {
    param(
        [Parameter(Mandatory)]$Payload,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$Channel
    )
    if ($Version -cne ([version]$Version).ToString(4)) { throw 'Expected a four-part font inventory version.' }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $paths = [string[]]@($Payload.App | ForEach-Object { $_.Replace('\', '/') } | Where-Object { $_ -like 'Resources/fonts/*' })
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    foreach ($required in $script:LauncherFontNames) {
        if ("Resources/fonts/$required" -cnotin $paths) { throw "Missing font resource: $required" }
    }
    foreach ($dir in 'Resources', 'Resources/fonts') {
        if ([IO.File]::GetAttributes((Join-Path $Payload.Root $dir)) -band [IO.FileAttributes]::ReparsePoint) {
            throw "Font directory is a reparse point: $dir"
        }
    }
    $files = foreach ($relative in $paths) {
        if ($relative -cnotmatch '\AResources/fonts/[a-zA-Z0-9_.-]+\z' -or !$names.Add($relative)) {
            throw "Unexpected or duplicate font resource: $relative"
        }
        $file = Get-Item -LiteralPath (Join-Path $Payload.Root $relative) -ErrorAction Stop
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint -or $file.Length -lt 1) {
            throw "Empty or redirected font resource: $relative"
        }
        [ordered]@{
            path = $relative
            sizeBytes = $file.Length
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash.ToLowerInvariant()
        }
    }
    [ordered]@{ schema = 1; version = $Version; channel = $Channel; files = @($files) }
}

function Write-LauncherFontInventory {
    param([Parameter(Mandatory)]$Inventory, [Parameter(Mandatory)][string]$Path)
    $json = ConvertTo-Json -InputObject $Inventory -Depth 4 -Compress
    [IO.File]::WriteAllText($Path, $json, [Text.UTF8Encoding]::new($false))
}

function Read-LauncherFontBaseline {
    param([Parameter(Mandatory)][string]$Path)
    $file = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint -or $file.Length -lt 1 -or $file.Length -gt 65536) {
        throw 'Invalid archived font inventory file.'
    }
    $json = [IO.File]::ReadAllText($file.FullName, [Text.UTF8Encoding]::new($false, $true))
    $inventory = ConvertFrom-Json -InputObject $json -ErrorAction Stop
    if (($inventory.PSObject.Properties.Name -join ',') -cne 'schema,version,channel,files' -or
        ($inventory.schema -isnot [long] -and $inventory.schema -isnot [int]) -or $inventory.schema -ne 1 -or
        $inventory.version -isnot [string] -or $inventory.version -cne ([version]$inventory.version).ToString(4) -or
        $inventory.channel -isnot [string] -or !$inventory.channel -or $inventory.files -isnot [array] -or
        (ConvertTo-Json -InputObject $inventory -Depth 4 -Compress) -cne $json) {
        throw 'Expected a canonical archived font inventory.'
    }
    $inventory
}

# Inputs are trusted release inventories, never paths supplied by a remote feed.
# Return either all six descriptors or none. No partial reuse is permitted.
function Get-LauncherUnchangedFonts {
    param([Parameter(Mandatory)]$Current, [Parameter(Mandatory)]$Baseline)
    if ($Current.schema -ne 1 -or $Baseline.schema -ne 1 -or $Current.channel -cne $Baseline.channel -or
        [version]$Current.version -le [version]$Baseline.version -or
        $Current.files.Count -ne $script:LauncherFontNames.Count -or
        (ConvertTo-Json -InputObject $Current.files -Compress -Depth 3) -cne
        (ConvertTo-Json -InputObject $Baseline.files -Compress -Depth 3)) { return }
    foreach ($name in $script:LauncherFontNames) {
        if ("Resources/fonts/$name" -cnotin $Current.files.path) { return }
    }
    foreach ($font in $Current.files) {
        if ($font.sizeBytes -lt 1 -or $font.sha256 -cnotmatch '\A[0-9a-f]{64}\z') { return }
    }
    $Current.files | Where-Object { $_.path.EndsWith('.ttf', [StringComparison]::Ordinal) }
}

function Assert-LauncherZipFonts {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Inventory, [switch]$WithoutFonts)
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $expected = @($Inventory.files | Where-Object { !$WithoutFonts -or $_.path -cnotlike '*.ttf' })
        $actual = @($archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -like 'Resources/fonts/*' })
        if ($actual.Count -ne $expected.Count) { throw 'Unexpected font entry count in application ZIP.' }
        foreach ($item in $expected) {
            $entry = $archive.GetEntry($item.path)
            if ($null -eq $entry -or $entry.Length -ne $item.sizeBytes) { throw "Missing or invalid ZIP entry: $($item.path)" }
            $stream = $entry.Open()
            try { $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant() }
            finally { $stream.Dispose() }
            if ($digest -cne $item.sha256) { throw "Mismatched font resource in ZIP: $($item.path)" }
        }
    }
    finally { $archive.Dispose() }
}

function Write-LauncherOfflineFontTestZip {
    param([Parameter(Mandatory)]$Payload, [Parameter(Mandatory)]$Current, [Parameter(Mandatory)]$Baseline)
    $requiredFonts = @(Get-LauncherUnchangedFonts -Current $Current -Baseline $Baseline)
    if ($requiredFonts.Count -ne 6) { return }
    if (!$env:GTAVI_TMP -or ![IO.Path]::IsPathFullyQualified($env:GTAVI_TMP)) {
        throw 'Offline font rehearsal requires a managed temporary directory.'
    }
    $directory = Join-Path $env:GTAVI_TMP ([IO.Path]::GetRandomFileName())
    New-Item -ItemType Directory -Path $directory -ErrorAction Stop | Out-Null
    $destination = Join-Path $directory "offline-font-test-$($Current.version).zip"
    $kept = @($Payload.App | Where-Object { $_.Replace('\', '/') -cnotin $requiredFonts.path })
    if ($kept.Count -ne $Payload.App.Count - 6) { throw 'Font omission must remove exactly six TTFs.' }
    $result = Write-LauncherAppOnlyZip -Payload @{ Root = $Payload.Root; App = $kept } -Destination $destination
    Assert-LauncherZipFonts -Path $destination -Inventory $Current -WithoutFonts
    $result
}

# 运行时指纹：必须与 Updates\UpdateRuntimeIdentity.cs 的实现一致。
function ConvertTo-LauncherRuntimeVersion {
    param([string]$FileVersion)
    if ([string]::IsNullOrWhiteSpace($FileVersion)) { return '' }
    $head = $FileVersion.Split(' ')[0].Replace(',', '.')
    if ($head -notmatch '^[0-9.]+$') { return '' }
    return $head
}

# The signed 2.0.0–2.0.0.2 manifests identify this WinUI payload as 3.1.8.2503.
# Windows reads 3.1.8.2607 from en-US even for the identical DLL. Check all 87
# files against the original distribution before using its manifest value.
function Get-LauncherWinUiVersion {
    param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$Reported)

    $rootPath = (Resolve-Path -LiteralPath $Root).Path
    $files = @(
        Get-Item -LiteralPath (Join-Path $rootPath 'Microsoft.ui.xaml.dll')
        Get-ChildItem -LiteralPath $rootPath -File -Depth 1 -Filter 'Microsoft.ui.xaml.dll.mui'
    )
    [string[]]$records = foreach ($file in $files) {
        if (($file.Attributes -bor $file.Directory.Attributes) -band [IO.FileAttributes]::ReparsePoint) {
            throw "WinUI 文件或目录是重解析点：$($file.Name)"
        }
        $relative = [IO.Path]::GetRelativePath($rootPath, $file.FullName).Replace('\', '/').ToLowerInvariant()
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName -ErrorAction Stop).Hash
        "$relative $hash"
    }
    [Array]::Sort($records, [StringComparer]::Ordinal)
    $bytes = [Text.Encoding]::UTF8.GetBytes(($records -join [char]10))
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    if ($records.Count -ne 87 -or $digest -cne 'D47D41648A1F61DF476F692390FFAA94AF40CC494D6BF2623E99F655F6E102D4' -or
        $Reported -cnotin '3.1.8.2503', '3.1.8.2607') {
        throw "WinUI 与现有热更新基线不符。请复核完整安装包迁移方案。文件数 $($records.Count)，版本 $Reported，SHA-256 $digest"
    }
    return '3.1.8.2503'
}

function Get-LauncherRuntimeIdentity {
    param([Parameter(Mandatory = $true)][string]$Root)

    $parts = [Collections.Generic.List[string]]::new()
    foreach ($component in @(
            @{ Label = 'net'; File = 'coreclr.dll' }
            @{ Label = 'winui'; File = 'Microsoft.ui.xaml.dll' }
            @{ Label = 'sdk'; File = 'Microsoft.Windows.SDK.NET.dll' })) {
        $path = Join-Path $Root $component.File
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "算运行时指纹缺文件：$path（自包含发布里必须有它）。"
        }
        $version = ConvertTo-LauncherRuntimeVersion ([Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion)
        if (-not $version) { throw "运行时指纹取不到版本号：$path" }
        if ($component.Label -eq 'winui') { $version = Get-LauncherWinUiVersion -Root $Root -Reported $version }
        $parts.Add("$($component.Label)=$version")
    }
    return ($parts -join ';')
}

# 只把 app 那份打进 zip；zip 根目录必须是 LauncherVI.exe。
function Write-LauncherAppOnlyZip {
    param(
        [Parameter(Mandatory = $true)]$Payload,
        [Parameter(Mandatory = $true)][string]$Destination,
        [string]$CanonicalizeWithDotnet
    )

    if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Force }
    $stream = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($relative in ($Payload.App | Sort-Object)) {
                $source = Join-Path $Payload.Root $relative
                $entry = $archive.CreateEntry(($relative.Replace('\', '/')), [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = (Get-Item -LiteralPath $source).LastWriteTime
                $input = [IO.File]::OpenRead($source)
                try {
                    $output = $entry.Open()
                    try { $input.CopyTo($output) } finally { $output.Dispose() }
                }
                finally { $input.Dispose() }
            }
        }
        finally { $archive.Dispose() }
    }
    finally { $stream.Dispose() }

    # Produce exactly the bytes the .NET 8 client will reconstruct, regardless
    # of the PowerShell host's compression library, locale or file timestamps.
    if ($CanonicalizeWithDotnet) {
        $canonical = "$Destination.$([guid]::NewGuid().ToString('N')).tmp"
        try {
            & $CanonicalizeWithDotnet run --project "$PSScriptRoot/DeltaBuilder/DeltaBuilder.csproj" -c Release -- canonicalize $Destination $canonical | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "完整应用包规范化失败，退出码 $LASTEXITCODE" }
            [IO.File]::Move($canonical, $Destination, $true)
        }
        finally { [IO.File]::Delete($canonical) }
    }

    $total = (($Payload.App | ForEach-Object { (Get-Item -LiteralPath (Join-Path $Payload.Root $_)).Length } |
            Measure-Object -Sum).Sum)
    [pscustomobject]@{ Path = $Destination; Count = $Payload.App.Count; Bytes = $total }
}

# Confirm the bytes as well as the names, so a truncated or stale file cannot
# pass the same check as the self-contained publication it came from.
function Assert-LauncherZipEntryContent {
    param(
        [Parameter(Mandatory)][IO.Compression.ZipArchiveEntry]$Entry,
        [Parameter(Mandatory)][string]$Source
    )
    $file = Get-Item -LiteralPath $Source -ErrorAction Stop
    if ($Entry.Length -ne $file.Length) { throw "更新包文件长度与发布产物不一致：$($Entry.FullName)" }
    $stream = $Entry.Open()
    try { $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256 -ErrorAction Stop).Hash }
    finally { $stream.Dispose() }
    if ($digest -cne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash) {
        throw "更新包文件内容与发布产物不一致：$($Entry.FullName)"
    }
}

# Shared by CI and the full app-only update. The optional font patch has a
# different inventory and continues to use Assert-LauncherZipFonts -WithoutFonts.
function Assert-LauncherAppOnlyZip {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)]$Payload,
        [Parameter(Mandatory)]$FontInventory,
        [AllowEmptyCollection()][string[]]$UiSounds = @()
    )

    $forbiddenInZip = @(
        'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'Microsoft.WindowsAppRuntime.dll',
        'Microsoft.ui.xaml.dll', 'Microsoft.Windows.SDK.NET.dll', 'onnxruntime.dll', 'DirectML.dll'
    )
    $requiredInZip = @(
        'LICENSE.md', 'Resources/Horizon/Avenue.png', 'Resources/fonts/Audiowide-Regular.ttf',
        $script:LauncherWhaleSprite,
        'licenses/fluentui-system-icons.txt', 'licenses/webwallgl.txt',
        'LauncherVI.exe', 'LauncherVI.dll', 'LauncherVI.deps.json', 'LauncherVI.runtimeconfig.json',
        'LauncherVI.pri', 'src/App/App.xbf', 'App.xbf', 'Markdig.dll',
        'LauncherVI.InfoHost.exe', 'LauncherVI.InfoHost.dll', 'LauncherVI.InfoHost.pri',
        'LauncherVI.UpdateHelper.exe', 'LauncherVI.UpdateHelper.dll', 'LauncherVI.UpdateHelper.files',
        'widgets/com.launcher.danmaku/assets/whale/whale_001.png',
        'assets/themeplayer/index.html', 'assets/wallpaper-scene/index.html', 'assets/wallpaper-scene/scene.js', 'assets/wallpaper-scene/video.html', 'Microsoft.Web.WebView2.Core.dll'
    )

    # App names must exactly match the writer's forward-slash paths. Windows
    # also treats case-only or slash-only variants as the same extraction target.
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($relative in $Payload.App) {
        if (!$expected.Add($relative.Replace('\', '/'))) { throw "发布产物包含重复路径：$relative" }
    }
    $runtime = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $Payload.Runtime) { [void]$runtime.Add($relative.Replace('\', '/')) }
    # A future build may reintroduce a retired asset. In that case remove its
    # retirement rule before issuing an update that would clean up a live file.
    $retired = Get-Content -LiteralPath "$PSScriptRoot/../Updates/ObsoleteFiles.json" -Raw | ConvertFrom-Json
    foreach ($rule in $retired) {
        if ($rule.path -in $expected -or $runtime.Contains($rule.path)) {
            throw "发布文件与旧文件清理规则冲突，请先移除对应规则：$($rule.path)"
        }
    }

    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($item in $archive.Entries) {
            $entry = $item.FullName.Replace('\', '/')
            if (!$seen.Add($entry)) { throw "更新包包含重复路径：$entry" }
            if ($entry -like '*.pdb') { throw "完整包不得包含调试符号：$entry" }
            # The launcher embeds the settings and native UI. Only artwork remains on disk.
            if ($entry.StartsWith('plugins/com.launcher.danmaku/', [StringComparison]::OrdinalIgnoreCase) -or
                ($entry -like 'widgets/com.launcher.danmaku/*' -and $entry -notlike 'widgets/com.launcher.danmaku/assets/whale/*')) {
                throw 'Installer payload still contains the obsolete danmaku plugin.'
            }
            if ($entry.StartsWith('assets/sounds/', [StringComparison]::OrdinalIgnoreCase) -and
                $UiSounds -cnotcontains $entry) {
                throw "更新包包含未指定的界面音效：$entry"
            }
            if ($runtime.Contains($entry) -or $forbiddenInZip -contains [IO.Path]::GetFileName($entry)) {
                throw ("更新包里带了运行时文件 {0}：自更新包只放启动器自有文件，运行时用安装目录里那份。" -f $entry +
                    '检查 tools\LauncherPayload.ps1 的分类表。')
            }
            if (!$expected.Remove($item.FullName)) { throw "更新包包含发布清单以外的文件：$entry" }
            Assert-LauncherZipEntryContent -Entry $item -Source (Join-Path $Payload.Root $entry)
        }
    }
    finally { $archive.Dispose() }

    foreach ($requiredEntry in ($requiredInZip + $script:LauncherModuleFiles + $UiSounds)) {
        if (!$seen.Contains($requiredEntry)) { throw "更新包缺少 $requiredEntry（更新完会缺文件）：$Path" }
    }
    if ($expected.Count) { throw "更新包缺少发布清单中的文件：$($expected -join ', ')" }
    Assert-LauncherZipFonts -Path $Path -Inventory $FontInventory
}
