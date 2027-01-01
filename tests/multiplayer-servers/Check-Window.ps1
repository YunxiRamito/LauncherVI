param([switch]$MultiplayerEnabled)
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
$env:LAUNCHER_VI_STATUS_PROBE="companion"
$env:LOCALAPPDATA=$env:APPDATA=$d.FullName
function Get-MpAutomationControl([string]$controlId){
  $byId=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$controlId)
  $deadline=[datetime]::Now.AddSeconds(14)
  do {
    if($p.HasExited){throw "probe exited $($p.ExitCode)"}
    $p.Refresh()
    if($p.MainWindowHandle -ne [IntPtr]::Zero){
      $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
      if($window.Current.ProcessId -ne $p.Id){throw 'wrong window'}
      $el=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byId)
      if($el -and $el.Current.ProcessId -eq $p.Id -and $el.Current.IsEnabled -and $el.Current.BoundingRectangle.Width -gt 0){return $el}
    }
    Start-Sleep -Milliseconds 300
  } while([datetime]::Now -lt $deadline)
  throw "control not ready $controlId"
}
function Assert-MpPrivate([string]$value){
  if($value -match 'play\.example\.com|(?:\d{1,3}\.){3}\d{1,3}'){throw 'Multiplayer endpoint exposed by UI'}
}
function Assert-MpDialogPrivate {
  $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
  $controls=$window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
  foreach($control in $controls) {
    # The title bar is also in the tree. Its exact vA.B.C.D version is not an address.
    if ($control.Current.Name -cne "v$($exe.VersionInfo.FileVersion)") {
      Assert-MpPrivate $control.Current.Name
    }
    Assert-MpPrivate $control.Current.HelpText
  }
}
function Assert-MpReturnPosition([bool]$leftEdge){
  $back=Get-MpAutomationControl MpBack
  $bounds=$back.Current.BoundingRectangle
  $window=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
  $client=$window.Current.BoundingRectangle
  $width=$bounds.Width/$client.Width
  $height=$bounds.Height/$client.Height
  $gap=if($leftEdge){$bounds.Left-$client.Left}else{$client.Right-$bounds.Right}
  $expected=.105
  if(!$back.Current.Name -or [math]::Abs($width-$expected) -gt .018 -or $height -lt .73 -or
     $bounds.Top -le $client.Top -or [math]::Abs($gap) -gt 16){throw "return strip misplaced ($width,$height,$gap)"}
}
function Invoke-MpButton([string]$controlId){
  $ui=Get-MpAutomationControl $controlId
  Assert-MpPrivate $ui.Current.Name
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
    foreach($id in 'NavMultiplayer','MultiplayerPane','MpExplore','MpOfficial'){
      $byId=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id)
      if($window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$byId)){
        throw "disabled page exposed in automation tree: $id"
      }
    }
    if(Test-Path -LiteralPath "$d/multiplayer-servers.json"){throw 'unexpected multiplayer history'}
    Write-Output 'PASS four public pages, no multiplayer controls'
    return
  }
  Invoke-MpButton NavMultiplayer
  $null=Get-MpAutomationControl MpExplore
  Invoke-MpButton MpOfficial
  Assert-MpReturnPosition $false
  $pick=Get-MpAutomationControl MultiplayerPicker
  $join=Get-MpAutomationControl MultiplayerJoin
  if(!$pick.Current.Name -or !$join.Current.Name){throw 'official controls missing accessible names'}
  if($pick.Current.BoundingRectangle.Bottom -gt $join.Current.BoundingRectangle.Top+1){throw 'picker must be above start'}
  if((Get-MpAutomationControl MultiplayerDetails).Current.Name -notmatch 'Ursa'){throw 'missing official server'}
  Invoke-MpButton MultiplayerPicker
  $null=Get-MpAutomationControl RepositorySearchToggle
  Invoke-MpButton NavMultiplayer
  Invoke-MpButton MpBack
  Invoke-MpButton MpExplore
  Assert-MpReturnPosition $true
  Invoke-MpButton MpRefresh
  $search=Get-MpAutomationControl MpSearch
  $query=$search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
  $query.SetValue('VoDkA')
  if((Get-MpAutomationControl MultiplayerDetails0).Current.Name -notmatch 'Ursa'){throw 'repository search lost Ursa'}
  $query.SetValue('')
  $address=Get-MpAutomationControl MultiplayerAddress
  $value=$address.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
  $value.SetValue('broken:0')
  Invoke-MpButton MpConnect
  $value.SetValue('play.example.com:30120')
  Invoke-MpButton MpConnect
  $name=Get-MpAutomationControl MultiplayerName
  $inputBox=$name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
  if($inputBox.Current.Value){throw 'address copied into server name'}
  $inputBox.SetValue('Ursa')
  Invoke-MpButton PrimaryButton
  $name=Get-MpAutomationControl MultiplayerName
  $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Fixture')
  Invoke-MpButton PrimaryButton
  # The isolated profile has no installed game. Joining must ask for a repository.
  $null=Get-MpAutomationControl RepositorySearchToggle
  Invoke-MpButton NavMultiplayer
  $active=Get-MpAutomationControl MpActiveRepo
  Assert-MpPrivate $active.Current.Name
  if($active.Current.Name -notmatch 'Fixture'){throw 'selection not changed'}
  if((Get-MpAutomationControl MultiplayerAddress).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value){
    throw 'manual address not cleared after save'
  }
  Invoke-MpButton MultiplayerDetails1
  $null=Get-MpAutomationControl CloseButton
  Assert-MpDialogPrivate
  Invoke-MpButton CloseButton
  Invoke-MpButton MpBack
  Invoke-MpButton MpOfficial
  if((Get-MpAutomationControl MultiplayerDetails).Current.Name -notmatch 'Ursa'){throw 'custom choice replaced official server'}
  Invoke-MpButton NavHome
  Invoke-MpButton NavMultiplayer
  Invoke-MpButton MpExplore
  if((Get-MpAutomationControl MultiplayerDetails1).Current.Name -notmatch 'Fixture'){throw 'saved server lost on navigation'}
  if(!$p.CloseMainWindow() -or !$p.WaitForExit(7000)){throw 'fixture did not close normally'}
  $p=Start-Process -FilePath "$dst/LauncherVI.exe" -WorkingDirectory $dst.FullName -WindowStyle Hidden -PassThru
  Invoke-MpButton NavMultiplayer
  Invoke-MpButton MpExplore
  if((Get-MpAutomationControl MultiplayerDetails1).Current.Name -notmatch 'Fixture'){throw 'saved server not restored'}
  Invoke-MpButton MultiplayerServer1
  $null=Get-MpAutomationControl RepositorySearchToggle
  Invoke-MpButton NavMultiplayer
  Invoke-MpButton MultiplayerRemoveServer
  $null=Get-MpAutomationControl PrimaryButton
  Assert-MpDialogPrivate
  Invoke-MpButton PrimaryButton
  if((Get-MpAutomationControl MultiplayerDetails0).Current.Name -notmatch 'Ursa'){throw 'removal lost official entry'}
  $saved=Get-Content -Raw -LiteralPath "$d/multiplayer-servers.json" | ConvertFrom-Json
  if($saved.Servers.Count -ne 0){throw 'fixture was not removed'}
  Write-Output 'PASS multiplayer UI'
}finally{
 if(!$p.HasExited){[void]$p.CloseMainWindow();if(!$p.WaitForExit(5000) -and $p.Path -eq (Join-Path $dst.FullName "LauncherVI.exe")){Stop-Process -InputObject $p; $p.WaitForExit()}}
}
