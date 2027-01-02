# Run only via the managed workspace runner. Never instrument the shipping executable.
param(
    [switch]$IssueOnly, [switch]$EvidenceOnly, [switch]$PluginsOnly, [switch]$ModPackMenuOnly,
    [switch]$CloudSavesOnly, [switch]$RankingOnly, [switch]$UpdatesOnly,
    [switch]$ExtraGalleryOnly, [switch]$SessionsOnly, [switch]$TitleTasksOnly,
    [switch]$SavePickerOnly, [switch]$VersionBadgesOnly, [switch]$PortProfilesOnly,
    [switch]$SkinLayoutOnly, [switch]$MultiplayerMediaOnly, [switch]$ThemeCatalogOnly
)
$ErrorActionPreference = 'Stop'
$paneCount = @($PSBoundParameters.GetEnumerator() | Where-Object {
    $_.Key -like '*Only' -and $_.Key -notin 'IssueOnly','EvidenceOnly' -and $_.Value.IsPresent
}).Count
if ($paneCount -gt 1 -or ($paneCount -and ($IssueOnly -or $EvidenceOnly))) {
    throw 'Choose only one native check or the AI probe.'
}
$root = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
if (!$env:GTAVI_TMP -or !$env:GTAVI_ROOT) { throw 'Use the workspace runner.' }
$tmp = (Resolve-Path -LiteralPath $env:GTAVI_TMP).Path
if (![IO.Path]::IsPathFullyQualified($tmp) -or $tmp.StartsWith("C:", [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.Path]::GetRelativePath($env:GTAVI_ROOT, $tmp).StartsWith('.tmp\')) { throw 'Expected an isolated workspace temp directory.' }
$test = Join-Path $tmp 'native'
$data = Join-Path $tmp 'fixture'
New-Item -ItemType Directory -Path $test,$data | Out-Null
$env:LAUNCHER_VI_DATA = $data
$env:LAUNCHER_APPEARANCE_DIR = $data
$env:LAUNCHER_CONNECTION_DIR = $data
if ($ThemeCatalogOnly) {
    $env:LAUNCHER_THEME_DIR = Join-Path $data 'Themes'
    $env:LAUNCHER_THEME_CATALOG_URL = 'https://catalog.invalid/theme-packs/themes.json'
}
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $tmp 'webview'
# Work from tracked app sources and compiled resources. No user data, plugins,
# publishing hooks, single instance, tray, protocol registration or updater.
$files = git -C $root -c core.quotePath=false ls-files -- src Resources/compiled Resources/mod-config-profiles.json Resources/legacy-workshop-files.tsv Resources/prologue.save Resources/LauncherWordmark.svg LauncherVI.PluginApi 'plugins/com.launcher.danmaku/src/*.cs' plugins/com.launcher.danmaku/plugin.json Updates LauncherVI.csproj bootstrap/Runtime.props app.manifest assets/launcher-vi.ico 'tools/*.targets'
if ($LASTEXITCODE) { throw 'Cannot read source manifest' }
# Index entries also include tracked files removed from the current working tree.
$deleted = @(git -C $root -c core.quotePath=false ls-files --deleted -- src)
if ($LASTEXITCODE) { throw 'Cannot read deleted source files' }
foreach ($name in $files) {
    if ($name -match '^(Updates/(test|UpdateHelper)/|src/App/(Program|App.xaml).cs$)') { continue }
    if ($name -cin $deleted) { continue }
    $src = Join-Path $root $name
    $dest = Join-Path $test $name
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
    [IO.File]::Copy($src, $dest)
}
$csproj = Join-Path $test 'LauncherVI.csproj'
[xml]$xml = Get-Content -LiteralPath $csproj -Raw
foreach ($item in $xml.SelectNodes('//Target|//ProjectReference[@ReferenceOutputAssembly="false"]|//Content|//None')) {
    [void]$item.ParentNode.RemoveChild($item)
}
$xml.Save($csproj)
Copy-Item -LiteralPath "$PSScriptRoot/NativeChecks.cs" -Destination "$test/src/App/App.xaml.cs"
Copy-Item -LiteralPath "$PSScriptRoot/PluginModeChecks.cs" -Destination "$test/src/App/PluginModeChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/ModPackMenuChecks.cs" -Destination "$test/src/App/ModPackMenuChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/ExtraChecks.cs" -Destination "$test/src/App/ExtraChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/CloudSaveChecks.cs" -Destination "$test/src/App/CloudSaveChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/CnfSaveChecks.cs" -Destination "$test/src/App/CnfSaveChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/ExtraGalleryChecks.cs" -Destination "$test/src/App/ExtraGalleryChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/TitleTaskChecks.cs" -Destination "$test/src/App/TitleTaskChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/SavePickerChecks.cs" -Destination "$test/src/App/SavePickerChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/VersionBadgeChecks.cs" -Destination "$test/src/App/VersionBadgeChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/PortProfileChecks.cs" -Destination "$test/src/App/PortProfileChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/RankingChecks.cs" -Destination "$test/src/App/RankingChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/UpdateChecks.cs" -Destination "$test/src/App/UpdateChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/SkinLayoutChecks.cs" -Destination "$test/src/App/SkinLayoutChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/MultiplayerMediaChecks.cs" -Destination "$test/src/App/MultiplayerMediaChecks.cs"
Copy-Item -LiteralPath "$PSScriptRoot/ThemeCatalogChecks.cs" -Destination "$test/src/App/ThemeCatalogChecks.cs"
Set-Location -LiteralPath $test
dotnet build LauncherVI.csproj -c Debug -p:Platform=x64 -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers --verbosity quiet
if ($LASTEXITCODE) { throw 'Isolated WinUI build failed.' }
$exe = (Resolve-Path -LiteralPath 'bin/x64/Debug/net8.0-windows10.0.22621.0/LauncherVI.exe').Path
if (!$exe.StartsWith($test + '\')) { throw 'Expected isolated test host.' }
# Use the installed .NET runtime. On a low-integrity drive the generated
# apphost cannot reach the normal save approval flow.
$runtime = if ($env:DOTNET_ROOT_X64) {
    Resolve-Path -LiteralPath (Join-Path $env:DOTNET_ROOT_X64 'dotnet.exe') -ErrorAction Stop
} else { Join-Path $env:ProgramFiles 'dotnet/dotnet.exe' }
$assembly = [IO.Path]::ChangeExtension($exe, '.dll')
$env:LAUNCHER_VI_TEST_PLUGINS_ONLY = if ($PluginsOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_MOD_PACK_MENU_ONLY = if ($ModPackMenuOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_CLOUD_SAVES_ONLY = if ($CloudSavesOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_EXTRA_GALLERY_ONLY = if ($ExtraGalleryOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_SESSIONS_ONLY = if ($SessionsOnly) { "1" } else { $null }
$env:LAUNCHER_VI_TEST_TITLE_TASKS_ONLY = if ($TitleTasksOnly) { "1" } else { $null }
$env:LAUNCHER_VI_TEST_SAVE_PICKER_ONLY = if ($SavePickerOnly) { "1" } else { $null }
$env:LAUNCHER_VI_TEST_VERSION_BADGES_ONLY = if ($VersionBadgesOnly) { "1" } else { $null }
$env:LAUNCHER_VI_TEST_PORT_PROFILES_ONLY = if ($PortProfilesOnly) { "1" } else { $null }
$env:LAUNCHER_VI_TEST_RANKING_ONLY = if ($RankingOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_UPDATES_ONLY = if ($UpdatesOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_SKIN_LAYOUT_ONLY = if ($SkinLayoutOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_MULTIPLAYER_MEDIA_ONLY = if ($MultiplayerMediaOnly) { '1' } else { $null }
$env:LAUNCHER_VI_TEST_THEME_CATALOG_ONLY = if ($ThemeCatalogOnly) { '1' } else { $null }
if ($paneCount) {
    $env:LAUNCHER_VI_DECLARATIVE_ONLY = $null
    $env:LAUNCHER_VI_PROBE = '1'
} elseif ($IssueOnly -or $EvidenceOnly) {
    $env:LAUNCHER_VI_TEST_ISSUE_ONLY = '1'
    if ($EvidenceOnly) { $env:LAUNCHER_VI_TEST_EVIDENCE_ONLY = '1' }
} else {
    & $runtime exec $assembly --save-tools
    if ($LASTEXITCODE) {
        Get-Content -LiteralPath (Join-Path $tmp 'native-result.txt') -ErrorAction SilentlyContinue
        throw 'Isolated save tool test failed.'
    }
}
# XAML resolves resources relative to the apphost, not dotnet.exe.
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = $test
$start.UseShellExecute = $false
$start.WindowStyle = 'Hidden'
$child = [Diagnostics.Process]::Start($start)
try {
    if (!$child.WaitForExit(55000)) {
        $child.Kill($true)
        $child.WaitForExit()
        throw 'Isolated UI test timed out.'
    }
} finally {
    $report = Join-Path $tmp 'native-result.txt'
    if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
}
if ($child.ExitCode -or !(Test-Path -LiteralPath $report) -or (Get-Content -LiteralPath $report -Tail 1) -ne 'PASS native UI') {
    throw "Isolated UI test failed ($($child.ExitCode))."
}
if ($PortProfilesOnly -and !(Select-String -LiteralPath $report -Pattern '^PASS WingVIn and Darner profiles$' -Quiet)) {
    throw 'Missing port profile checks.'
}
if ($MultiplayerMediaOnly -and !(Select-String -LiteralPath $report -Pattern '^PASS multiplayer media$' -Quiet)) {
    throw 'Missing multiplayer media checks.'
}
if ($ThemeCatalogOnly) {
    $lines = Get-Content -LiteralPath $report
    foreach ($language in 'zh-CN','zh-Hant','en','ja') {
        if ($lines -notcontains "PASS theme catalog $language") { throw "Missing theme catalog checks for $language." }
    }
    if ($lines -notcontains 'PASS theme catalog') { throw 'Missing isolated theme catalog checks.' }
}
if ($PluginsOnly) {
    $lines = Get-Content -LiteralPath $report
    foreach ($language in 'zh-CN','zh-Hant','en','ja') {
        if (!($lines -match "^$language plugin checks ([1-9][0-9]*)/\1$")) { throw "Missing plugin checks for $language" }
    }
}
