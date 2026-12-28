#requires -Version 7.2
<#
.SYNOPSIS
Measure one pre-existing Launcher VI test copy in the current workspace task.
.DESCRIPTION
Call from the same PowerShell session that owns the isolated notifications
fixture. Its executable (a copy), data, appearance and WebView2 directories
must already exist below GTAVI_TMP. Use Simplified Chinese for the tested
search phrases. Supply the PID and UTC start ticks captured at creation.
The caller owns the entire process lifecycle. This script never changes window
placement, sends keys, clicks the desktop or closes an application.
.EXAMPLE
& ./tests/performance/Measure-Shell.ps1 -TestProcessId $fixture.Id -StartUtcTicks $fixture.StartTime.ToUniversalTime().Ticks -Cycles 5
.NOTES
Startup is an optional observation from the OS process creation time until
the notification control is exposed through UIA. Preload UIAutomationClient
and call with -Mode Startup before a window is visible. The notification
probe skips online work, intro and account startup. Do not compare with a
production cold start. Navigation timings include UIA and stop at target
availability, not the last animation frame. Two page transitions per cycle.
Use Hidden only after the caller has independently verified minimize-to-tray.
Memory and normalized CPU refer to the launcher process alone.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$TestProcessId,
    [Parameter(Mandatory)][long]$StartUtcTicks,
    [ValidateSet('Navigation','Startup','Hidden')][string]$Mode = 'Navigation',
    [ValidateRange(1,50)][int]$Cycles = 5,
    [ValidateRange(2,30)][int]$SampleSeconds = 4
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$env:GTAVI_ROOT -or !$env:GTAVI_TMP -or
    ![IO.Path]::IsPathFullyQualified($env:GTAVI_TMP) -or
    [IO.Path]::GetPathRoot($env:GTAVI_TMP) -eq 'C:\' -or
    $env:LAUNCHER_VI_PROBE -cne 'notifications' -or $env:LAUNCHER_VI_STATUS_PROBE) {
    throw 'Expected a notifications probe in the current workspace task.'
}
$task = Get-Item -LiteralPath $env:GTAVI_TMP -Force
$workRoot = [IO.Path]::GetFullPath((Join-Path $env:GTAVI_ROOT '.tmp'))
if (!$task.PSIsContainer -or $task.Parent.FullName -ne $workRoot -or $task.Name -notlike 'gtavi-*' -or
    ($task.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ($task.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Invalid task directory.'
}
function Assert-FixturePath([string]$Path) {
    if (![IO.Path]::IsPathFullyQualified($Path)) { throw 'Missing an absolute test path.' }
    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.FullName.StartsWith($task.FullName + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Fixture path is outside this workspace task.'
    }
    while ($item.FullName -ne $task.FullName) {
        if (!$item -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected link in test path.'
        }
        $item = if ($item -is [IO.DirectoryInfo]) { $item.Parent } else { $item.Directory }
    }
}
$proc = Get-Process -Id $TestProcessId -ErrorAction Stop
if ($proc.ProcessName -ne 'LauncherVI' -or $proc.StartTime.ToUniversalTime().Ticks -ne $StartUtcTicks -or
    $proc.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) {
    throw 'The supplied process does not match the fixture identity.'
}
Assert-FixturePath $proc.Path
foreach ($path in $env:LAUNCHER_VI_DATA, $env:LAUNCHER_APPEARANCE_DIR, $env:WEBVIEW2_USER_DATA_FOLDER) {
    Assert-FixturePath $path
}
function Assert-Running {
    $proc.Refresh()
    if ($proc.HasExited -or $proc.StartTime.ToUniversalTime().Ticks -ne $StartUtcTicks) {
        throw 'Test copy exited during measurement.'
    }
}
function Measure-Idle {
    Assert-Running
    $before = $proc.TotalProcessorTime
    $clock = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds $SampleSeconds
    Assert-Running
    $cpu = ($proc.TotalProcessorTime - $before).TotalSeconds / $clock.Elapsed.TotalSeconds
    [ordered]@{
        cpuPercent = [math]::Round(100 * $cpu / [Environment]::ProcessorCount, 3)
        workingSetMiB = [math]::Round($proc.WorkingSet64 / 1MB, 1)
        privateMiB = [math]::Round($proc.PrivateMemorySize64 / 1MB, 1)
        handles = $proc.HandleCount
    }
}
$results = [ordered]@{
    fixture = 'notifications'
    mode = $Mode
    logicalProcessors = [Environment]::ProcessorCount
    assemblyUtc = (Get-Item -LiteralPath (Join-Path (Split-Path $proc.Path) 'LauncherVI.dll')).LastWriteTimeUtc.ToString('O')
}
if ($Mode -eq 'Hidden') {
    # The app delays its tray memory trim for five seconds.
    Start-Sleep -Seconds 6
    Assert-Running
    if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { throw 'Test window is still visible.' }
    $results.sampleSeconds = $SampleSeconds
    $results.hidden = Measure-Idle
    if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { throw 'Window restored during sampling.' }
    $results | ConvertTo-Json -Depth 5
    return
}

if ($Mode -eq 'Startup' -and $proc.MainWindowHandle -ne [IntPtr]::Zero) {
    throw 'Already visible. Startup cannot be measured retrospectively.'
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$deadline = [Diagnostics.Stopwatch]::StartNew()
do {
    Assert-Running
    $hwnd = $proc.MainWindowHandle
    if ($deadline.Elapsed.TotalSeconds -gt 30) { throw 'No test window.' }
    if ($hwnd -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 10 }
} while ($hwnd -eq [IntPtr]::Zero)
$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
function Assert-ControlOwner($element) {
    Assert-Running
    if ($proc.MainWindowHandle -ne $hwnd -or $element.Current.ProcessId -ne $TestProcessId) {
        throw 'Window owner changed.'
    }
}
Assert-ControlOwner $root
function Find-Control([string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Wait-Control([string]$Id, [string]$Previous = '', [switch]$List, [switch]$PresenceOnly) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $control = Find-Control $Id
        if ($PresenceOnly -and $control) { return $control }
        if ($control -and $control.Current.IsEnabled -and $control.Current.BoundingRectangle.Width -gt 0) {
            $old = if ($Previous) { Find-Control $Previous }
            if (!$old -or $old.Current.BoundingRectangle.Width -le 0) {
                if (!$List -or $control.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                    [System.Windows.Automation.PropertyCondition]::new(
                        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                        [System.Windows.Automation.ControlType]::ListItem))) { return $control }
            }
        }
        Start-Sleep -Milliseconds 10
    } while ($timer.ElapsedMilliseconds -lt 7000)
    throw "Timed out waiting for $Id."
}
function Measure-Page([string]$Nav, [string]$Target, [string]$Previous = '') {
    $button = Wait-Control $Nav
    Assert-ControlOwner $button
    $invoke = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $invoke.Invoke()
    $null = Wait-Control $Target $Previous
    $elapsed = $watch.ElapsedMilliseconds
    Start-Sleep -Milliseconds 450
    return $elapsed
}

$null = Wait-Control 'Notice.Expand.nvidia' -PresenceOnly
if ($Mode -eq 'Startup') {
    $results.startupToNotificationControlMs = [math]::Round(([datetime]::UtcNow.Ticks - $StartUtcTicks) / 10000)
    $results | ConvertTo-Json
    return
}
$results.width = $root.Current.BoundingRectangle.Width
$results.height = $root.Current.BoundingRectangle.Height
$results.sampleSeconds = $SampleSeconds
$results.firstHomeMs = Measure-Page 'NavHome' 'HomeRepositoryName' 'Notice.Expand.nvidia'
$results.firstSettingsMs = Measure-Page 'NavSettings' 'SettingsNavSearchBox'
$search = Wait-Control 'SettingsNavSearchBox'
$box = $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
if ($box.Current.Value) { throw 'Expected an unused settings search box.' }
$results.searchMs = foreach ($term in '存档','通知','语言') {
    Assert-ControlOwner $search
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $box.SetValue($term)
    $null = Wait-Control 'SettingsSearchResults' -List
    @{query=$term;ms=$timer.ElapsedMilliseconds}
    Assert-ControlOwner $search
    $box.SetValue('')
    $null = Wait-Control 'SettingsCategoryScroll' 'SettingsSearchResults'
}
$null = Measure-Page 'NavHome' 'HomeRepositoryName' 'SettingsNavSearchBox'
Start-Sleep -Seconds 2
$results.homeBefore = Measure-Idle
$results.navigation = foreach ($i in 1..$Cycles) {
    $toSettings = Measure-Page 'NavSettings' 'SettingsNavSearchBox'
    $toHome = Measure-Page 'NavHome' 'HomeRepositoryName' 'SettingsNavSearchBox'
    Assert-Running
    [ordered]@{settingsMs=$toSettings;homeMs=$toHome;privateMiB=[math]::Round($proc.PrivateMemorySize64/1MB,1)}
}
Start-Sleep -Seconds 2
$results.homeAfter = Measure-Idle
$results | ConvertTo-Json -Depth 5
