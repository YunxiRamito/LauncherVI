# Build Debug win-x64 with -p:LauncherModuleFaultTests=true before running.
[CmdletBinding(DefaultParameterSetName='Startup')]
param(
    [Parameter(ParameterSetName='Overlay', Mandatory)][switch]$Overlay,
    [Parameter(ParameterSetName='Overlay')][switch]$RemoteOverlay,
    [Parameter(ParameterSetName='Overlay')][switch]$WorkerDanmaku,
    [Parameter(ParameterSetName='DanmakuReload', Mandatory)][switch]$DanmakuReload,
    [Parameter(ParameterSetName='DanmakuReload')][switch]$SignedIn,
    [Parameter(ParameterSetName='TrayExit', Mandatory)][switch]$TrayExit,
    [Parameter(ParameterSetName='TrayExit')][switch]$RequireTray,
    [Parameter(ParameterSetName='PortBatch', Mandatory)][switch]$PortBatch,
    [Parameter(ParameterSetName='Account')][switch]$AccountsOnly,
    [Parameter(ParameterSetName='Startup')][switch]$StartupOnly,
    [Parameter(ParameterSetName='Selected', Mandatory)][string[]]$ModuleName,
    [string]$Bin = "$PSScriptRoot/../../bin/Debug/net8.0-windows10.0.22621.0/win-x64"
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$Bin/LauncherVI.exe").Path
$scratch = if ($env:GTAVI_TMP) { $env:GTAVI_TMP } else { $env:TEMP }
$root = New-Item -ItemType Directory -Path (Join-Path $scratch ([guid]::NewGuid()))
$source = (Get-Content "$PSScriptRoot/../../src/MainWindow/MainWindow.*.cs" -Raw) -join "`n"
$starts = [regex]::Matches($source, '_modules\.(\w+)\.Start\("([^"]+)"')
if (!$starts.Count) { throw 'No startup hooks found' }
$owners = [ordered]@{
    'account.render' = 'Account'
    'account.greeting' = 'Account'
    'account.danmaku' = 'Widgets'
    'account.details' = 'Account'
    'account.avatar' = 'Account'
    'account.plugins' = 'Plugin'
    'account.preferences' = 'AI'
}
$accountHooks = @($owners.Keys)
foreach ($hook in $starts) {
    $owners.Add($hook.Groups[2].Value, $hook.Groups[1].Value)
}
Write-Output $root.FullName
$failed = @()
$modules = @()
if (!$StartupOnly) { $modules += $accountHooks }
if (!$AccountsOnly) { $modules += $starts | ForEach-Object { $_.Groups[2].Value } }
if (!$AccountsOnly) {
    $owners.Add('home.rollback', 'Plugin')
    $modules += 'home.rollback'
}
if ($ModuleName) {
    foreach ($name in $ModuleName) {
        if ($name -cnotin $modules) { throw "Unknown injection point: $name" }
    }
    $modules = $modules | Where-Object { $_ -cin $ModuleName }
}
if ($TrayExit) { $modules = @('tray-exit') }
if ($PortBatch) { $modules = @('port-batch') }
if ($Overlay) { $modules = @('overlay') }
if ($DanmakuReload) { $modules = @('danmaku-reload') }
foreach ($module in $modules) {
    $data = New-Item -ItemType Directory -Path (Join-Path $root.FullName $module)
    if ($RemoteOverlay) {
        if (!$env:GTAVI_TMP) { throw 'Set GTAVI_TMP for the overlay fixture' }
        $fixture = "$PSScriptRoot/../plugin-manifest/host"
        dotnet build $fixture -c Debug -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw 'Overlay fixture build failed' }
        '[]' | Set-Content "$($data.FullName)/plugins-disabled.json" -Encoding utf8
        $shared = New-Item -ItemType Directory -Path "$($data.FullName)/plugins/probe.shared" -Force
        @{id='probe.shared';name='Public';version='1.0.0';contractVersion=11;defaultEnabled=$true
          widgets=@(@{id='test';title='Public';body=@{kind='button';text='public';command='old'}})} |
            ConvertTo-Json -Depth 6 | Set-Content "$($shared.FullName)/plugin.json" -Encoding utf8
        $surface = New-Item -ItemType Directory -Path "$($data.FullName)/plugins/probe.surface" -Force
        Copy-Item "$env:GTAVI_TMP/plugin-host/bin/net8.0-windows10.0.22621.0/PluginHostChecks.dll" $surface.FullName
        @{id='probe.surface';name='Surface';version='1.0.0';contractVersion=11;defaultEnabled=$true
          entryAssembly='PluginHostChecks.dll';entryType='SurfaceFixture'} |
            ConvertTo-Json | Set-Content "$($surface.FullName)/plugin.json" -Encoding utf8
        $target = New-Item -ItemType Directory -Path "$($data.FullName)/plugins/probe.target" -Force
        Copy-Item "$($surface.FullName)/PluginHostChecks.dll" $target.FullName
        @{id='probe.target';name='Target';version='1.0.0';contractVersion=11;defaultEnabled=$true
          entryAssembly='PluginHostChecks.dll';entryType='TargetFixture';capabilities=@('theme.override')} |
            ConvertTo-Json | Set-Content "$($target.FullName)/plugin.json" -Encoding utf8
        $destination = New-Item -ItemType Directory -Path "$($data.FullName)/plugins/probe.overlay" -Force
        Copy-Item "$env:GTAVI_TMP/plugin-host/bin/net8.0-windows10.0.22621.0/PluginHostChecks.dll" $destination.FullName
        @{id='probe.overlay';name='Overlay';version='1.0.0';contractVersion=11;overlay=$true;defaultEnabled=$true
          entryAssembly='PluginHostChecks.dll';entryType='OverlayFixture'} |
            ConvertTo-Json | Set-Content "$($destination.FullName)/plugin.json" -Encoding utf8
    }
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    if ($RemoteOverlay) {
        $info.EnvironmentVariables['LAUNCHER_THEME_DIR'] = Join-Path $data.FullName 'theme-store'
        $pack = New-Item -ItemType Directory -Path (Join-Path $data.FullName 'theme-fixture')
        @{schemaVersion=1;id='worker-theme';displayName='Worker';gameVariant='vi';loadingTextLayout='VI'
          frameDurationMilliseconds=100;buttonSounds=@();launcherIntroFrames=@('intro.webp');gameLaunchLoopFrames=@('loop.webp')} |
            ConvertTo-Json | Set-Content "$($pack.FullName)/theme.json" -Encoding utf8
        foreach ($frame in 'intro.webp','loop.webp') { [IO.File]::WriteAllBytes("$($pack.FullName)/$frame", [byte[]]@(0)) }
        [IO.Compression.ZipFile]::CreateFromDirectory($pack.FullName, "$($data.FullName)/worker.vitheme")
    }
    $info.UseShellExecute = $false
    $info.WindowStyle = 'Hidden'
    $info.WorkingDirectory = Split-Path $exe
    $info.EnvironmentVariables['LAUNCHER_VI_DATA'] = $data.FullName
    $info.EnvironmentVariables['LAUNCHER_APPEARANCE_DIR'] = $data.FullName
    $info.EnvironmentVariables['LAUNCHER_CONNECTION_DIR'] = $data.FullName
    $info.EnvironmentVariables['WEBVIEW2_USER_DATA_FOLDER'] = Join-Path $data.FullName 'webview'
    $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'repository'
    if ($PortBatch -or $Overlay) {
        # A real notification area would otherwise open the interactive exit dialog on CloseMainWindow.
        '{"closeAction":"exit"}' | Set-Content -LiteralPath (Join-Path $data.FullName 'tray-preferences.json') -Encoding utf8
    }
    if ($DanmakuReload) {
        '{"closeAction":"exit"}' | Set-Content -LiteralPath "$data/tray-preferences.json" -Encoding utf8
        '{"schema":1,"welcomePending":false,"welcomeSeen":["theme","scout","directory"],"telemetry":{"consentState":"declined","consentVersion":2}}' |
            Set-Content -LiteralPath "$data/settings.json" -Encoding utf8
        # Use a per-process pipe so the test cannot activate an installed launcher.
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'notifications'
        $info.EnvironmentVariables['LAUNCHER_SKIP_PROTOCOL_REG'] = '1'
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE_DANMAKU_RELOAD'] = '1'
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE_DANMAKU'] = '1'
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE_STYLE'] = if ($SignedIn) { '1' } else { '0' }
        $info.EnvironmentVariables['LAUNCHER_THEME_DIR'] = "$data/themes"
        $info.EnvironmentVariables['LAUNCHER_UPDATE_DATA_DIR'] = "$data/updates"
        $info.EnvironmentVariables['LOCALAPPDATA'] = $data.FullName
        $info.EnvironmentVariables['APPDATA'] = $data.FullName
        $info.EnvironmentVariables.Remove('LAUNCHER_VI_FAIL_START')
    } elseif ($TrayExit) {
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'tray-exit'
        $info.EnvironmentVariables.Remove('LAUNCHER_VI_FAIL_START')
    } elseif ($PortBatch) {
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'port-batch'
        $info.EnvironmentVariables.Remove('LAUNCHER_VI_FAIL_START')
    } elseif ($Overlay) {
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE'] = 'overlay'
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE_DANMAKU'] = if ($WorkerDanmaku) { '1' } else { '0' }
        $info.EnvironmentVariables['LAUNCHER_VI_PROBE_REMOTE'] = if ($RemoteOverlay) { '1' } else { '0' }
        $info.EnvironmentVariables.Remove('LAUNCHER_VI_FAIL_START')
    } else {
        $info.EnvironmentVariables['LAUNCHER_VI_FAIL_START'] = $module
    }
    $proc = [Diagnostics.Process]::Start($info)
    try {
        # A cold XAML startup can exceed five seconds under build load. Wait for
        # this process's fault and responsive window before requesting shutdown.
        $log = Join-Path $data.FullName 'logs/launcher.log'
        if ($TrayExit) {
            if (!$proc.WaitForExit(45000) -or $proc.ExitCode -ne 0) { throw "Tray exit timed out or failed. See $log" }
            $events = Get-Content -LiteralPath $log -Raw
            if ($events -match '\[modules\].*failed|\[crash:' -or
                $events -notmatch '(?s)tray restored attached=(True|False).*tray waiting for last child.*tray exit requested.*tray closed') {
                throw "Incomplete tray shutdown. See $log"
            }
            $attached = $Matches[1] -eq 'True'
            $checks = [regex]::Matches($events, 'defer attached=(True|False) pending=True')
            if ($checks.Count -ne 3) { throw "Missing deferred exit observations. See $log" }
            $hidden = [regex]::Matches($events, 'defer attached=True pending=True visible=False')
            $attached = $attached -and $hidden.Count -eq 3
            if ($attached -and $events -notmatch 'tray balloon captured') {
                throw "Missing silent tray notification. See $log"
            }
            $level = [regex]::Match($events, '完整性级别 [A-Za-z]+').Value
            $registration = [regex]::Match($events, 'attached=(True|False) error=[0-9]+').Value
            Write-Output "Tray probe ($level, $registration, hidden=$($hidden.Count)/3)"
            if ($checks[0].Groups[1].Value -eq 'False' -and $events -notmatch 'tray loss fallback verified') {
                throw "Missing tray loss fallback. See $log"
            }
            if ($RequireTray -and !$attached) { throw "Tray attachment required for 4X ($level, $registration). See $log" }
            Write-Output "PASS deferred exit, restore and final child shutdown (tray attached=$attached)"
            continue
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $ready = $false
        $operation = if ($module -eq 'home.rollback') { 'home.plugins' } else { $module }
        $expected = if ($PortBatch) { '[modules] port batch passed' } elseif ($Overlay) { '[modules] overlay remount passed' } else { "[modules] $operation failed" }
        if ($DanmakuReload) { $expected = '[modules] Danmaku reload passed' }
        $peer = switch ($operation) {
            'home.plugins' { 'home widgets ready' }
            'home.widgets' { 'plugin host ready' }
            'onlineStatusTimer' { 'notice.tick received' }
            'InitializeLauncherNotices' { 'online.tick received' }
            default { if ($module.StartsWith('account.')) { 'account.ai received' } }
        }
        # Three complete widget sessions precede the separate overlay crash and hang checks.
        $timeout = if ($DanmakuReload -or ($WorkerDanmaku -and $RemoteOverlay)) { 90 } else { 45 }
        while (!$proc.HasExited -and $timer.Elapsed.TotalSeconds -lt $timeout) {
            Start-Sleep -Milliseconds 250
            $proc.Refresh()
            if ($timer.Elapsed.TotalSeconds -lt 5 -or $proc.HasExited -or $proc.MainWindowHandle -eq 0 -or ![IO.File]::Exists($log)) { continue }
            if ($DanmakuReload -and (Select-String -LiteralPath $log -Pattern 'danmaku.reload failed|\[crash:' -Quiet)) { break }
            if (!(Select-String -LiteralPath $log -SimpleMatch $expected -Quiet)) { continue }
            if ($peer -and !(Select-String -LiteralPath $log -SimpleMatch $peer -Quiet)) { continue }
            if ($proc.Responding) { $ready = $true; break }
        }
        $closed = $ready -and $proc.CloseMainWindow() -and $proc.WaitForExit(5000)
        $errors = @(Select-String -LiteralPath $log -Pattern '\[modules\].*failed|\[crash:' -ErrorAction SilentlyContinue)
        if ($DanmakuReload) {
            if (!$closed -or $proc.ExitCode -ne 0 -or $errors.Count) { throw "Danmaku reload failed. See $log" }
            $retries = @(Select-String -LiteralPath $log -SimpleMatch 'Danmaku startup timed out, retrying once')
            $stalled = @(Get-ChildItem -LiteralPath $data.FullName -Filter 'stall-danmaku-*')
            if ($retries.Count -ne 2 -or $stalled.Count -ne 4) { throw "Unexpected retry count. See $log" }
            $hung = [int](Get-Content -LiteralPath "$data/danmaku-hang" -Raw)
            if (Get-Process -Id $hung -ErrorAction SilentlyContinue) { throw "Surviving worker $hung" }
            foreach ($file in $stalled) {
                $workerId = [int]($file.Name -replace '^stall-danmaku-', '')
                if (Get-Process -Id $workerId -ErrorAction SilentlyContinue) { throw "Surviving worker $workerId" }
            }
            Write-Output "PASS danmaku reload, bounded retry, manual recovery and cancellation (signed in=$SignedIn)"
            continue
        }
        if ($PortBatch) {
            if (!$closed -or $proc.ExitCode -ne 0 -or $errors.Count) { throw "Port batch failed. See $log" }
            if (!(Select-String -LiteralPath $log -Pattern 'InfoHost receipt verified pid=[0-9]+')) {
                throw "Missing independent InfoHost receipt. See $log"
            }
            foreach ($marker in 'window settings lock and retry verified', 'launch preferences verified', 'upscaler profile isolation verified') {
                if (!(Select-String -LiteralPath $log -SimpleMatch $marker)) { throw "Missing $marker. See $log" }
            }
            Write-Output 'PASS port batch queue, offline cancellation, lease recovery and InfoHost receipt'
            continue
        }
        if ($Overlay) {
            if (!$closed -or $proc.ExitCode -ne 0 -or $errors.Count) { throw "Overlay remount failed. See $log" }
            if ($WorkerDanmaku) {
                $workerId = [int](Get-Content "$($data.FullName)/danmaku-worker" -Raw)
                if ($workerId -ne [int](Get-Content "$($data.FullName)/danmaku-layout" -Raw)) { throw "Danmaku layout missing" }
                if ($workerId -le 0 -or $workerId -eq $proc.Id -or (Get-Process -Id $workerId -ErrorAction SilentlyContinue)) {
                    throw "Invalid or surviving danmaku worker $workerId"
                }
                if ($RemoteOverlay) {
                    $seen = @($workerId)
                    foreach ($fault in 'exit','hang') {
                        $retired = [int](Get-Content "$($data.FullName)/danmaku-$fault" -Raw)
                        if ($retired -le 0 -or $retired -in $seen -or (Get-Process -Id $retired -ErrorAction SilentlyContinue)) {
                            throw "Invalid or surviving danmaku $fault process $retired"
                        }
                        $seen += $retired
                    }
                    Write-Output "PASS danmaku exit, hang, peer response and restart ($seen)"
                }
                Write-Output "PASS native danmaku layout, settings and worker exit $workerId"
            }
            if ($RemoteOverlay) {
                if ((Get-Content "$($data.FullName)/shared-command" -Raw) -cne 'ping/ok,') { throw "Unexpected shared actions" }
                $surfaceId = [int](Get-Content "$($data.FullName)/surface-click" -Raw)
                if (Get-Process -Id $surfaceId -ErrorAction SilentlyContinue) { throw "Surface still alive $surfaceId" }
                Write-Output "PASS isolated surface, refresh and built-in fallback"
                foreach ($width in 601,602) {
                    $workerId = [int](Get-Content "$($data.FullName)/fault-$width" -Raw)
                    if (Get-Process -Id $workerId -ErrorAction SilentlyContinue) { throw "Worker still alive $workerId" }
                }
                Write-Output "PASS remote overlay geometry, visibility, click, crash, restart and timeout"
            }
            Write-Output "PASS overlay remount"
            continue
        }
        $delivered = $true
        if ($peer -and $errors.Count -eq 1) {
            $receipt = Select-String -LiteralPath $log -SimpleMatch $peer | Select-Object -Last 1
            $delivered = $receipt.LineNumber -gt $errors[0].LineNumber
        }
        if ($module -eq 'InitializeHomeCanvas') {
            foreach ($label in 'home widgets ready', 'plugin host ready') {
                if (!(Select-String -LiteralPath $log -SimpleMatch $label -Quiet)) { $delivered = $false }
            }
        }
        if ($module -eq 'home.rollback') {
            $delivered = $delivered -and !(Select-String -LiteralPath $log -SimpleMatch 'plugin host ready' -Quiet) -and
                (Select-String -LiteralPath $log -SimpleMatch 'home.plugins failed (InvalidOperationException, Plugin)' -Quiet)
        }
        $health = @(Select-String -LiteralPath $log -ErrorAction SilentlyContinue -Pattern (
            '\[modules\] health ' + [regex]::Escape($owners[$module]) + ' starts=\d+ faults=1\b'))
        if ($health.Count -eq 1 -and $delivered -and $closed -and $proc.ExitCode -eq 0 -and $errors.Count -eq 1 -and
            $errors[0].Line.Contains("[modules] $operation failed")) {
            Write-Output "PASS $module"
        } else {
            $failed += $module
            $status = if ($proc.HasExited) { '0x{0:X8}' -f $proc.ExitCode } else { 'running' }
            Write-Warning "FAIL $module (ready=$ready, closed=$closed, exit=$status, errors=$($errors.Count), health=$($health.Count), delivered=$delivered)"
        }
    } finally {
        if (!$proc.HasExited) { $proc.Kill(); $proc.WaitForExit() }
        $proc.Dispose()
    }
}
if ($failed.Count) { throw "Failed modules $failed" }
