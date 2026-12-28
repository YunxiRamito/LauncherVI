# Check the launcher source before compiling, including builds outside Git.
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$src = (Get-Item -LiteralPath (Join-Path $Root 'src')).FullName

# Only existing call sites with an independent palette or a system recovery path.
# A file is never exempt from the check for *additional* dialogs.
$limits = @{
    'Shell/LauncherDialog.cs' = 1
    'Repository/LauncherRepositoryPane.Saves.cs' = 1 # COM fallback for delete confirmation
    'Settings/AiIntegrationPane.FileAccess.cs' = 1   # AiDialogPalette.Apply
    'Ai/AiChatDrawerPane.Attachments.cs' = 1
    'Ai/AiChatDrawerPane.DataMigration.cs' = 1
    'Ai/AiChatDrawerPane.DeepSettings.cs' = 1
    'Ai/AiChatDrawerPane.FileAccess.cs' = 1
    'Ai/AiChatDrawerPane.Issue.cs' = 1
    'Ai/AiChatDrawerPane.FollowUp.cs' = 3
    'Ai/AiChatDrawerPane.LocalMods.cs' = 1
    'Ai/AiChatDrawerPane.ManagedActions.cs' = 2
    'Ai/AiChatDrawerPane.Memory.cs' = 1
    'Ai/AiChatDrawerPane.Sessions.cs' = 1
    'Ai/AiChatDrawerPane.SettingsUndo.cs' = 1
}

# Preserve line numbers and ignore quotes in character literals.
$masked = { param($m) $m.Value -replace '[^\n]', ' ' }
$literals = '(?s:/\*.*?\*/)|//[^\n]*|''(?:\\.|[^''\\\n])*''|(?<raw>"{3,})(?s:.*?)\k<raw>|@\$?"(?:""|[^"])*"|"(?:\\.|[^"\\\n])*"'
$qualifier = '(?:global\s*::\s*)?(?:\w+\s*\.\s*)*'
$problems = @()
foreach ($file in Get-ChildItem -LiteralPath $src -Recurse -File) {
    if ($file.Extension -notin '.cs','.xaml') { continue }
    $path = $file.FullName.Substring($src.Length + 1).Replace('\', '/')
    $source = [IO.File]::ReadAllText($file.FullName)
    if (!$source.Contains('ContentDialog')) { continue }
    if ($file.Extension -eq '.xaml') {
        $code = [regex]::Replace($source, '(?s)<!--.*?-->|<!\[CDATA\[.*?\]\]>', $masked)
        $pattern = '<(?:[\w.-]+:)?ContentDialog(?=\s|/?>)'
    } else {
        $code = [regex]::Replace($source, $literals, $masked)
        $types = @('ContentDialog')
        foreach ($alias in [regex]::Matches($code, '\busing\s+(\w+)\s*=\s*' + $qualifier + 'ContentDialog\s*;')) {
            $types += $alias.Groups[1].Value
        }
        $type = $qualifier + '(?:' + ($types -join '|') + ')'
        # A reference array (new ContentDialog[n]) does not create a dialog.
        $pattern = "\bnew\s+$type\s*(?=[({])|\b$type\s*\??\s+\w+\s*(?:\([^;{}()]*\)\s*)?=>?\s*new\s*\("
    }
    $found = [regex]::Matches($code, $pattern)
    $limit = [int]$limits[$path]
    for ($i = 0; $i -lt $found.Count; $i++) {
        $start = $found[$i].Index
        if ($limit -gt 0) {
            # An existing exception must still use its original palette or recovery path.
            $end = if ($i + 1 -lt $found.Count) { $found[$i + 1].Index } else { $code.Length }
            $after = $code.Substring($start, $end - $start)
            $before = $code.Substring(0, $start)
            $allowed = $before -cmatch '\bdialog\s*=\s*$' -and (
                ($path -like 'Ai/*' -and $after -cmatch '\bShowAiDialogAsync\s*\(\s*dialog\s*\)') -or
                ($path -eq 'Settings/AiIntegrationPane.FileAccess.cs' -and $after -cmatch '\bAiDialogPalette\s*\.\s*Apply\s*\(\s*dialog\s*,') -or
                ($path -eq 'Shell/LauncherDialog.cs' -and $after -cmatch '\bApplyControlPalette\s*\(\s*dialog\s*\.\s*Resources\s*,') -or
                ($path -eq 'Repository/LauncherRepositoryPane.Saves.cs' -and $before -cmatch '\bcatch\s*\(\s*COMException\b[^)]*\)\s*\{[^{}]*$')
            )
            if ($allowed) { $limit--; continue }
        }
        $line = [regex]::Matches($code.Substring(0, $start), '\n').Count + 1
        $problems += "$($file.FullName)($line): error VI0001: Use LauncherDialog.Create with the launcher palette. For native scrolling forms pass useNativeTitle: true. See agent.md section 1."
    }
}
if ($problems.Count) {
    foreach ($problem in $problems) { [Console]::Error.WriteLine($problem) }
    exit 1
}
