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
$visible = $links.Where({ $_.GetAttribute('Visibility') -ne 'Collapsed' })
if ($visible.Count -ne 5) {
    throw 'All five navigation links must be visible without a preview switch'
}
$shell = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.Shell.cs"
$palette = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.CommandPaletteSources.cs"
$shortcuts = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.Shortcuts.cs"
$window = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.xaml.cs"
if (($shell + $palette + $window) -match 'MultiplayerPageEnabled|LAUNCHER_VI_MP_PREVIEW' -or
    $shell -notmatch 'enum ShellPage \{ Home, Launch, Workshop, Settings, Multiplayer \}' -or
    $shell -notmatch '_links = \[NavHome, NavLaunch, NavWorkshop, NavSettings, NavMultiplayer\]' -or
    $shell -notmatch 'VirtualKey\.Number1 \+ i\),\s*Modifiers = VirtualKeyModifiers\.Control' -or
    $shell -notmatch 'button\.KeyboardAccelerators\.Add\(shortcut\)' -or
    $palette -notmatch 'Shortcut\("shellMultiplayer", page \+ "  Ctrl\+5", \(\) => NavigateToAsync\(ShellPage\.Multiplayer\)\)') {
    throw 'Online mode must have a public command and Ctrl+5 without remapping Ctrl+1 through Ctrl+4'
}
if ($shell -notmatch 'if \(move\) RememberShellPage\(page\)' -or
    $shell -notmatch 'if \(page == ShellPage.Multiplayer\) OpenLobby\(\)' -or
    $shell -notmatch 'if \(move && _visiblePage == ShellPage.Multiplayer\) CloseLobby\(\)' -or
    $shortcuts -notmatch 'VirtualKey\.Escape && !MainOverlayOpen && _visiblePage == ShellPage\.Multiplayer && ShellOwnsShortcut\(\)\)\s*\{\s*ReturnToPreviousPage\(\)' -or
    $window -notmatch 'ServerPickerPanel.Dismissed \+= OnServerDismissed' -or
    $window -notmatch 'E5Server.Focus\(FocusState.Programmatic\)') {
    throw 'The lobby must restore the previous tab, release its session and restore picker focus'
}
$pane = $windows.SelectSingleNode("//*[@x:Name='ScaledContent']/*[@x:Name='MultiplayerPane']", $names)
if ($pane.GetAttribute('Visibility') -ne 'Collapsed') { throw 'Multiplayer should be hidden on startup' }
$controls = $pane.SelectNodes(".//*[local-name()='Button']", $names)
if ($controls.Count -ne 5) { throw 'The lobby must only expose five commands' }
foreach ($id in 'E5Server','E5Join','E5Details','E5News','E5Profile') {
    $button = $pane.SelectSingleNode(".//*[@x:Name='$id' and @AutomationProperties.AutomationId='$id']", $names)
    if (!$button -or $button.GetAttribute('Click') -ne "${id}_Click") { throw "Missing lobby command $id" }
}
foreach ($id in 'LobbyWordmark','LobbyBadge','LobbyServerIcon','LobbyServerFallback','LobbyPlayer','LobbyPopulation','LobbyAvatar','LobbyOnlineDot','LobbyBusyDot','LobbyAwayDot') {
    if (!$pane.SelectSingleNode(".//*[@x:Name='$id']", $names)) { throw "Missing lobby element $id" }
}
if ($pane.SelectSingleNode(".//*[@x:Name='E5Server']//*[local-name()='FontIcon' and @Glyph='$([char]0xE804)']", $names)) {
    throw 'A car glyph should not replace the selected server icon'
}
if (!$windows.SelectSingleNode("//*[@x:Name='ScaledContent']/*[@x:Name='ServerPickerPanel' and @AutomationProperties.AutomationId='E5Picker']", $names)) {
    throw 'The server picker must share the repository and save picker overlay host'
}
[xml]$picker = Get-Content -Raw -LiteralPath "$root/src/Repository/MultiplayerPickerPanel.xaml"
foreach ($surface in $pane, $picker.DocumentElement) {
    if ($surface.SelectNodes(".//*[local-name()='FontIcon' and @Style='{StaticResource ServerPresenceIcon}']").Count -ne 3) {
        throw 'Lobby and picker must use the same system font icons for all three server states'
    }
}
$refresh = $picker.SelectSingleNode("//*[@AutomationProperties.AutomationId='E5MenuRefresh']")
$search = $picker.SelectSingleNode("//*[@AutomationProperties.AutomationId='E5MenuSearch']")
if (!$refresh -or !$search -or $refresh.ParentNode -ne $search.ParentNode -or
    $refresh.GetAttribute('Grid.Column') -ne '1' -or $search.GetAttribute('Grid.Column') -ne '2' -or
    !$refresh.ParentNode.SelectSingleNode("./*[@x:Name='Heading']", $names)) {
    throw 'Refresh and search must share the heading row, in that order'
}
if ($picker.SelectSingleNode("//*[@x:Name='Counter' or @x:Name='AddCommand' or @Grid.Row='2' or @Grid.Row='3']", $names)) {
    throw 'The server picker should end after the list'
}
if (!$windows.SelectSingleNode("//*[@x:Name='LobbyBackdrop' and @Visibility='Collapsed' and @IsHitTestVisible='False']", $names)) {
    throw 'The full-window artwork should be hidden and non-interactive on startup'
}
if ($windows.SelectSingleNode("//*[@x:Name='MpArtHost' or @x:Name='MpPreviewLayer' or @x:Name='MpBackShade']", $names)) {
    throw 'The old multiplayer artwork must not cover the shell'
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
if (($strings['zh-CN']['shellMultiplayer'], $strings['zh-CN']['shellLaunch'], $strings['zh-CN']['shellWorkshop'] -join ',') -cne '线上模式,数据,工坊') {
    throw 'Unexpected navigation labels'
}
$commands = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.MultiplayerCommands.cs"
if ($commands -match 'RepositoryPickerPanel\.Show|OpenLobbyRepository') { throw 'Server clients must not prompt for a repository' }
foreach ($lang in 'zh-CN','zh-Hant','en','ja') {
    foreach ($key in 'shellWorkshop','shellLaunch','mpgame','mpswitch','mpjoin','mpserverOffline','mpmaintenance','mpsignIn','mpticketUnavailable') {
        if ([string]::IsNullOrWhiteSpace($strings[$lang][$key])) { throw "Missing $lang label $key" }
    }
}
$keys = @($strings['zh-CN'].Keys.Where({ $_ -cmatch '^mp[a-z]' })) + 'shellMultiplayer'
$required = 'shellMultiplayer','mpnoNotice','mpchangeServer','mpsearchServers','mpallServers','mponline','mpfull','mpoffline','mpmaintenance','mppaused','mpscheduled','mpunknown','mprules','mprecheck','mpjoin','mpunsupported','mpsaveFailed','mpunavailable','mpfairPlay'
foreach ($key in $required) {
    if ($keys -cnotcontains $key) { throw "Missing command label $key" }
}
foreach ($lang in 'zh-CN','zh-Hant','en','ja') {
    foreach ($key in $keys) {
        if ([string]::IsNullOrWhiteSpace($strings[$lang][$key])) { throw "Missing $lang label $key" }
    }
}
"Multiplayer shell passed. Five public tabs, Ctrl+5, palette, back navigation, five lobby commands, $($keys.Count) keys in four languages."
