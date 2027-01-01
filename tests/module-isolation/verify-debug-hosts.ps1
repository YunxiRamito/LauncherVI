# Default checks both Debug hosts. Use -Published for a self-contained native package.
param(
    [string]$Bin = "$PSScriptRoot/../../bin/Debug/net8.0-windows10.0.22621.0/win-x64",
    [string]$Dotnet,
    [switch]$Published
)
$ErrorActionPreference = 'Stop'
$bin = (Resolve-Path -LiteralPath $Bin).Path
$modes = 'dll', 'exe'
if ($Published) {
    $config = Get-Content -LiteralPath "$bin/LauncherVI.runtimeconfig.json" -Raw | ConvertFrom-Json
    if ($config.runtimeOptions.includedFrameworks.name -notcontains 'Microsoft.NETCore.App') {
        throw 'Expected a self-contained LauncherVI package'
    }
    $modes = 'probe', 'exe'
} else {
    if (!$Dotnet) { $Dotnet = (Get-Command dotnet.exe).Source }
    $dotnet = (Resolve-Path -LiteralPath $Dotnet).Path
}
$root = Join-Path $env:TEMP ([guid]::NewGuid())
foreach ($mode in $modes) {
    $data = (New-Item -ItemType Directory -Path "$root/$mode" -Force).FullName
    $info = [Diagnostics.ProcessStartInfo]::new("$bin/LauncherVI.exe")
    if ($mode -eq 'dll') {
        $info.FileName = $dotnet
        $info.Arguments = '"' + $bin + '\LauncherVI.dll"'
    }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.WorkingDirectory = $bin
    if (!$Published) { $info.EnvironmentVariables['DOTNET_ROOT_X64'] = Split-Path $dotnet }
    if ($mode -eq 'probe') {
        $info.Arguments = '--probe-runtime'
        $info.RedirectStandardOutput = $true
    }
    foreach ($key in 'LAUNCHER_VI_DATA', 'LAUNCHER_CONNECTION_DIR', 'LAUNCHER_APPEARANCE_DIR') {
        $info.EnvironmentVariables[$key] = $data
    }
    $info.EnvironmentVariables['WEBVIEW2_USER_DATA_FOLDER'] = "$data/web"
    $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'repository'
    $process = [Diagnostics.Process]::Start($info)
    try {
        if ($mode -eq 'probe') {
            $receipt = $process.StandardOutput.ReadToEndAsync()
            if (!$process.WaitForExit(10000) -or !$receipt.Wait(2000)) { throw 'Runtime probe timed out' }
            if ($process.ExitCode -ne 0 -or $receipt.Result.Trim() -cne 'runtime-probe: 0') {
                throw "Runtime probe failed ($($process.ExitCode)) $($receipt.Result)"
            }
            Write-Output 'PASS native runtime probe'
            continue
        }
        $stable = 0
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (!$process.HasExited -and $timer.Elapsed.TotalSeconds -lt 20) {
            Start-Sleep -Milliseconds 200
            $process.Refresh()
            if ($process.MainWindowHandle -and $process.MainWindowTitle -like 'Launcher VI*' -and $process.Responding) {
                if (++$stable -ge 10) { break }
            } else { $stable = 0 }
        }
        if ($stable -lt 10 -or !$process.CloseMainWindow() -or !$process.WaitForExit(8000) -or $process.ExitCode -ne 0) {
            $status = if ($process.HasExited) { "exit $($process.ExitCode)" } else { "still running" }
            throw "$mode failed to show or close its own responsive window ($status). See $data"
        }
        if (Select-String -LiteralPath "$data/logs/launcher.log" -SimpleMatch '[crash:') {
            throw "$mode reported an unhandled exception. See $data"
        }
        Write-Output "PASS $mode responsive window, clean exit and log ($data)"
    } finally {
        if (!$process.HasExited) { $process.Kill(); [void]$process.WaitForExit(4000) }
        $process.Dispose()
    }
}
