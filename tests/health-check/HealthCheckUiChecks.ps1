# Use an isolated temporary directory. This script also works from a clean checkout.
$ErrorActionPreference = 'Stop'
$dotnet = if ($env:LAUNCHER_DOTNET) { $env:LAUNCHER_DOTNET } else { (Get-Command dotnet).Source }
if ((& $dotnet --version) -ne '8.0.425') { throw 'Use SDK 8.0.425.' }

$repoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$xamlPath = Join-Path $repoRoot 'src/Settings/RepositoryManagePane.xaml'
$codeBehindPath = Join-Path $repoRoot 'src/Settings/RepositoryManagePane.xaml.cs'
$healthUiPath = Join-Path $repoRoot 'src/Settings/RepositoryManagePane.HealthCheck.cs'
$healthModelPath = Join-Path $repoRoot 'src/Settings/RepositoryManagePane.HealthCheckModel.cs'
$stringsPath = Join-Path $repoRoot 'launcher-strings.json'

$xamlRaw = Get-Content -LiteralPath $xamlPath -Raw
$codeBehind = Get-Content -LiteralPath $codeBehindPath -Raw
$healthUi = Get-Content -LiteralPath $healthUiPath -Raw
$healthModel = Get-Content -LiteralPath $healthModelPath -Raw

# 1. Valid XAML + unique AutomationIds + FocusStops coverage
[xml]$xaml = $xamlRaw
$xNs = 'http://schemas.microsoft.com/winfx/2006/xaml'
$autoNs = 'http://schemas.microsoft.com/winfx/2006/xaml/presentation'
$focusStart = $codeBehind.IndexOf('internal Control[] FocusStops()')
$focusEnd = $codeBehind.IndexOf('internal bool WantsKey', $focusStart)
if ($focusStart -lt 0 -or $focusEnd -le $focusStart) { throw 'Could not locate FocusStops()' }
$focusBlock = $codeBehind.Substring($focusStart, $focusEnd - $focusStart)

$detailFocusStart = $codeBehind.IndexOf('private Control[] DetailFocusStops()')
$detailFocusEnd = $codeBehind.IndexOf('private bool FocusFirstDetailControl()', $detailFocusStart)
if ($detailFocusStart -lt 0 -or $detailFocusEnd -le $detailFocusStart) { throw 'Could not locate DetailFocusStops()' }
$detailFocusBlock = $codeBehind.Substring($detailFocusStart, $detailFocusEnd - $detailFocusStart)

$xamlNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$automationIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($node in $xaml.SelectNodes('//*')) {
    $name = $node.GetAttribute('Name', $xNs)
    if ($name) { [void]$xamlNames.Add($name) }
    foreach ($attr in $node.Attributes) {
        if ($attr.LocalName -eq 'AutomationProperties.AutomationId' -or $attr.Name -eq 'AutomationProperties.AutomationId') {
            if (!$automationIds.Add($attr.Value)) {
                throw "Duplicate AutomationId: $($attr.Value)"
            }
        }
    }
    if ($node.LocalName -in 'Button','ToggleSwitch','RadioButton','TextBox','ComboBox','LauncherComboBox','PasswordBox','CheckBox','ListView') {
        if (!$name) { throw "Unnamed interactive control: $($node.LocalName)" }
        if ($focusBlock -notmatch "\b$name\b" -and
            ($focusBlock -notmatch 'DetailFocusStops\(\)' -or $detailFocusBlock -notmatch "\b$name\b")) {
            throw "FocusStops() missing control: $name"
        }
    }
}
foreach ($requiredDetailStop in @('OpenFolderButton','UninstallButton','HealthCheckRunButton','HealthCheckCancelButton')) {
    if ($detailFocusBlock -notmatch "\b$requiredDetailStop\b") {
        throw "DetailFocusStops() missing control: $requiredDetailStop"
    }
}
$removal = Get-Content -LiteralPath (Join-Path $repoRoot 'src/Settings/RepositoryManagePane.Remove.cs') -Raw
if ($removal -notmatch 'SetAutomationId\(deleteShadersCheckBox, "RepositoryManageDeleteShaders"\)' -or
    $removal -notmatch 'allowShaderDeletion && deleteShadersCheckBox\?\.IsChecked == true') {
    throw 'Shader deletion requires an explicit choice inside the uninstall dialog'
}
Write-Output 'PASS 1: XAML valid, unique AutomationIds, FocusStops & DetailFocusStops cover all controls'

# 2. All HealthCheck x:Name controls & theme brush resources exist
$requiredNames = @(
    'HealthCheckCard','HealthCheckHeaderGrid','HealthCheckHeaderCol1','HealthCheckHeading','HealthCheckSubtitle',
    'HealthCheckHeaderActions','HealthCheckRunButton','HealthCheckRunButtonText','HealthCheckCancelButton',
    'HealthCheckCancelButtonText','HealthCheckProgressPanel','HealthCheckProgressText','HealthCheckProgressBar',
    'HealthCheckSummaryBanner','HealthCheckSummaryIcon','HealthCheckSummaryText','HealthCheckSummaryMetaText',
    'HealthCheckGuidanceText','HealthCheckResultsHost','HealthResultsMotion',
    'EmptyActionsPanel','EmptyHealthCheckButton','EmptyHealthCheckButtonText','EmptyHealthCheckCancelButton',
    'EmptyHealthCheckCancelButtonText','EmptyHealthCard','EmptyHealthHeading','EmptyHealthSubtitle',
    'EmptyHealthProgressPanel','EmptyHealthProgressText','EmptyHealthProgressBar',
    'EmptyHealthSummaryBanner','EmptyHealthSummaryIcon','EmptyHealthSummaryText','EmptyHealthSummaryMetaText',
    'EmptyHealthGuidanceText','EmptyHealthResultsHost','EmptyHealthResultsMotion'
)
foreach ($n in $requiredNames) {
    if (!$xamlNames.Contains($n)) { throw "Missing x:Name in XAML: $n" }
}
foreach ($brushKey in @(
    'RepoHealthPassBrush','RepoHealthPassBgBrush','RepoHealthWarnBrush','RepoHealthWarnBgBrush',
    'RepoHealthErrorBrush','RepoHealthErrorBgBrush','RepoHealthUnknownBrush','RepoHealthUnknownBgBrush'
)) {
    if ($xamlRaw -notmatch "x:Key=""$brushKey""") { throw "Missing XAML brush resource: $brushKey" }
    if ($healthUi -notmatch "SetResourceColor\(""$brushKey""") { throw "ApplyHealthPalette missing brush update: $brushKey" }
}
if ($xamlRaw -match 'FontFamily="Segoe MDL2 Assets"') { throw 'Hardcoded Segoe MDL2 Assets without Fluent fallback' }
if ($healthUi -notmatch 'LauncherCornerStyle\.Sweep\(resultsHost, _rounded\)') { throw 'Missing corner style sweep for dynamic health cards' }
if ($xamlRaw -notmatch 'x:Name="HealthCheckSummaryText"[\s\S]*?AutomationProperties\.LiveSetting="Polite"') { throw 'Missing LiveSetting=Polite on HealthCheckSummaryText' }
if ($xamlRaw -notmatch 'x:Name="HealthCheckProgressText"[\s\S]*?AutomationProperties\.LiveSetting="Polite"') { throw 'Missing LiveSetting=Polite on HealthCheckProgressText' }
Write-Output 'PASS 2: HealthCheck names, adaptive brushes, icons, corners, and live-region semantics verified'

# 3. Lifecycle hooks, preserved quick-check, and read-only (no repair) boundary
if ($codeBehind -notmatch 'Unloaded\s*\+=' -or $codeBehind -notmatch 'DeactivateHealthCheck\(\)') {
    throw 'Missing Unloaded -> DeactivateHealthCheck hook'
}
if ($codeBehind -notmatch 'RegisterPropertyChangedCallback\(VisibilityProperty') {
    throw 'Missing VisibilityProperty -> DeactivateHealthCheck hook'
}
foreach ($preserved in @('RefreshLaunchCheckAsync','RepositoryLaunchCheck\.FindVersion','RepositoryVersionCheck_')) {
    if ($codeBehind -notmatch $preserved) { throw "Original per-version quick check broken/missing: $preserved" }
}
foreach ($forbidden in @('LauncherSettingsStore\.Save','LauncherDownloaderExtras','LauncherShaderCleanup','LauncherNvidiaProfile','LauncherRepositoryRemoval','File\.Delete','Directory\.Delete')) {
    if ($healthUi -match $forbidden -or $healthModel -match $forbidden) {
        throw "Read-only violation: forbidden repair/write reference '$forbidden' found in HealthCheck partial"
    }
}
if ($healthUi -notmatch 'LauncherHealthCheck\.RunAsync') {
    throw 'HealthCheck UI does not reference fixed LauncherHealthCheck.RunAsync contract'
}
Write-Output 'PASS 3: Lifecycle guards, per-version quick check preservation, and read-only boundary verified'

# 4. Production strings for UI and engine results, including placeholder parity.
$stringsJson = Get-Content -LiteralPath $stringsPath -Raw | ConvertFrom-Json -AsHashtable
$stringKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($k in $stringsJson['zh-CN'].Keys) {
    if ($k -notlike 'health*') { continue }
    $vals = foreach ($locale in 'zh-CN','zh-Hant','en','ja') { $stringsJson[$locale][$k] }
    if ($vals.Count -ne 4) { throw "Key '$k' must have exactly 4 locale entries [zh-CN, zh-Hant, en, ja]" }
    $basePlaceholders = ([regex]::Matches([string]$vals[0], '\{\d+\}') | ForEach-Object { $_.Value } | Sort-Object -Unique) -join ','
    for ($i = 0; $i -lt 4; $i++) {
        if ([string]::IsNullOrWhiteSpace([string]$vals[$i])) { throw "Key '$k' locale[$i] is empty" }
        $curPlaceholders = ([regex]::Matches([string]$vals[$i], '\{\d+\}') | ForEach-Object { $_.Value } | Sort-Object -Unique) -join ','
        if ($curPlaceholders -ne $basePlaceholders) {
            throw "Placeholder mismatch for '$k' locale[$i]: '$curPlaceholders' vs '$basePlaceholders'"
        }
    }
    [void]$stringKeys.Add($k)
}
$referencedKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($m in [regex]::Matches($healthUi, '_loc\("([^"]+)"\)')) { [void]$referencedKeys.Add($m.Groups[1].Value) }
foreach ($k in @(
    'healthCheckAdvicePass','healthCheckAdviceWarning','healthCheckAdviceError','healthCheckAdviceUnknown',
    'healthCheckEmptyResults','healthResultUnknown',
    'healthArea_environment','healthArea_game','healthArea_port','healthArea_contract',
    'healthArea_dependencies','healthArea_storage','healthArea_unknown',
    'healthLevel_Pass','healthLevel_Warning','healthLevel_Error','healthLevel_Unknown'
)) { [void]$referencedKeys.Add($k) }
$engine = Get-Content -LiteralPath (Join-Path $repoRoot 'src/Engine/LauncherHealthCheck.cs') -Raw
$codes = [regex]::Matches($engine, 'const string \w+ = "([a-z]+\.[a-z_]+)"')
if (!$codes.Count) { throw 'Health result codes missing' }
foreach ($code in $codes) { [void]$referencedKeys.Add('healthResult_' + $code.Groups[1].Value) }
foreach ($rk in $referencedKeys) {
    if (!$stringKeys.Contains($rk)) { throw "Referenced key missing from launcher-strings.json: $rk" }
}
Write-Output "PASS 4: launcher-strings.json verified ($($stringKeys.Count) keys x 4 locales, placeholders aligned)"

# 5. Compile and run real C# tests against production RepositoryManagePane.HealthCheckModel.cs in GTAVI_TMP
$tempRoot = if ($env:GTAVI_TMP) { $env:GTAVI_TMP } else { Join-Path $PSScriptRoot 'obj' }
$testDir = Join-Path $tempRoot 'health-ui-checks'
New-Item -ItemType Directory -Path $testDir -Force | Out-Null

@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $testDir 'HealthUiChecks.csproj') -Encoding UTF8

Copy-Item -LiteralPath $healthModelPath -Destination (Join-Path $testDir 'RepositoryManagePane.HealthCheckModel.cs')

# Contract shim matching the fixed Engine types (keeps test independent of main build)
@'
namespace LauncherVI.Engine;

internal enum LauncherHealthLevel
{
    Pass,
    Warning,
    Error,
    Unknown,
}

internal sealed record LauncherHealthItem(string Area, LauncherHealthLevel Level, string Code);
'@ | Set-Content -LiteralPath (Join-Path $testDir 'EngineContractShim.cs') -Encoding UTF8

@'
using LauncherVI;
using LauncherVI.Engine;

static void Expect(bool condition, string message)
{
    if (!condition) throw new Exception("ASSERTION FAILED: " + message);
}

var dict = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["healthResultUnknown"] = "FALLBACK_UNKNOWN_CODE",
    ["healthResult_environment.ready"] = "环境正常",
    ["healthResult_game.dir_missing"] = "未找到游戏目录，请检查设置。",
    ["healthResult_port.ready"] = "移植版本可用",
    ["healthResult_contract.snapshot_ready"] = "使用本地契约快照",
    ["healthResult_dependencies.required_missing"] = "缺少必需运行库，请先补装。",
    ["healthAdvice_dependencies.required_missing"] = "可在设置 -> Mod -> 扩展组件中补装。",
    ["healthResult_storage.disk_low"] = "剩余空间不足",
};
string Loc(string key) => dict.TryGetValue(key, out string? v) ? v : key;

// A. Canonical area ordering + worst-level rollup + unknown area + unknown code degradation
var shuffled = new LauncherHealthItem[]
{
    new("storage", LauncherHealthLevel.Warning, "storage.disk_low"),
    new("future_area", LauncherHealthLevel.Unknown, "future.unmapped_code"),
    new("dependencies", LauncherHealthLevel.Error, "dependencies.required_missing"),
    new("environment", LauncherHealthLevel.Pass, "environment.ready"),
    new("contract", LauncherHealthLevel.Warning, "contract.snapshot_ready"),
    new("game", LauncherHealthLevel.Error, "game.dir_missing"),
    new("port", LauncherHealthLevel.Pass, "port.ready"),
    new("environment", LauncherHealthLevel.Unknown, ""),
};
var summary = RepositoryHealthCheckModel.BuildSummary(shuffled, Loc);
Expect(summary.PassCount == 2 && summary.WarningCount == 2 && summary.ErrorCount == 2 && summary.UnknownCount == 2,
    "Level counts should be 2/2/2/2");
Expect(summary.OverallLevel == LauncherHealthLevel.Error && summary.AdviceLocKey == "healthCheckAdviceError",
    "Overall level should prioritize Error");
Expect(summary.Groups.Select(g => g.AreaKey).SequenceEqual(
    ["environment", "game", "port", "contract", "dependencies", "storage", "unknown"]),
    "Groups must follow canonical 6-area order with unknown last");
Expect(summary.Groups[0].WorstLevel == LauncherHealthLevel.Unknown,
    "Environment group with Pass + Unknown should roll up to Unknown");
Expect(summary.Groups[0].Items[1].Message == "FALLBACK_UNKNOWN_CODE" && summary.Groups[0].Items[1].IsUnknownCode,
    "Blank code must degrade to generic fallback");
var unknownAreaItem = summary.Groups[^1].Items[0];
Expect(unknownAreaItem.Message == "FALLBACK_UNKNOWN_CODE" && unknownAreaItem.IsUnknownCode && !unknownAreaItem.Message.Contains("healthResult_"),
    "Unknown machine code must degrade cleanly without leaking raw key");
var depItem = summary.Groups.First(g => g.AreaKey == "dependencies").Items[0];
Expect(depItem.Message == "缺少必需运行库，请先补装。" && depItem.Advice == "可在设置 -> Mod -> 扩展组件中补装。",
    "Known code resolves description and optional advice");
var gameItem = summary.Groups.First(g => g.AreaKey == "game").Items[0];
Expect(gameItem.Advice?.Contains("game_scarlett_master.exe", StringComparison.Ordinal) == true,
    "Missing game directory should offer the built-in recovery advice when the translation is absent");
Expect(unknownAreaItem.Advice is null, "Absent optional advice must remain null, never echoing key");

// B. All-Pass and Empty summaries
var passSummary = RepositoryHealthCheckModel.BuildSummary(
    [new("environment", LauncherHealthLevel.Pass, "environment.ready")], Loc);
Expect(passSummary.OverallLevel == LauncherHealthLevel.Pass && passSummary.AdviceLocKey == "healthCheckAdvicePass",
    "All-Pass summary mismatch");
var emptySummary = RepositoryHealthCheckModel.BuildSummary([], Loc);
Expect(emptySummary.OverallLevel == LauncherHealthLevel.Unknown && emptySummary.AdviceLocKey == "healthCheckEmptyResults",
    "Empty summary mismatch");

// C. HealthCheckRunTracker: repo switch, version switch, same-scope refresh, cancel, rerun, deactivate, empty env
var tracker = new HealthCheckRunTracker();
var scopeA1 = HealthCheckScope.ForRepository("skuza-oss/vodka", "0.7.5.1");
var scopeA2 = HealthCheckScope.ForRepository("skuza-oss/vodka", "0.7.3.1");
var scopeB1 = HealthCheckScope.ForRepository("org/other", "1.0.0");
var envScope = HealthCheckScope.ForEnvironment();

// C1: Normal run + same-scope SyncScope preserves completed results (palette/lang/disk scan refresh)
var (g1, t1) = tracker.BeginRun(scopeA1);
Expect(tracker.IsRunning && !t1.IsCancellationRequested, "Run 1 should be running");
Expect(!tracker.SyncScope(HealthCheckScope.ForRepository("SKUZA-OSS/VODKA", "0.7.5.1")),
    "Case-insensitive identical scope must NOT cancel or reset");
Expect(tracker.TryComplete(g1, scopeA1, t1, [new("port", LauncherHealthLevel.Pass, "port.ready")], DateTimeOffset.UtcNow),
    "Run 1 should complete cleanly");
Expect(tracker.State == HealthCheckRunState.Completed && tracker.Items.Count == 1, "Run 1 items stored");
Expect(!tracker.SyncScope(scopeA1) && tracker.State == HealthCheckRunState.Completed,
    "Same-scope refresh after completion must retain results");

// C2: Version switch on SAME repo cancels in-flight check and rejects late result
var (g2, t2) = tracker.BeginRun(scopeA1);
Expect(tracker.SyncScope(scopeA2), "Version switch must trigger scope invalidation");
Expect(t2.IsCancellationRequested && tracker.State == HealthCheckRunState.Idle,
    "Version switch must cancel token and reset to Idle");
Expect(!tracker.TryComplete(g2, scopeA1, t2, shuffled, DateTimeOffset.UtcNow),
    "Late result from old version must be rejected");
Expect(!tracker.TryComplete(g2, scopeA2, t2, shuffled, DateTimeOffset.UtcNow),
    "Stale generation must be rejected even if scope matches");

// C3: Repo switch cancels in-flight check and rejects late failure
var (g3, t3) = tracker.BeginRun(scopeA2);
Expect(tracker.SyncScope(scopeB1) && t3.IsCancellationRequested, "Repo switch must cancel old run");
Expect(!tracker.TryFail(g3, scopeA2, t3) && tracker.State == HealthCheckRunState.Idle,
    "Late failure after repo switch must be rejected");

// C4: User cancel sets Cancelled and rejects late completion; rerun works cleanly
var (g4, t4) = tracker.BeginRun(scopeB1);
Expect(tracker.CancelByUser() && t4.IsCancellationRequested && tracker.State == HealthCheckRunState.Cancelled,
    "CancelByUser must cancel token and enter Cancelled state");
Expect(!tracker.TryComplete(g4, scopeB1, t4, shuffled, DateTimeOffset.UtcNow),
    "Late result after user cancel must be rejected");
var (g5, t5) = tracker.BeginRun(scopeB1);
var (g6, t6) = tracker.BeginRun(scopeB1);
Expect(t5.IsCancellationRequested && !t6.IsCancellationRequested, "Re-check must cancel superseded run");
Expect(!tracker.TryComplete(g5, scopeB1, t5, shuffled, DateTimeOffset.UtcNow), "Superseded run must be rejected");
Expect(tracker.TryComplete(g6, scopeB1, t6, [new("game", LauncherHealthLevel.Pass, "game.dir_missing")], DateTimeOffset.UtcNow),
    "Latest rerun must succeed");

// C5: Pane close / visibility hidden (Deactivate) cancels in-flight run and rejects late result
var (g7, t7) = tracker.BeginRun(scopeB1);
tracker.Deactivate();
Expect(t7.IsCancellationRequested && tracker.State == HealthCheckRunState.Idle,
    "Deactivate must cancel active run and reset to Idle");
Expect(!tracker.TryComplete(g7, scopeB1, t7, shuffled, DateTimeOffset.UtcNow),
    "Late completion after pane close must be rejected");

// C6: Empty-repo environment scope -> transitions cleanly to repo scope
Expect(tracker.SyncScope(envScope), "Switch to environment scope");
var (g8, t8) = tracker.BeginRun(envScope);
Expect(tracker.Scope.IsEnvironmentOnly && tracker.TryComplete(g8, envScope, t8, [new("environment", LauncherHealthLevel.Pass, "environment.ready")], DateTimeOffset.UtcNow),
    "Environment-only run should complete cleanly");
Expect(tracker.SyncScope(scopeA1) && tracker.State == HealthCheckRunState.Idle && tracker.Items.Count == 0,
    "Installing/selecting a repo must clear previous environment-only results");

Console.WriteLine("PASS 5: Compiled C# HealthCheckModel & HealthCheckRunTracker assertions all green");
'@ | Set-Content -LiteralPath (Join-Path $testDir 'Program.cs') -Encoding UTF8

& $dotnet build (Join-Path $testDir 'HealthUiChecks.csproj') --disable-build-servers -p:UseSharedCompilation=false -v:q
if ($LASTEXITCODE -ne 0) { throw "HealthUiChecks build failed (exit $LASTEXITCODE)" }
& (Join-Path $testDir 'bin/Debug/net8.0/HealthUiChecks.exe')
if ($LASTEXITCODE -ne 0) { throw "HealthUiChecks execution failed (exit $LASTEXITCODE)" }
Write-Output 'HEALTH_UI_CHECKS=ALL_PASSED'
