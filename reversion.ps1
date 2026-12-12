#Requires -Version 5.1
<#
.SYNOPSIS
    指定「Windows 优化工具」当前版本号（格式 x.x.xxx）。

.DESCRIPTION
    把版本号写回 WindowsPowerTools\WindowsPowerTools.csproj 的 <Version> 节点。
    build.ps1 每次构建都会把第三段（xxx）自增，本脚本用于重置 / 调整版本号，
    例如发布完 1.1.xxx 后开始新的次版本：.\reversion.ps1 1.2.000

.PARAMETER Version
    目标版本号，格式 x.x.xxx；省略时交互式提示输入。

.EXAMPLE
    .\reversion.ps1
    交互式输入版本号。

.EXAMPLE
    .\reversion.ps1 1.2.000
    直接指定版本号。
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Version
)

$ErrorActionPreference = 'Stop'

$AppProj = Join-Path $PSScriptRoot 'WindowsPowerTools\WindowsPowerTools.csproj'

if (-not (Test-Path $AppProj)) {
    throw "未找到应用项目：$AppProj"
}

if (-not $Version) {
    $Version = Read-Host '请输入版本号（格式 x.x.xxx，例如 1.2.000）'
}

$Version = $Version.Trim()
if ($Version -notmatch '^\d+\.\d+\.\d{1,3}$') {
    throw "版本号格式不正确：$Version（应为 x.x.xxx，例如 1.2.000）"
}

# 统一补足三位，保证版本号始终是 x.x.xxx
$parts = $Version.Split('.')
$normalized = '{0}.{1}.{2:D3}' -f [int]$parts[0], [int]$parts[1], [int]$parts[2]

# 保留原文件的 BOM 状态，避免整文件 diff
$bytes = [System.IO.File]::ReadAllBytes($AppProj)
$hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF

$content = [System.IO.File]::ReadAllText($AppProj)
$pattern = '<Version>([^<]*)</Version>'
if ($content -notmatch $pattern) {
    throw "在项目文件中找不到 <Version> 节点：$AppProj"
}

$previous = $Matches[1]
$updated = [regex]::Replace($content, $pattern, "<Version>$normalized</Version>", 1)
[System.IO.File]::WriteAllText($AppProj, $updated, (New-Object System.Text.UTF8Encoding($hasBom)))

Write-Host "版本号已更新：$previous -> $normalized" -ForegroundColor Green
