#!/usr/bin/env pwsh
<#
.SYNOPSIS
    一份固定位置的调试副本，把「每次测试都复制一遍完整产物」改成「一个副本 + 很小的数据目录」。

.DESCRIPTION
    为什么需要它：自包含产物一份就 0.56 GB（自带 .NET + Windows App SDK）。
    过去每次验证都在 %LOCALAPPDATA% 下新建一个 LauncherVI-xxx 副本，跑十几次就吃掉
    七八个 GB，而且没人回收。

    约定（写进 agent.md）：
      payload   %LOCALAPPDATA%\LauncherVI-devtools\app         ← 只有一份，用本脚本刷新
      data      %LOCALAPPDATA%\LauncherVI-devtools\data-<名字>  ← 每次测试一个，几百 KB

    为什么要放到 C 盘：G:\DeepSeek DSH 带 Low 完整性标签，从那里启动的进程是 Low IL，
    写不了 %LOCALAPPDATA%，会误报「安装位置受限 / 日志无法写入」。
    所以副本必须在 C 盘，但只需要一份。

.PARAMETER Source
    bin 目录，默认 bin\Debug\net8.0-windows10.0.22621.0

.PARAMETER Force
    目标已存在时也全量覆盖（默认是增量同步，只补变化的文件）
#>
[CmdletBinding()]
param(
    [string]$Source,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $Source) { $Source = Join-Path $root 'bin\Debug\net8.0-windows10.0.22621.0' }
if (-not (Test-Path $Source)) { throw "找不到构建产物：$Source（先 dotnet build）" }

$devRoot = Join-Path $env:LOCALAPPDATA 'LauncherVI-devtools'
$app = Join-Path $devRoot 'app'

Get-Process LauncherVI -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$devRoot*" } |
    Stop-Process -Force
Start-Sleep -Milliseconds 400

if ($Force -and (Test-Path $app)) { Remove-Item $app -Recurse -Force }
New-Item -ItemType Directory -Force -Path $app | Out-Null

Write-Host "同步 $Source -> $app" -ForegroundColor Cyan
$copied = 0
Get-ChildItem $Source -Recurse -File | ForEach-Object {
    $target = Join-Path $app $_.FullName.Substring($Source.Length + 1)
    $dir = Split-Path $target -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    if ((Test-Path $target) -and
        (Get-Item $target).Length -eq $_.Length -and
        (Get-Item $target).LastWriteTimeUtc -ge $_.LastWriteTimeUtc) {
        return
    }
    Copy-Item $_.FullName $target -Force
    $copied++
}

$size = [math]::Round(((Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 0)
Write-Host "完成：$copied 个文件更新；副本 $size MB（只有这一份）" -ForegroundColor Green
Write-Host ""
Write-Host "启动方式（数据目录每次都换，几十 KB）：" -ForegroundColor Cyan
Write-Host "  `$env:LAUNCHER_VI_DATA = `"$devRoot\data-test1`""
Write-Host "  `$env:LAUNCHER_APPEARANCE_DIR = `"$devRoot\data-test1`""
Write-Host "  Start-Process `"$app\LauncherVI.exe`""
