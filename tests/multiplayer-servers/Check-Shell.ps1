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
if (($visible.'AutomationProperties.AutomationId' -join ',') -cne 'NavHome,NavLaunch,NavWorkshop,NavSettings') {
    throw 'Only the four public navigation links should be visible'
}
$shell = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.Shell.cs"
$palette = Get-Content -Raw -LiteralPath "$root/src/MainWindow/MainWindow.CommandPaletteSources.cs"
if ($shell -notmatch 'MultiplayerPageEnabled => NavMultiplayer.Visibility == Visibility.Visible' -or
    $shell -notmatch '_links = MultiplayerPageEnabled\s*\?\s*\[NavHome, NavLaunch, NavWorkshop, NavSettings, NavMultiplayer\]\s*:\s*\[NavHome, NavLaunch, NavWorkshop, NavSettings\]' -or
    $palette -notmatch 'if \(MultiplayerPageEnabled\)\s*Shortcut\("shellMultiplayer"' -or
    $shell -notmatch 'NavigateToAsync\(ShellPage page[^\{]+\{\s*if \(page == ShellPage.Multiplayer && !MultiplayerPageEnabled\) return;' -or
    $shell -notmatch 'SelectPageMark\(ShellPage page\)\s*\{\s*if \(page == ShellPage.Multiplayer && !MultiplayerPageEnabled\) return;') {
    throw 'The disabled page must not register Ctrl+5, appear in commands, preload its poster or activate'
}
$pane = $windows.SelectSingleNode("//*[@x:Name='ScaledContent']/*[@x:Name='MultiplayerPane']", $names)
if ($pane.GetAttribute('Visibility') -ne 'Collapsed') { throw 'Multiplayer should be hidden on startup' }
$commands = @{
    MpChoice = 'MpOfficial','MpExplore'
    MpLaunch = 'MultiplayerPicker','MultiplayerJoin','MultiplayerDetails','MultiplayerStatus'
    MpDirectory = 'MpRefresh','MpConnect','MpActiveRepo','MpContinue','MultiplayerRemoveServer'
    MultiplayerPane = 'MpBack'
    MpPreviewTools = 'MpPreviewToggle','MpPreviewClose'
}
foreach ($group in $commands.Keys) {
    $panel = $pane.SelectSingleNode("descendant-or-self::*[@x:Name='$group']", $names)
    if (!$panel) { throw "Missing panel $group" }
    if ($group -in 'MpLaunch','MpDirectory','MpPreviewTools' -and $panel.GetAttribute('Visibility') -ne 'Collapsed') {
        throw "$group must be hidden until chosen"
    }
    foreach ($id in $commands[$group]) {
        $buttons = $panel.SelectNodes(".//*[local-name()='Button' and @AutomationProperties.AutomationId='$id']")
        if ($buttons.Count -ne 1 -or !$buttons[0].GetAttribute('Click')) { throw "Missing command $id in $group" }
        if ($group -eq 'MpChoice') {
            foreach ($event in 'PointerEntered','PointerExited','GotFocus','LostFocus') {
                if (!$buttons[0].GetAttribute($event)) { throw "Missing $id $event feedback" }
            }
        }
    }
}
$film = $pane.SelectSingleNode(".//*[@x:Name='MpLaunch']/*[@x:Name='MpOfficialFilm']", $names)
if (!$film -or $film.GetAttribute('Visibility') -ne 'Collapsed' -or $film.GetAttribute('Opacity') -ne '0' -or
    $film.GetAttribute('IsHitTestVisible') -ne 'False' -or
    !$film.SelectSingleNode(".//*[@x:Name='MpOfficialFilmHost' and not(*)]", $names) -or
    !$film.SelectSingleNode(".//*[@x:Name='MpOfficialFilmNote']", $names)) {
    throw 'The official player must start hidden, empty and non-interactive'
}
$preview = $windows.SelectSingleNode("//*[@x:Name='MpPreviewLayer']", $names)
if (!$preview -or $preview.GetAttribute('Visibility') -ne 'Collapsed' -or
    $preview.GetAttribute('IsHitTestVisible') -ne 'False' -or
    !$preview.SelectSingleNode(".//*[@x:Name='MpPreviewHost' and not(*)]", $names) -or
    !$pane.SelectSingleNode(".//*[@x:Name='MpPreviewName' and @AutomationProperties.LiveSetting='Polite']", $names)) {
    throw 'The preview must be decorative, initially empty and announced by its controls'
}
$back = $pane.SelectSingleNode(".//*[@AutomationProperties.AutomationId='MpBack']", $names)
if ($back.GetAttribute('Background') -ne 'Transparent' -or $back.GetAttribute('VerticalAlignment') -ne 'Stretch' -or
    $back.HasAttribute('Canvas.ZIndex') -or !$back.SelectSingleNode("following-sibling::*[@x:Name='MpLaunch']", $names) -or
    !$back.SelectSingleNode("following-sibling::*[@x:Name='MpPreviewTools']", $names) -or
    $back.SelectSingleNode(".//*[local-name()='TextBlock']") -or
    !$back.SelectSingleNode(".//*[@x:Name='MpBackDirection']", $names)) {
    throw 'Expected a mirrored return strip below the account and media controls'
}
$shade = $windows.SelectSingleNode("//*[@x:Name='MpBackShade' and @Grid.RowSpan='2' and @IsHitTestVisible='False']", $names)
$arrow = $back.SelectSingleNode(".//*[@x:Name='MpBackMark']", $names)
if ($shade.GetAttribute('Opacity') -ne '0' -or !$arrow.HasAttribute('Opacity') -or
    [double]$arrow.GetAttribute('Opacity') -le 0 -or [double]$arrow.GetAttribute('Opacity') -gt 0.12) {
    throw 'The idle return strip must have no shade and only a faint arrow'
}
foreach ($event in 'PointerEntered','PointerExited','PointerCanceled','GotFocus','LostFocus') {
    if (!$back.GetAttribute($event)) { throw "Missing return strip $event feedback" }
}
$directory = $pane.SelectSingleNode(".//*[@x:Name='MpDirectory']", $names)
foreach ($id in 'MpSearch','MultiplayerAddress') {
    $fields = $directory.SelectNodes(".//*[local-name()='TextBox' and @AutomationProperties.AutomationId='$id']")
    if ($fields.Count -ne 1) { throw "Expected a single $id field" }
    $events = if ($id -eq 'MpSearch') { 'TextChanged' } else { 'KeyDown','TextChanging' }
    foreach ($event in $events) {
        if (!$fields[0].GetAttribute($event)) { throw "Missing $id $event handler" }
    }
}
if (!$directory.SelectSingleNode(".//*[@x:Name='MpProblem' and @AutomationProperties.LiveSetting='Assertive']", $names)) {
    throw 'Missing accessible inline address validation'
}
[xml]$project = Get-Content -Raw -LiteralPath "$root/LauncherVI.csproj"
$assets = $project.SelectSingleNode("//Content[@Include='Resources/Multiplayer/*.png']")
if (!$assets -or $assets.CopyToOutputDirectory -ne 'PreserveNewest' -or $assets.CopyToPublishDirectory -ne 'PreserveNewest') {
    throw 'Multiplayer poster resources must ship in build and publish outputs'
}
$art = $windows.SelectSingleNode("//*[@x:Name='MpArtHost']", $names)
$title = $windows.SelectSingleNode("//*[@x:Name='TitleBarContainer']", $names)
if (!$art -or $art.GetAttribute('Grid.RowSpan') -ne '2' -or $art.GetAttribute('IsHitTestVisible') -ne 'False' -or
    $pane.GetAttribute('Background') -ne 'Transparent' -or $art.ParentNode -ne $title.ParentNode -or
    !$title.SelectSingleNode("preceding-sibling::*[@x:Name='MpArtHost']", $names)) {
    throw 'The poster must span the shell behind the interactive title bar'
}
foreach ($asset in 'Coast.png','Coupe.png','Lettering.png','Shorelines.png','Vignettes.png','Bayside.png','Promenade.png','Motel.png','Ursa.png') {
    $path = "$root/Resources/Multiplayer/$asset"
    $stream = [IO.File]::OpenRead($path)
    try {
        $signature = [byte[]]::new(8)
        $stream.ReadExactly($signature, 0, $signature.Length)
        if ([Convert]::ToHexString($signature) -ne '89504E470D0A1A0A') { throw "Invalid PNG $asset" }
    }
    finally { $stream.Dispose() }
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
$required = @(
    'mpserver','mpjoin','mpadd','mpremove','mpdetails','mpenvironment','mpofficial','mpexplore',
    'mpselectRepo','mpstart','mpconnect','mpmanual','mpaddressHint','mpbadAddress','mpcustomName',
    'mpsearch','mpsearchEmpty','mpreset','mprefresh','mprows','mpfolder','mppopulation','mploading',
    'mpempty','mpunavailable','mpnotListed','mpcontinue','mpinspect','mpnameInvalid','mpunverified',
    'mppreview','mppauseTrailer','mpplayTrailer','mpclosePreview','mptrailerTesting','mpfairPlay'
)
foreach ($key in $required) {
    if ($keys -cnotcontains $key) { throw "Missing command label $key" }
}
foreach ($lang in 'zh-CN','zh-Hant','en','ja') {
    foreach ($key in $keys) {
        if ([string]::IsNullOrWhiteSpace($strings[$lang][$key])) { throw "Missing $lang label $key" }
    }
}
"Multiplayer shell passed. Four public tabs, multiplayer disabled, three retained views, fourteen commands, two fields, nine assets, $($keys.Count) keys in four languages."
