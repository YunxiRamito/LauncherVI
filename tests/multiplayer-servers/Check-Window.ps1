param([switch]$MultiplayerEnabled, [switch]$Capture)
$ErrorActionPreference='Stop'
if (!$env:GTAVI_TMP -or !$env:GTAVI_ROOT -or
    [IO.Path]::GetDirectoryName($env:GTAVI_TMP) -ne (Join-Path $env:GTAVI_ROOT '.tmp') -or
    (Get-Item -LiteralPath $env:GTAVI_TMP).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
    throw 'Use the workspace runner with an isolated test directory.'
}
Set-Location (Resolve-Path "$PSScriptRoot/../..")
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$exe=Get-ChildItem bin/x64/Debug -Filter LauncherVI.exe -File -Recurse | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if(!$exe){throw "No debug exe"}
$dst=New-Item -ItemType Directory "$env:GTAVI_TMP/client"
Copy-Item -Path "$($exe.DirectoryName)/*" -Destination $dst.FullName -Recurse
$d=New-Item -ItemType Directory "$env:GTAVI_TMP/fixture"
$env:LAUNCHER_VI_DATA=$env:LAUNCHER_APPEARANCE_DIR=$env:LAUNCHER_CONNECTION_DIR=$d.FullName
$env:WEBVIEW2_USER_DATA_FOLDER=(New-Item -ItemType Directory "$env:GTAVI_TMP/webview").FullName
$env:LAUNCHER_VI_PROBE="notifications"
$env:LAUNCHER_VI_STATUS_PROBE=if($MultiplayerEnabled){"lobby"}else{"companion"}
$env:LOCALAPPDATA=$env:APPDATA=$d.FullName
$env:LAUNCHER_VI_MP_PREVIEW=if($MultiplayerEnabled){'1'}else{$null}
function Get-MpAutomationControl([string]$controlId, [switch]$IncludeDisabled){
  $byId=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$controlId)
  $deadline=[datetime]::Now.AddSeconds(14)
  do {
    if($p.HasExited){throw "probe exited $($p.ExitCode)"}
    $p.Refresh()
    if($p.MainWindowHandle -ne [IntPtr]::Zero){
      $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
      if($window.Current.ProcessId -ne $p.Id){throw 'wrong window'}
      $el=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byId)
      if($el -and $el.Current.ProcessId -eq $p.Id -and ($IncludeDisabled -or $el.Current.IsEnabled) -and $el.Current.BoundingRectangle.Width -gt 0){return $el}
    }
    Start-Sleep -Milliseconds 300
  } while([datetime]::Now -lt $deadline)
  throw "control not ready $controlId"
}
function Test-MpNotices([string]$label) {
  Invoke-MpButton E5News
  $null = Get-MpAutomationControl E5Notice0
  $viewer = Get-MpAutomationControl E5NoticeScroll
  Save-LobbyCapture $label
  $scroll = $viewer.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
  if ($scroll.Current.VerticallyScrollable) {
    $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
    Start-Sleep -Milliseconds 500
  }
  $last = Get-MpAutomationControl E5Notice1
  if ($last.Current.IsOffscreen -or $last.Current.BoundingRectangle.Bottom -gt (Get-MpAutomationControl CloseButton).Current.BoundingRectangle.Top) {
    throw 'Second announcement must be readable above the footer'
  }
  Save-LobbyCapture "$label-end"
  Invoke-MpButton CloseButton
}
function Invoke-MpButton([string]$controlId){
  $ui=Get-MpAutomationControl $controlId
  Write-Output "$controlId $($ui.Current.Name) $($ui.Current.BoundingRectangle)"
  $ui.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 670
}
$p=Start-Process -FilePath "$dst/LauncherVI.exe" -WorkingDirectory $dst.FullName -WindowStyle Hidden -PassThru
try{
  if(!$MultiplayerEnabled){
    foreach($id in 'NavHome','NavLaunch','NavWorkshop','NavSettings'){
      $link=Get-MpAutomationControl $id
      if(!$link.Current.Name -or $link.Current.IsOffscreen){throw "missing public page $id"}
    }
    $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    foreach($id in 'NavMultiplayer','MultiplayerPane','E5Server','E5Join','E5Picker'){
      $byId=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id)
      if($window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byId)){
        throw "disabled page exposed in automation tree: $id"
      }
    }
    if(Test-Path -LiteralPath "$d/multiplayer-servers.json"){throw 'unexpected multiplayer history'}
    Write-Output 'PASS four public pages, no multiplayer controls'
    return
  }
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class LobbyWindow {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h,IntPtr dc,uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
}
"@
  function Save-LobbyCapture([string]$label){
    if (!$Capture) {return}
    Add-Type -AssemblyName System.Drawing
    $rect=$window.Current.BoundingRectangle
    $bmp=[Drawing.Bitmap]::new([int]$rect.Width,[int]$rect.Height)
    $graphics=[Drawing.Graphics]::FromImage($bmp)
    try {
      $dc=$graphics.GetHdc()
      try {if(![LobbyWindow]::PrintWindow($p.MainWindowHandle,$dc,2)){throw 'Cannot capture isolated window'}}
      finally {$graphics.ReleaseHdc($dc)}
      $bmp.Save("$env:GTAVI_TMP/E5-WinUI-$label.png",[Drawing.Imaging.ImageFormat]::Png)
    } finally {$graphics.Dispose();$bmp.Dispose()}
  }
  foreach($attempt in 1,2){
    if($attempt -eq 1){$null=Get-MpAutomationControl E5Server}else{Invoke-MpButton NavMultiplayer}
    $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    if($window.Current.ProcessId -ne $p.Id){throw 'wrong preview process'}
    $size=if($attempt -eq 1){@(1280,720)}else{@(810,500)}
    if(![LobbyWindow]::SetWindowPos($p.MainWindowHandle,[IntPtr]::Zero,0,0,$size[0],$size[1],22)){throw 'resize failed'}
    Start-Sleep -Milliseconds 800
    $controls=@{}
    foreach($id in 'E5Server','E5Join','E5News','E5Details','E5Profile'){
      $button=Get-MpAutomationControl $id
      if(!$button.Current.Name -or $button.Current.IsOffscreen){throw "missing accessible control $id"}
      $controls[$id]=$button.Current.BoundingRectangle
      if($id -eq 'E5Server' -and $button.Current.Name -notmatch 'Ursa'){throw 'wrong selected server'}
      if($id -eq 'E5Profile' -and ($button.Current.Name -notmatch '8/24' -or $button.Current.Name -match '本服在线|本服上線')){throw 'wrong population'}
    }
    if($controls.E5Server.Bottom -gt $controls.E5Join.Top+1 -or $controls.E5Details.Left -lt $controls.E5Join.Right-1 -or
       $controls.E5Profile.Left -lt $controls.E5Details.Right-1 -or $controls.E5News.Bottom -ge $controls.E5Profile.Top){
       throw 'lobby controls overlap'
    }
    if ((Get-MpAutomationControl LobbyWordmark).Current.Name -notmatch 'URSA') {throw 'expected artistic title'}
    Save-LobbyCapture @('wide','small')[$attempt-1]
    if($attempt -eq 1){
      Test-MpNotices 'notices'
      Invoke-MpButton E5Details
      Invoke-MpButton CloseButton
      Invoke-MpButton E5Server
      $refresh = (Get-MpAutomationControl E5MenuRefresh).Current.BoundingRectangle
      $search = (Get-MpAutomationControl E5MenuSearch).Current.BoundingRectangle
      if ($refresh.Right -gt $search.Left -or [Math]::Abs($refresh.Top - $search.Top) -gt 1 -or
          $search.Bottom -gt (Get-MpAutomationControl E5MenuServer0).Current.BoundingRectangle.Top) {
        throw 'Refresh and search must appear side by side above the servers'
      }
      Save-LobbyCapture 'picker'
      $serverNames = 'Ursa','Harbor','Sunset','Coast'
      $status = '8/24','维护中|維護中|Maintenance|メンテナンス中','离线|離線|Offline|オフライン','2/24'
      foreach ($i in 0,1,2,3) {
        $row = Get-MpAutomationControl "E5MenuServer$i"
        if ($row.Current.Name -notmatch $serverNames[$i] -or $row.Current.Name -notmatch $status[$i]) {
          throw "Missing picker name or status $($row.Current.Name)"
        }
      }
      Invoke-MpButton E5MenuSearch
      $query = Get-MpAutomationControl E5MenuSearchBox
      $query.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('harbor')
      Start-Sleep -Milliseconds 400
      if ((Get-MpAutomationControl E5MenuServer1).Current.Name -notmatch 'Harbor') {throw 'wrong search result'}
      if ($window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
          [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'E5MenuServer0'))) {
          throw 'unmatched server still visible after search'
      }
      Invoke-MpButton E5MenuSearch
      $null = Get-MpAutomationControl E5MenuServer0
      Invoke-MpButton E5MenuRefresh
      if ((Get-MpAutomationControl E5Join).Current.Name -notmatch '登录|登入|Sign in|ログイン') {throw 'expected sign-in for an online server'}
    } else {
      if(Test-Path -LiteralPath "$d/multiplayer-servers.json"){throw 'browsing changed the server history'}
      foreach ($i in 1,2,3,0) {
        Invoke-MpButton E5Server
        Invoke-MpButton "E5MenuServer$i"
        if ((Get-MpAutomationControl E5Server).Current.Name -notmatch $serverNames[$i] -or
            (Get-MpAutomationControl E5Profile).Current.Name -notmatch $status[$i]) {
            throw "Wrong lobby name or status after selecting $($serverNames[$i])"
        }
        if ($i -in 1,2,3) {
          $action = (Get-MpAutomationControl E5Join -IncludeDisabled).Current
          $expected = switch ($i) {
            1 { $status[1] }
            2 { '服务器离线|伺服器離線|Server offline|サーバーはオフラインです' }
            3 { '暂未开放|暫未開放|Not yet available|現在利用できません' }
          }
          if ($action.IsEnabled -or $action.Name -notmatch $expected) {throw "Unexpected action for $($serverNames[$i]): $($action.Name)"}
          if ($i -eq 2) { Save-LobbyCapture 'offline' }
        }
        if ($i -eq 1) {
          if ((Get-MpAutomationControl LobbyBadge).Current.Name -notmatch 'HARBOR') {throw 'expected large Harbor icon'}
          if(![LobbyWindow]::SetWindowPos($p.MainWindowHandle,[IntPtr]::Zero,0,0,1280,720,22)){throw 'resize icon mode'}
          Start-Sleep -Milliseconds 800
          Save-LobbyCapture 'icon'
          if(![LobbyWindow]::SetWindowPos($p.MainWindowHandle,[IntPtr]::Zero,0,0,$size[0],$size[1],22)){throw 'restore minimum size'}
          Start-Sleep -Milliseconds 500
        } elseif ($i -eq 0 -and (Get-MpAutomationControl LobbyWordmark).Current.Name -notmatch 'URSA') {
          throw 'wordmark did not return after switching from icon mode'
        }
      }
      Test-MpNotices 'notices-small'
    }
    Invoke-MpButton NavHome
    if($window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
       [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'E5Join'))){
      throw 'lobby remained visible on the home page'
    }
  }
  Write-Output 'PASS lobby layout, announcements, details, refresh, search, return home and switch servers'
}finally{
 if(!$p.HasExited){[void]$p.CloseMainWindow();if(!$p.WaitForExit(5000) -and $p.Path -eq (Join-Path $dst.FullName "LauncherVI.exe")){Stop-Process -InputObject $p; $p.WaitForExit()}}
}
