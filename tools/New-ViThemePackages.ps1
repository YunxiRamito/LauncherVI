param([string]$SourceRoot = 'G:\DeepSeek DSH\DSH Works\Project\GTA Start Screen',[string]$OutputRoot = (Join-Path $PSScriptRoot '..\.build-state\theme-packages'))
$ErrorActionPreference='Stop'; $SourceRoot=[IO.Path]::GetFullPath($SourceRoot); $OutputRoot=[IO.Path]::GetFullPath($OutputRoot); New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$themes=@(
 @{Id='iv-classic';Name='GTA IV';Source='IV';Variant='iv';ColorId='liberty-city-yellow';Accent='#F4CB7D';Layout='IV'},
 @{Id='v-classic';Name='GTA V';Source='V';Variant='v';ColorId='los-santos-green';Accent='#39C5BB';Layout='V'},
 @{Id='v-legacy-classic';Name='GTA V Legacy';Source='V_Legacy';Variant='v-legacy';ColorId='los-santos-green';Accent='#39C5BB';Layout='V'},
 @{Id='v-new-classic';Name='GTA V Enhanced';Source='VNew';Variant='v-new';ColorId='los-santos-green';Accent='#39C5BB';Layout='V'},
 @{Id='ol-classic';Name='GTA Online';Source='OL';Variant='ol';ColorId='los-santos-green';Accent='#39C5BB';Layout='V'},
 @{Id='vi-classic';Name='GTA VI';Source='VI';Variant='vi';ColorId='vice-city-pink';Accent='#F4A1C0';Layout='VI'})
# Legacy, Enhanced and Online share the V layout and its sound profile.
$profiles = @{
    IV = @{Id='gta-iv';Label='GTA IV UI sounds';Prefix='GTAIV'}
    V  = @{Id='gta-v';Label='GTA V UI sounds';Prefix='GTAV'}
    VI = @{Id='gta-vi';Label='GTA VI UI sounds';Prefix='GTAVI'}
}
$soundMap=@(
  @{Id='back';Suffix=([string][char]0x8FD4+[char]0x56DE)},
  @{Id='progress';Suffix=([string][char]0x8FDB+[char]0x5EA6)},
  @{Id='toggle';Suffix=([string][char]0x5F00+[char]0x5173)},
  @{Id='select';Suffix=([string][char]0x9009+[char]0x62E9)},
  @{Id='selected';Suffix=([string][char]0x9009+[char]0x4E2D)})
function Copy-Tree($a,$b){if(!(Test-Path -LiteralPath $a)){throw "Missing source: $a"};New-Item -ItemType Directory -Force -Path $b|Out-Null;Copy-Item -Path (Join-Path $a '*') -Destination $b -Recurse -Force}
function Files($r){$root=(Resolve-Path -LiteralPath $r).Path.TrimEnd([IO.Path]::DirectorySeparatorChar); @(Get-ChildItem -LiteralPath $r -Recurse -File|ForEach-Object{($_.FullName.Substring($root.Length+1) -replace [regex]::Escape([IO.Path]::DirectorySeparatorChar),'/')}|Sort-Object)}
function Write-ViThemeArchive($root, $destination) {
    $rootPath = (Resolve-Path -LiteralPath $root).Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
    $stream = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File | Sort-Object FullName) {
            $relativePath = $file.FullName.Substring($rootPath.Length + 1).Replace([IO.Path]::DirectorySeparatorChar, [char]'/')
            if ($relativePath.Contains('\')) {
                throw "Theme archive path contains a Windows separator: $relativePath"
            }

            $entry = $archive.CreateEntry($relativePath, [IO.Compression.CompressionLevel]::Optimal)
            $sourceStream = [IO.File]::OpenRead($file.FullName)
            try {
                $entryStream = $entry.Open()
                try { $sourceStream.CopyTo($entryStream) }
                finally { $entryStream.Dispose() }
            }
            finally {
                $sourceStream.Dispose()
            }
        }
    }
    finally {
        try { if ($null -ne $archive) { $archive.Dispose() } }
        finally { $stream.Dispose() }
    }

    $verifyStream = [IO.File]::OpenRead($destination)
    try {
        $verifyArchive = [IO.Compression.ZipArchive]::new($verifyStream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            if ($null -eq $verifyArchive.GetEntry('theme.json')) {
                throw 'Theme archive is missing its root theme.json.'
            }
            foreach ($entry in $verifyArchive.Entries) {
                if ($entry.FullName.Contains('\')) {
                    throw "Theme archive contains an invalid entry path: $($entry.FullName)"
                }
            }
        }
        finally {
            $verifyArchive.Dispose()
        }
    }
    finally {
        $verifyStream.Dispose()
    }
}

function Remove-ThemeWorkDirectory($work) {
    $item = Get-Item -LiteralPath $work -Force
    $outputDirectory = (Get-Item -LiteralPath $OutputRoot -Force).FullName
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ![string]::Equals($item.Parent.FullName, $outputDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unsafe theme work directory: $work"
    }
    Remove-Item -LiteralPath $item.FullName -Recurse -Force
}

foreach ($theme in $themes) {
    $work = Join-Path $OutputRoot ('.work-' + $theme.Id)
    $package = Join-Path $OutputRoot ($theme.Name + '.vitheme')
    if (Test-Path -LiteralPath $work) { Remove-ThemeWorkDirectory $work }
    if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
    New-Item -ItemType Directory -Force -Path $work | Out-Null

    $mediaSource = Join-Path $SourceRoot (Join-Path $theme.Source 'site\media')
    Copy-Tree $mediaSource (Join-Path $work 'media')
    $introVideo = $null
    $introAudio = $null
    $gameAudio = @()
    switch ($theme.Variant) {
        'iv' {
            $introAudio = 'media/audio/logos.mp3'
            $gameAudio = @('media/audio/loading.mp3')
        }
        'vi' {
            $introVideo = 'media/intro-boot.mp4'
            $gameAudio = @('media/bgm-a.opus', 'media/bgm-b.opus', 'media/bgm-c.opus', 'media/bgm-d.opus')
        }
        default {
            $introVideo = 'media/intro-rockstar.mp4'
            $gameAudio = @('media/td-loading-music.mp3')
        }
    }
    $playbackFiles = @((@($introVideo, $introAudio) + $gameAudio) | Where-Object { $_ })
    $playbackFileSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $playbackFiles) {
        if (!$playbackFileSet.Add($file)) {
            throw "Playback resource is assigned to more than one manifest field: $file"
        }
        if (!(Test-Path -LiteralPath (Join-Path $work $file) -PathType Leaf)) {
            throw "Missing $($theme.Variant) playback resource: $file"
        }
    }
    $sounds = Join-Path $SourceRoot 'Sounds'
    $buttonSounds = @()
    $profile = $profiles[$theme.Layout]
    if (!$profile) { throw "Missing sound profile for theme: $($theme.Id)" }
    foreach ($sound in $soundMap) {
        $name = $profile.Prefix + '-' + $sound.Suffix + '.wav'
        $source = Join-Path $sounds $name
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing mapped sound: $name" }
        $destination = Join-Path $work ('sounds\' + $name)
        New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination -Force
        $buttonSounds += [ordered]@{ profileId=$profile.Id; profileLabel=$profile.Label; id=$sound.Id; label=$sound.Id; file=('sounds/' + $name) }
    }

    $viSounds = Join-Path $SourceRoot 'VI\ui-sounds'
    if ($theme.Variant -eq 'vi' -and (Test-Path -LiteralPath $viSounds)) {
        $viDestination = Join-Path $work 'sounds\vi'
        New-Item -ItemType Directory -Force -Path $viDestination | Out-Null
        foreach ($sourceFile in Get-ChildItem -LiteralPath $viSounds -File -Filter '*.wav' | Sort-Object Name) {
            Copy-Item -LiteralPath $sourceFile.FullName -Destination (Join-Path $viDestination $sourceFile.Name) -Force
            $buttonSounds += [ordered]@{
                profileId='gta-vi'; profileLabel='GTA VI UI sounds'
                id=('vi-' + (($sourceFile.BaseName.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-')))
                label=$sourceFile.BaseName; file=('sounds/vi/' + $sourceFile.Name)
            }
        }
    }

    $optionalFiles = @(Files $work | Where-Object {
        -not $playbackFileSet.Contains($_) -and -not $_.StartsWith('sounds/', [StringComparison]::OrdinalIgnoreCase)
    })
    $manifest = [ordered]@{
        schemaVersion=1; id=$theme.Id; displayName=$theme.Name; gameVariant=$theme.Variant
        danmakuColorId=$theme.ColorId; danmakuAccent=$theme.Accent; loadingTextLayout=$theme.Layout
        frameDurationMilliseconds=33; launcherIntroFrames=@(); gameLaunchIntroFrames=@()
        gameLaunchLoopFrames=@(); optionalFiles=$optionalFiles; buttonSounds=$buttonSounds
        gameLaunchAudioTracks=$gameAudio
    }
    if ($introVideo) { $manifest['launcherIntroVideo'] = $introVideo }
    if ($introAudio) { $manifest['launcherIntroAudio'] = $introAudio }
    $manifestJson = $manifest | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText((Join-Path $work 'theme.json'), $manifestJson, (New-Object System.Text.UTF8Encoding($false)))

    $temporaryArchive = $package + '.zip'
    if (Test-Path -LiteralPath $temporaryArchive) { Remove-Item -LiteralPath $temporaryArchive -Force }
    Write-ViThemeArchive $work $temporaryArchive
    Move-Item -LiteralPath $temporaryArchive -Destination $package
    Write-Output ("{0}`t{1} files`t{2:N0} bytes" -f $package, (Get-ChildItem -LiteralPath $work -Recurse -File).Count, (Get-Item -LiteralPath $package).Length)
    Remove-ThemeWorkDirectory $work
}
