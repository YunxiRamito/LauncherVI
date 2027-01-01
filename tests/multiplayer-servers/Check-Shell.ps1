# Read-only checks for the XAML shell and its bundled translations. Run with PowerShell 7.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
[xml]$windows = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.xaml"
$names = [System.Xml.XmlNamespaceManager]::new($windows.NameTable)
$names.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
$links = $windows.SelectNodes("//*[@x:Name='ShellLinks']/*[local-name()='Button']", $names)
$ids = foreach ($button in $links) {
    if ($button.GetAttribute('Click') -ne 'ShellLink_Click') { throw 'Unexpected shell command' }
    $button.GetAttribute('AutomationProperties.AutomationId')
}
if (($ids -join ',') -cne 'NavHome,NavMultiplayer,NavLaunch,NavWorkshop,NavSettings') {
    throw "Unexpected navigation order: $ids"
}
$pane = $windows.SelectSingleNode("//*[@x:Name='ScaledContent']/*[@x:Name='MultiplayerPane']", $names)
if ($pane.GetAttribute('Visibility') -ne 'Collapsed') { throw 'Multiplayer should be hidden on startup' }
foreach ($id in 'MultiplayerPicker','MultiplayerJoin','MultiplayerDetails','MultiplayerStatus') {
    $buttons = $pane.SelectNodes(".//*[@AutomationProperties.AutomationId='$id']")
    if ($buttons.Count -ne 1 -or !$buttons[0].GetAttribute('Click')) { throw "Missing command $id" }
}

$file = [IO.File]::OpenRead("$root/Resources/compiled/launcher-strings.json.gz")
try {
    $gzip = [IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionMode]::Decompress)
    $reader = [IO.StreamReader]::new($gzip)
    try { $compiled = $reader.ReadToEnd() }
    finally { $reader.Dispose() }
}
finally { $file.Dispose() }
$source = Get-Content -Raw -LiteralPath "$root/launcher-strings.json"
if ($source.ReplaceLineEndings() -cne $compiled.ReplaceLineEndings()) { throw 'Stale translation bundle' }
$strings = $compiled | ConvertFrom-Json -AsHashtable
$keys = @($strings['zh-CN'].Keys.Where({ $_ -cmatch '^mp[a-z]' })) + 'shellMultiplayer'
foreach ($key in 'mpserver','mpjoin','mpadd','mpremove','mpdetails','mpenvironment') {
    if ($keys -cnotcontains $key) { throw "Missing command label $key" }
}
foreach ($lang in 'zh-CN','zh-Hant','en','ja') {
    foreach ($key in $keys) {
        if ([string]::IsNullOrWhiteSpace($strings[$lang][$key])) { throw "Missing $lang label $key" }
    }
}
"Multiplayer shell passed. Five tabs, four actions, $($keys.Count) keys in four languages."
