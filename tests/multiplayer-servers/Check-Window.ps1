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
    Assert-MpPrivate $control.Current.Name
    Assert-MpPrivate $control.Current.HelpText
  }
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
  Invoke-MpButton NavMultiplayer
  $pick=Get-MpAutomationControl MultiplayerPicker
  Assert-MpPrivate $pick.Current.Name
  Write-Output "picker $($pick.Current.Name) $($pick.Current.BoundingRectangle)"
  $join=Get-MpAutomationControl MultiplayerJoin
  Write-Output "join $($join.Current.Name) $($join.Current.BoundingRectangle)"
  Invoke-MpButton MultiplayerPicker
  Invoke-MpButton MultiplayerAddServer
  $name=Get-MpAutomationControl MultiplayerName
  $address=Get-MpAutomationControl MultiplayerAddress
  $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Fixture')
  $address.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('play.example.com:30120')
  Invoke-MpButton PrimaryButton
  $new=Get-MpAutomationControl MultiplayerPicker
  Assert-MpPrivate $new.Current.Name
  Write-Output "selection $($new.Current.Name)"
  if($new.Current.Name -notmatch 'Fixture'){throw 'selection not changed'}
  Invoke-MpButton MultiplayerDetails
  $null=Get-MpAutomationControl CloseButton
  Assert-MpDialogPrivate
  Invoke-MpButton CloseButton
  Invoke-MpButton NavHome
  Invoke-MpButton NavMultiplayer
  if((Get-MpAutomationControl MultiplayerPicker).Current.Name -notmatch 'Fixture'){throw 'selection lost'}
  Invoke-MpButton MultiplayerPicker
  Invoke-MpButton MultiplayerServer0
  if((Get-MpAutomationControl MultiplayerPicker).Current.Name -notmatch 'Ursa'){throw 'official server not selected'}
  Invoke-MpButton MultiplayerPicker
  Invoke-MpButton MultiplayerServer1
  if((Get-MpAutomationControl MultiplayerPicker).Current.Name -notmatch 'Fixture'){throw 'custom server not selected'}
  if(!$p.CloseMainWindow() -or !$p.WaitForExit(7000)){throw 'fixture did not close normally'}
  $p=Start-Process -FilePath "$dst/LauncherVI.exe" -WorkingDirectory $dst.FullName -WindowStyle Hidden -PassThru
  Invoke-MpButton NavMultiplayer
  if((Get-MpAutomationControl MultiplayerPicker).Current.Name -notmatch 'Fixture'){throw 'choice not restored'}
  Invoke-MpButton MultiplayerPicker
  Invoke-MpButton MultiplayerRemoveServer
  Assert-MpDialogPrivate
  Invoke-MpButton PrimaryButton
  if((Get-MpAutomationControl MultiplayerPicker).Current.Name -notmatch 'Ursa'){throw 'removal did not restore official server'}
  Write-Output 'PASS multiplayer UI'
}finally{
 if(!$p.HasExited){[void]$p.CloseMainWindow();if(!$p.WaitForExit(5000) -and $p.Path -eq (Join-Path $dst.FullName "LauncherVI.exe")){Stop-Process -InputObject $p; $p.WaitForExit()}}
}
