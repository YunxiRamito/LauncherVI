# Run under PowerShell 7 with a regular desktop build and an isolated data root.
[CmdletBinding()]
param(
    [string]$Bin = "$PSScriptRoot/../../bin/Debug/net8.0-windows10.0.22621.0/win-x64",
    [switch]$Crash
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$Bin/LauncherVI.exe").Path
$scratch = if ($env:GTAVI_TMP) { $env:GTAVI_TMP } else { $env:TEMP }
$data = (New-Item -ItemType Directory -Path (Join-Path $scratch ([guid]::NewGuid()))).FullName
'[]' | Set-Content "$data/plugins-disabled.json" -Encoding utf8
$info = [Diagnostics.ProcessStartInfo]::new($exe)
$info.WindowStyle = 'Hidden'
$info.UseShellExecute = $false
$info.WorkingDirectory = Split-Path $exe
foreach ($key in 'LAUNCHER_VI_DATA','LAUNCHER_APPEARANCE_DIR','LAUNCHER_CONNECTION_DIR','WEBVIEW2_USER_DATA_FOLDER') {
    $info.EnvironmentVariables[$key] = $data
}
foreach ($key in @($info.EnvironmentVariables.Keys)) {
    if ($key -like 'LAUNCHER_VI_PROBE*' -or $key -eq 'LAUNCHER_VI_FAIL_START') {
        $info.EnvironmentVariables.Remove($key)
    }
}
$log = "$data/logs/launcher.log"
$launcher = [Diagnostics.Process]::Start($info)
$worker = $null
try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 200
        $launcher.Refresh()
        if ($launcher.HasExited) { throw "Unexpected launcher exit. See $log" }
        $lines = Get-Content $log -Raw -ErrorAction SilentlyContinue
        $ready = $lines -match '已挂载插件浮层：com\.launcher\.danmaku' -and
            $lines -match 'Danmaku worker ready pid=(\d+)'
    } until ($ready -or $timer.Elapsed.TotalSeconds -gt 30)
    if (!$ready) { throw "Missing isolated widget. See $log" }
    $worker = Get-Process -Id ([int]$Matches[1])
    if ($worker.Parent.Id -ne $launcher.Id -or $worker.Path -ne $exe -or
        $worker.CommandLine -notmatch '\s--plugin-worker$') { throw 'Unexpected worker identity' }
    if ($Crash) {
        $worker.Kill()
        if (!$worker.WaitForExit(5000)) { throw 'Worker did not exit' }
        $timer.Restart()
        while (!(Select-String -LiteralPath $log -SimpleMatch -Pattern 'com.launcher.danmaku Plugin worker:')) {
            if ($timer.Elapsed.TotalSeconds -gt 12) { throw "Missing worker failure. See $log" }
            Start-Sleep -Milliseconds 200
        }
    }
    $launcher.Refresh()
    if ($launcher.HasExited -or !$launcher.Responding -or !$launcher.CloseMainWindow() -or
        !$launcher.WaitForExit(12000) -or $launcher.ExitCode -ne 0) { throw "Launcher close failed. See $log" }
    if (!$worker.WaitForExit(5000)) { throw 'Orphaned widget worker' }
    "PASS launcher $($launcher.Id) worker $($worker.Id) crash=$Crash"
} finally {
    if (!$launcher.HasExited) { $launcher.Kill(); $launcher.WaitForExit() }
    $launcher.Dispose()
    if ($worker) { $worker.Dispose() }
}
