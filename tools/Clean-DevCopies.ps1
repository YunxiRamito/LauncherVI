#!/usr/bin/env pwsh
<#
.SYNOPSIS
    清理历史遗留的调试副本 / 临时数据目录，把 C 盘空间收回来。

.DESCRIPTION
    清什么：
      %LOCALAPPDATA%\LauncherVI-*          历史副本（每个 ~0.56 GB）
      %TEMP%\lv-*                          上一批临时副本
    不清什么（重要）：
      %LOCALAPPDATA%\LauncherVI            正式安装与用户数据（ports / logs / app …）
      %LOCALAPPDATA%\LauncherVI-devtools   现在的唯一一份调试副本（要不要留由 -IncludeDev 决定）

.PARAMETER DryRun
    只列出将删除什么和能省多少，不真删。

.PARAMETER IncludeDev
    连 LauncherVI-devtools 也一起删（不推荐，删完还得跑 Update-DevCopy.ps1 重新同步）。
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$IncludeDev
)

$ErrorActionPreference = 'Stop'
$local = $env:LOCALAPPDATA
$protected = @(
    (Join-Path $local 'LauncherVI')          # 正式安装 + 用户数据，永远不动
)

$targets = @()
$targets += Get-ChildItem $local -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'LauncherVI-*' } |
    Where-Object { $protected -notcontains $_.FullName } |
    Where-Object { $IncludeDev -or $_.Name -ne 'LauncherVI-devtools' }
$targets += Get-ChildItem $env:TEMP -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'lv-*' }

if (-not $targets) { Write-Host '没有需要清理的副本。'; return }

$total = 0
foreach ($dir in $targets) {
    $size = (Get-ChildItem $dir.FullName -Recurse -File -ErrorAction SilentlyContinue |
        Measure-Object Length -Sum).Sum
    $mb = [math]::Round($size / 1MB, 0)
    $total += $size
    if ($DryRun) {
        Write-Host ("  [dry] {0}  {1} MB" -f $dir.FullName, $mb)
        continue
    }
    try {
        Remove-Item $dir.FullName -Recurse -Force -ErrorAction Stop
        Write-Host ("  已删  {0}  {1} MB" -f $dir.FullName, $mb)
    }
    catch {
        Write-Warning ("  删除失败  {0}  {1}" -f $dir.FullName, $_.Exception.Message)
    }
}

$gb = [math]::Round($total / 1GB, 1)
if ($DryRun) { Write-Host "`n可以收回约 $gb GB（共 $($targets.Count) 个目录）" -ForegroundColor Yellow }
else { Write-Host "`n共收回约 $gb GB（$($targets.Count) 个目录）" -ForegroundColor Green }
