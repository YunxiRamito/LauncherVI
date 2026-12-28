# Offline only. Render in a fresh PowerShell process when editing the C# sources.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Dest, [switch]$IncludeReflections)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Xaml
$refs = @([Windows.Point].Assembly.Location, [Windows.Media.DrawingVisual].Assembly.Location,
          [Windows.FrameworkElement].Assembly.Location, [Uri].Assembly.Location, [Windows.Markup.IUriContext].Assembly.Location)
if ($PSVersionTable.PSEdition -eq 'Core') {
    $refs += Get-ChildItem -Path "$PSHOME\ref\*.dll" | ForEach-Object FullName
}
$sources = @('NightMist.cs','ReadingScenes.cs','WaterMirror.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
Add-Type -Path $sources -ReferencedAssemblies $refs
$null = [IO.Directory]::CreateDirectory($Dest)
[BayArt.NightMist]::Render($Dest)
[BayArt.ReadingScenes]::Render($Dest)
if ($IncludeReflections) { [BayArt.WaterMirror]::Render($Dest) }
