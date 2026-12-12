#Requires -Version 5.1
<#
.SYNOPSIS
    WindowsPowerTools 一键编译 + 打包脚本。

.DESCRIPTION
    版本号格式为 x.x.xxx：每次运行本脚本都会把第三段（xxx）自增，并写回项目文件，
    exe 与安装包共用该版本号；需要重置 / 指定版本号时运行 reversion.ps1。

    两种构建模式：

    Debug   —— 只发布免安装独立 exe，不签名、不压缩、不打安装包（本机调试用）。

    Release —— 完整发布流程：
               1) dist\exe             免安装独立 exe（自包含运行时，解压即用）
                                       （发布后精简：删除多余语言资源、符号、调试产物与空目录）
               2) 签名 dist\exe 下的 exe / dll（逐文件签名，单个文件失败最多重试 3 次）
               3) dist\*.7z            免安装版压缩包（7z 格式 / 9 级压缩 / LZMA2）
               4) dist\installer        Inno Setup 安装包
               5) 签名安装包

.PARAMETER Configuration
    打包模式：Debug 或 Release，默认 Release。Debug 只生成免安装 exe 且不压缩。
    注意：无论哪种模式，编译本身一律使用 Release 配置（不会产出 Debug 版程序）。

.PARAMETER Platform
    目标平台，x64 / x86 / ARM64，默认 x64。

.PARAMETER OutputDir
    产物输出目录，默认 dist。

.PARAMETER SkipExe
    跳过免安装独立 exe 的发布。

.PARAMETER SkipPack
    跳过 7z 压缩（仅 Release 有效）。

.PARAMETER SkipInstaller
    跳过 Inno Setup 安装包（仅 Release 有效）。

.PARAMETER SkipSign
    跳过签名（仅 Release 有效）。C:\Users\Administrator\Documents\Virtual Machines\macOS 26\macOS 26.vmdk

.PARAMETER CertPath
    代码签名 pfx 证书路径。

.PARAMETER CertPassword
    pfx 证书密码。

.PARAMETER Clean
    构建前清理 bin / obj / 产物目录。

.PARAMETER InnoSetupPath
    ISCC.exe 路径；默认自动探测已安装的 Inno Setup。

.EXAMPLE
    .\build.ps1
    Release / x64 完整构建：发布 exe、签名、7z 压缩、编译并签名安装包。

.EXAMPLE
    .\build.ps1 -Configuration Debug
    Debug 构建：只发布免安装 exe，不压缩。

.EXAMPLE
    .\build.ps1 -Clean
    先清理，再完整构建。
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [ValidateSet('x64', 'x86', 'ARM64')]
    [string]$Platform = 'x64',

    [string]$OutputDir = 'dist',

    [switch]$SkipExe,

    [switch]$SkipPack,

    [switch]$SkipInstaller,

    [switch]$SkipSign,

    [string]$CertPath = 'C:\Users\Administrator\Desktop\Cert\BytesThrong Cert.pfx',

    [string]$CertPassword = 'pwd',

    [switch]$Clean,

    [string]$InnoSetupPath
)

$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------
# 基础路径
# ------------------------------------------------------------------
$Root             = $PSScriptRoot
$AppProj          = Join-Path $Root 'WindowsPowerTools\WindowsPowerTools.csproj'
$AppProjDir       = Split-Path $AppProj -Parent
$IssFile          = Join-Path $Root 'WindowsPowerTools.iss'
$OutRoot          = Join-Path $Root $OutputDir
$ExeOutDir        = Join-Path $OutRoot 'exe'
$InstallerOutDir  = Join-Path $OutRoot 'installer'
$Rid              = 'win-' + $Platform.ToLowerInvariant()

# Debug 打包模式：只生成免安装 exe，不签名 / 不压缩 / 不打安装包
# （编译配置仍固定为 Release）
$IsDebug = ($Configuration -eq 'Debug')
$DoExe       = -not $SkipExe
$DoSign      = -not $IsDebug -and -not $SkipSign
$DoPack      = -not $IsDebug -and -not $SkipPack
$DoInstaller = -not $IsDebug -and -not $SkipInstaller

# 代码签名时间戳服务器（RFC 3161，配合 /td SHA256）
$TimestampUrl = 'http://timestamp.digicert.com'

$script:Timer = [System.Diagnostics.Stopwatch]::StartNew()

# ------------------------------------------------------------------
# 输出辅助
# ------------------------------------------------------------------
function Write-Step([string]$Message) {
    Write-Host ''
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Write-Info([string]$Message) {
    Write-Host "    $Message" -ForegroundColor Gray
}

function Write-Ok([string]$Message) {
    Write-Host "    [OK] $Message" -ForegroundColor Green
}

# ------------------------------------------------------------------
# 工具定位
# ------------------------------------------------------------------
function Get-DotnetPath {
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $default = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path $default) { return $default }
    return $null
}

function Get-IsccPath {
    param([string]$Override)

    if ($Override) {
        if (Test-Path $Override) { return $Override }
        throw "指定的 ISCC.exe 不存在：$Override"
    }

    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $globs = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup*\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup*\ISCC.exe')
    )
    foreach ($g in $globs) {
        $hit = Get-ChildItem $g -ErrorAction SilentlyContinue |
            Sort-Object { [int]($_.Directory.Name -replace '\D', '') } -Descending |
            Select-Object -First 1
        if ($hit) { return $hit.FullName }
    }
    return $null
}

function Get-SevenZipPath {
    $cmd = Get-Command 7z.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    foreach ($p in @(
            (Join-Path $env:ProgramFiles '7-Zip\7z.exe'),
            (Join-Path ${env:ProgramFiles(x86)} '7-Zip\7z.exe'))) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

function Get-SignToolPath {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $binRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path $binRoot)) { return $null }

    $sdkDir = Get-ChildItem $binRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
    if (-not $sdkDir) { return $null }

    foreach ($arch in @('x64', $Platform.ToLowerInvariant())) {
        $exe = Join-Path $sdkDir.FullName "$arch\signtool.exe"
        if (Test-Path $exe) { return $exe }
    }
    return $null
}

function Get-AppVersion {
    # 项目文件是 UTF-8 无 BOM，Windows PowerShell 的 Get-Content 会按 ANSI 解码，这里直接用 .NET 读取
    $xml = [xml][System.IO.File]::ReadAllText($AppProj)
    $version = @($xml.Project.PropertyGroup.Version) |
        Where-Object { $_ } |
        Select-Object -First 1
    if (-not $version) { return '1.0.000' }
    return ([string]$version).Trim()
}

# 把版本号写回项目文件（保留原文件的 BOM 状态，避免整文件 diff）
function Set-AppVersion([string]$Version) {
    $bytes = [System.IO.File]::ReadAllBytes($AppProj)
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF

    $content = [System.IO.File]::ReadAllText($AppProj)
    $pattern = '<Version>[^<]*</Version>'
    if ($content -notmatch $pattern) {
        throw "在项目文件中找不到 <Version> 节点：$AppProj"
    }

    $updated = [regex]::Replace($content, $pattern, "<Version>$Version</Version>", 1)
    [System.IO.File]::WriteAllText($AppProj, $updated, (New-Object System.Text.UTF8Encoding($hasBom)))
}

# 版本号 x.x.xxx 的第三段加一，并保持三位（如 1.1.009 -> 1.1.010）
function Get-NextAppVersion([string]$Version) {
    $match = [regex]::Match($Version, '^(\d+)\.(\d+)\.(\d{1,4})$')
    if (-not $match.Success) {
        throw "版本号格式不正确：$Version（应为 x.x.xxx，可运行 reversion.ps1 重新指定）"
    }

    $major = [int]$match.Groups[1].Value
    $minor = [int]$match.Groups[2].Value
    $patch = [int]$match.Groups[3].Value + 1

    if ($patch -gt 999) {
        throw "修订号已达上限 999：$Version（请运行 reversion.ps1 提升次版本号，例如 $major.$($minor + 1).000）"
    }

    return '{0}.{1}.{2:D3}' -f $major, $minor, $patch
}

function Get-MSBuildPath {
    # 原生 DLL 只能用 VS 自带的 MSBuild 编译（dotnet build 不带 VC 工具链）
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $found = & $vswhere -products * -requires Microsoft.Component.MSBuild `
            -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1
        if ($found) {
            $found = ([string]$found).Trim()
            if (Test-Path $found) { return $found }
        }
    }

    $cmd = Get-Command MSBuild.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Invoke-Tool {
    param(
        [Parameter(Mandatory)][string]$Exe,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    Write-Info "$Exe $($Arguments -join ' ')"
    & $Exe @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "命令执行失败（退出码 $LASTEXITCODE）：$Exe"
    }
}

# ------------------------------------------------------------------
# 删除辅助：文件被占用时自动结束占用进程
# ------------------------------------------------------------------
if (-not ('RestartManagerApi' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

// 通过 Windows Restart Manager 找出正在占用指定文件的进程
public static class RestartManagerApi
{
    private const int ErrorMoreData = 234;
    private const int MaxAppName = 255;
    private const int MaxServiceName = 63;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public int ProcessId;
        public FileTime StartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxAppName + 1)]
        public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxServiceName + 1)]
        public string ServiceName;
        public int ApplicationType;
        public uint AppStatus;
        public uint SessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int flags, string key);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint sessionHandle, uint fileCount, string[] files,
        uint applicationCount, UniqueProcess[] applications,
        uint serviceCount, string[] services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint sessionHandle, out uint needed, ref uint count,
        [In, Out] ProcessInfo[] infos, ref uint rebootReasons);

    public static int[] GetLockingProcessIds(string[] files)
    {
        if (files == null || files.Length == 0)
        {
            return new int[0];
        }

        uint session;
        if (RmStartSession(out session, 0, Guid.NewGuid().ToString("N")) != 0)
        {
            return new int[0];
        }

        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0)
            {
                return new int[0];
            }

            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            int result = RmGetList(session, out needed, ref count, null, ref reasons);
            if (result != ErrorMoreData || needed == 0)
            {
                return new int[0];
            }

            ProcessInfo[] infos = new ProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out needed, ref count, infos, ref reasons) != 0)
            {
                return new int[0];
            }

            int[] ids = new int[count];
            for (int i = 0; i < count; i++)
            {
                ids[i] = infos[i].Process.ProcessId;
            }
            return ids;
        }
        finally
        {
            RmEndSession(session);
        }
    }
}
'@
}

# 不允许被强制结束的关键进程（保护系统与桌面外壳）
$script:ProtectedProcessNames = @(
    'System', 'Idle', 'Registry', 'Memory Compression',
    'csrss', 'wininit', 'winlogon', 'services', 'lsass', 'smss',
    'svchost', 'dwm', 'explorer', 'fontdrvhost', 'MsMpEng', 'SecurityHealthService'
)

function Get-LockingProcessIds {
    param([Parameter(Mandatory)][string]$Path)

    $ids = New-Object 'System.Collections.Generic.HashSet[int]'
    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')

    # 1) 可执行文件位于目标路径下的进程（运行中的调试版 / 发布版程序）
    foreach ($proc in Get-Process -ErrorAction SilentlyContinue) {
        try {
            $exe = $proc.Path
            if (-not $exe) { continue }

            $exeFull = [System.IO.Path]::GetFullPath($exe)
            if ($exeFull.Equals($full, [StringComparison]::OrdinalIgnoreCase) -or
                $exeFull.StartsWith($full + '\', [StringComparison]::OrdinalIgnoreCase)) {
                [void]$ids.Add($proc.Id)
            }
        }
        catch {
            # 受保护进程读不到 Path，直接忽略
        }
    }

    # 2) 用 Restart Manager 精确定位锁定文件的进程
    try {
        $files = if (Test-Path -LiteralPath $Path -PathType Leaf) {
            @([System.IO.Path]::GetFullPath($Path))
        }
        else {
            @(Get-ChildItem -LiteralPath $Path -Recurse -File -Force -ErrorAction SilentlyContinue |
                Select-Object -First 4000 -ExpandProperty FullName)
        }

        if ($files.Count -gt 0) {
            foreach ($procId in [RestartManagerApi]::GetLockingProcessIds($files)) {
                if ($procId -gt 0) { [void]$ids.Add([int]$procId) }
            }
        }
    }
    catch {
        # Restart Manager 不可用时仅按可执行文件路径判断
    }

    return @($ids)
}

# 结束占用目标路径的进程，返回是否结束了至少一个进程
function Stop-LockingProcesses {
    param([Parameter(Mandatory)][string]$Path)

    $killed = $false

    foreach ($procId in @(Get-LockingProcessIds -Path $Path)) {
        $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
        if (-not $proc) { continue }
        if ($proc.Id -eq $PID) { continue }

        if ($script:ProtectedProcessNames -contains $proc.ProcessName) {
            Write-Info "跳过关键进程：$($proc.ProcessName) (PID $($proc.Id))"
            continue
        }

        try {
            Write-Info "结束占用进程：$($proc.ProcessName) (PID $($proc.Id))"
            Stop-Process -Id $proc.Id -Force -ErrorAction Stop
            $killed = $true
        }
        catch {
            Write-Info "无法结束进程 $($proc.ProcessName)：$($_.Exception.Message)"
        }
    }

    return $killed
}

# 结束所有可执行文件位于指定目录下的进程（删除 / 覆盖运行中的文件会让旧进程崩溃）
function Stop-ProcessesUnderPath {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return }

    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $stopped = 0

    foreach ($proc in Get-Process -ErrorAction SilentlyContinue) {
        if ($proc.Id -eq $PID) { continue }

        try {
            $exe = $proc.Path
            if (-not $exe) { continue }

            $exeFull = [System.IO.Path]::GetFullPath($exe)
            if (-not ($exeFull.Equals($full, [StringComparison]::OrdinalIgnoreCase) -or
                      $exeFull.StartsWith($full + '\', [StringComparison]::OrdinalIgnoreCase))) {
                continue
            }

            Write-Info "结束运行中的程序：$($proc.ProcessName) (PID $($proc.Id))"
            Stop-Process -Id $proc.Id -Force -ErrorAction Stop
            $stopped++
        }
        catch {
            # 权限不足或进程刚好退出：交给删除失败逻辑重试
        }
    }

    if ($stopped -gt 0) {
        Write-Ok "已结束 $stopped 个从目标目录运行的进程"
        # 等待进程退出、文件句柄释放
        Start-Sleep -Milliseconds 800
    }
}

# 删除文件 / 目录；先结束目标目录下的运行进程，失败时再按占用重试
function Remove-PathWithKill {
    param(
        [Parameter(Mandatory)][string]$Path,
        [int]$MaxAttempts = 3
    )

    if (-not (Test-Path -LiteralPath $Path)) { return }

    # 旧实例带着被删除 / 覆盖的 DLL、XAML 资源继续运行会触发 0xc000027b（stowed exception）崩溃，
    # 所以必须在删除前主动结束它，而不是等删除失败后再处理。
    Stop-ProcessesUnderPath -Path $Path

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            if ($attempt -eq $MaxAttempts) { throw }

            Write-Info "删除失败，尝试结束占用进程：$Path"
            $killed = Stop-LockingProcesses -Path $Path

            if ($killed) {
                Start-Sleep -Milliseconds 800
            }
            else {
                Start-Sleep -Milliseconds 400
            }
        }
    }
}

# ------------------------------------------------------------------
# 清理
# ------------------------------------------------------------------
function Invoke-Clean {
    Write-Step '清理 bin / obj / 产物目录'
    foreach ($dir in @(
            (Join-Path $AppProjDir 'bin'),
            (Join-Path $AppProjDir 'obj'),
            (Join-Path $Root 'AntiCapture\obj'),
            $OutRoot)) {
        if (Test-Path $dir) {
            Remove-PathWithKill -Path $dir
            Write-Info "已删除 $dir"
        }
    }
    Write-Ok '清理完成'
}

# ------------------------------------------------------------------
# 原生 DLL（窗口反捕获的注入模块）
# ------------------------------------------------------------------
function Invoke-NativeBuild {
    param(
        [Parameter(Mandatory)][string]$MSBuildPath,
        [Parameter(Mandatory)][string]$Platform
    )

    Write-Step "编译原生 DLL（AntiCapture | $Platform）"

    $nativeProj = Join-Path $Root 'AntiCapture\AntiCapture.vcxproj'
    if (-not (Test-Path $nativeProj)) { throw "未找到原生项目：$nativeProj" }

    # vcxproj 的平台名与 .NET 不同：x86 对应 Win32
    $nativePlatform = if ($Platform -eq 'x86') { 'Win32' } else { $Platform }

    Invoke-Tool -Exe $MSBuildPath -Arguments @(
        $nativeProj,
        '/p:Configuration=Release',
        "/p:Platform=$nativePlatform",
        '/m',
        '/nologo',
        '/v:minimal'
    )

    # 产物输出到 src\libs\，会被 csproj 的 Content 一并复制到发布目录
    $dll = Join-Path $Root 'src\libs\AntiCapture.dll'
    if (-not (Test-Path $dll)) { throw "未生成 AntiCapture.dll：$dll" }
    Write-Ok "已生成 $dll"
}

# ------------------------------------------------------------------
# 内核驱动
# ------------------------------------------------------------------
function Invoke-DriverBuild {
    param(
        [Parameter(Mandatory)][string]$MSBuildPath,
        [Parameter(Mandatory)][string]$Platform
    )

    Write-Step "编译内核驱动（WindowsPowerToolsDriver | Release | $Platform）"

    $driverProj = Join-Path $Root 'WindowsPowerToolsDriver\WindowsPowerToolsDriver.vcxproj'
    if (-not (Test-Path $driverProj)) { throw "未找到驱动项目：$driverProj" }

    Invoke-Tool -Exe $MSBuildPath -Arguments @(
        $driverProj,
        '/p:Configuration=Release',
        "/p:Platform=$Platform",
        '/m',
        '/nologo',
        '/v:minimal'
    )

    # 发布时由 csproj 的 Content 从该路径复制到 dist\exe\driver
    $sys = Join-Path $Root "WindowsPowerToolsDriver\bin\$Platform\Release\WindowsPowerToolsDriver.sys"
    if (-not (Test-Path $sys)) { throw "未生成驱动：$sys" }
    Write-Ok "已生成 $sys"
}

# ------------------------------------------------------------------
# 免安装 exe 发布
# ------------------------------------------------------------------
function Invoke-ExePublish {
    param([string]$DotnetPath)

    Write-Step "发布免安装独立 exe（编译配置：Release | $Rid）"

    # 内核服务运行时会锁住 dist\exe\driver\WindowsPowerToolsDriver.sys，先停止再清理产物
    foreach ($serviceName in @('WindowsPowerToolsDriver', 'WindowsPowerToolsFilter')) {
        $driverService = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        if (-not $driverService -or $driverService.Status -eq 'Stopped') { continue }

        Write-Host "    停止内核服务 $serviceName（解除驱动文件占用）"
        & sc.exe stop $serviceName | Out-Null
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 300
            $driverService.Refresh()
            if ($driverService.Status -eq 'Stopped') { break }
        }
    }

    if (Test-Path $ExeOutDir) { Remove-PathWithKill -Path $ExeOutDir }

    # 编译一律使用 Release；-Configuration Debug 只影响后续是否签名 / 压缩 / 打安装包
    $arguments = @(
        'publish', $AppProj,
        '-c', 'Release',
        '-r', $Rid,
        "-p:Platform=$Platform",
        '-p:SelfContained=true',
        '-p:WindowsPackageType=None',
        '-p:WindowsAppSDKSelfContained=true',
        '-p:PublishTrimmed=false',
        '-p:PublishReadyToRun=false',
        '-p:GenerateAppxPackageOnBuild=false',
        '--no-restore',
        '-o', $ExeOutDir
    )

    Invoke-Tool -Exe $DotnetPath -Arguments $arguments

    $exe = Join-Path $ExeOutDir 'WindowsPowerTools.exe'
    if (-not (Test-Path $exe)) {
        throw "未找到可执行文件：$exe"
    }

    Write-Ok "已生成 $exe"
    return $exe
}

# ------------------------------------------------------------------
# 精简发布产物
# ------------------------------------------------------------------
function Invoke-TrimOutput {
    param(
        [Parameter(Mandatory)][string]$TargetDir,
        # 语言资源目录只保留这些（其余全部删除）
        [string[]]$KeepLanguages = @('zh-CN')
    )

    Write-Step '精简发布产物（语言资源 / 符号 / 敏感文件）'

    $removed = 0

    # 1) 语言资源目录（de-DE、ja-JP、fr-FR ...）。目录名形如 RFC 5646 语言标签，
    #    可据此与 Microsoft.UI.Xaml、NpuDetect 之类的功能目录区分，避免误删。
    $langPattern = '^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})+$'
    Get-ChildItem $TargetDir -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match $langPattern -and $KeepLanguages -notcontains $_.Name } |
        ForEach-Object {
            Remove-Item $_.FullName -Recurse -Force
            $removed++
        }

    # 2) 不该随程序分发的文件：
    #    调试符号 / 编译中间产物 / 文档注释 / 导入库、
    #    运行期诊断日志（含本机路径）、崩溃转储、证书私钥、
    #    以及调试 / 旧版本残留的配置文件
    $dropPatterns = @(
        '*.pdb',                              # 调试符号，含源码绝对路径
        '*.dbg', '*.ilk', '*.ipdb', '*.iobj', # 其他调试中间文件
        '*.lib', '*.exp', '*.map',            # 链接期中间产物
        '*.xml',                              # 程序集 XML 文档注释（运行时用不到）
        '*.json',                             # 各类 JSON 配置（workloads / 运行时清单等，运行时用不到）
        '*.log',                              # 运行日志（app.log）
        '*.dmp',                              # 崩溃转储
        '*.pfx', '*.snk', '*.cer', '*.key',   # 证书 / 私钥
        'settings.cfg', 'WPT.Settings.Json',  # 旧版本 / 本机运行残留的配置
        'createdump.exe',                     # .NET 运行时诊断工具
        # NPU / 本地 AI 推理组件：程序只通过 DeepSeek HTTP 接口使用 AI，完全不需要
        'DirectML.dll',
        'onnxruntime*.dll',
        'Microsoft.ML.OnnxRuntime.dll',
        'Microsoft.Windows.AI.*.dll',
        'NPUDetect.dll'
    )
    foreach ($pattern in $dropPatterns) {
        Get-ChildItem $TargetDir -Recurse -File -Filter $pattern -ErrorAction SilentlyContinue |
            ForEach-Object {
                Remove-Item $_.FullName -Force
                $removed++
            }
    }

    # 3) 不删除任何 DLL：WinAppSDK 的很多组件（AI、Workloads、WebView2、通知、Windows App Runtime
    #    内部投影等）看似无用，却会被 WinUI 3 的启动 / 输入 / XAML 初始化隐式加载，
    #    删掉会出现“进程在但没界面”或“黑屏卡死”，因此一律保留。

    # 4) 清理因上面的删除而变空的目录，避免产物里出现空壳文件夹
    do {
        $emptyDirs = @(Get-ChildItem $TargetDir -Recurse -Directory -ErrorAction SilentlyContinue |
            Where-Object { -not (Get-ChildItem $_.FullName -Force -ErrorAction SilentlyContinue) })
        foreach ($dir in $emptyDirs) {
            Remove-Item $dir.FullName -Recurse -Force
            $removed++
        }
    } while ($emptyDirs.Count -gt 0)

    Write-Ok "已精简 $removed 项（保留语言：$($KeepLanguages -join ', ')）"
}

# ------------------------------------------------------------------
# 代码签名
# ------------------------------------------------------------------
function Invoke-Sign {
    param(
        [Parameter(Mandatory)][string]$SignToolPath,
        [Parameter(Mandatory)][string[]]$Files,
        [string]$Label = '文件',
        # 首次失败后最多重试 3 次（含首次共 4 次尝试）
        [int]$MaxAttempts = 4
    )

    Write-Step "签名 $Label（共 $($Files.Count) 个文件，失败自动重试，单个最多重试 $($MaxAttempts - 1) 次）"

    $signed = 0
    $skipped = 0
    $index = 0
    # 签名失败（不支持签名的文件）不算错误，临时放宽错误策略避免中断
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    try {
        # 逐文件签名：某个文件失败时单独重试，不影响其他文件；
        # 同时加 RFC3161 时间戳（/tr + /td），保证签名长期有效。
        foreach ($file in $Files) {
            $index++
            $name = Split-Path $file -Leaf
            $ok = $false

            for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
                & $SignToolPath sign /fd SHA256 /td SHA256 /tr $TimestampUrl `
                    /f $CertPath /p $CertPassword $file 2>&1 | Out-Null

                if ($LASTEXITCODE -eq 0) {
                    $ok = $true
                    break
                }

                if ($attempt -lt $MaxAttempts) {
                    Write-Info "签名失败，重试 $attempt/$($MaxAttempts - 1)：$name"
                    Start-Sleep -Milliseconds 300
                }
            }

            if ($ok) {
                $signed++
            }
            else {
                $skipped++
                Write-Info "跳过（无法签名）：$name"
            }

            if ($index % 20 -eq 0 -or $index -eq $Files.Count) {
                Write-Info "已处理 $index / $($Files.Count)"
            }
        }
    }
    finally {
        $ErrorActionPreference = $prevEap
    }

    Write-Ok "签名完成：成功 $signed 个，跳过 $skipped 个（无法签名）"
}

# ------------------------------------------------------------------
# 7z 压缩免安装版
# ------------------------------------------------------------------
function Invoke-7zPack {
    param(
        [Parameter(Mandatory)][string]$SevenZipPath,
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$ArchivePath
    )

    Write-Step '7z 压缩免安装版（7z 格式 / 9 级压缩 / LZMA2）'

    $archiveDir = Split-Path $ArchivePath -Parent
    if (-not (Test-Path $archiveDir)) { New-Item -ItemType Directory -Path $archiveDir -Force | Out-Null }
    if (Test-Path $ArchivePath) { Remove-PathWithKill -Path $ArchivePath }

    # 在源目录内执行，使压缩包内为相对路径（解压即用，不带 dist\exe 前缀）
    Push-Location $SourceDir
    try {
        Invoke-Tool -Exe $SevenZipPath -Arguments @(
            'a', '-t7z', '-mx=9', '-m0=LZMA2', $ArchivePath, '*'
        )
    }
    finally {
        Pop-Location
    }

    if (-not (Test-Path $ArchivePath)) { throw "7z 压缩完成但未找到产物：$ArchivePath" }

    $sizeMb = [math]::Round((Get-Item $ArchivePath).Length / 1MB, 1)
    Write-Ok "已生成 $ArchivePath（$sizeMb MB）"
    return $ArchivePath
}

# ------------------------------------------------------------------
# Inno Setup 安装包
# ------------------------------------------------------------------
function Invoke-InstallerBuild {
    param(
        [string]$IsccPath,
        [string]$Version
    )

    Write-Step "编译 Inno Setup 安装包（版本 $Version）"

    if (-not (Test-Path $IssFile)) { throw "未找到安装脚本：$IssFile" }

    $sourceExe = Join-Path $ExeOutDir 'WindowsPowerTools.exe'
    if (-not (Test-Path $sourceExe)) {
        throw "安装包需要 dist\exe 中的文件，请先执行发布（去掉 -SkipExe）。缺失：$sourceExe"
    }

    New-Item -ItemType Directory -Path $InstallerOutDir -Force | Out-Null

    # Inno Setup 的 VersionInfoVersion 只能是四段纯数字（如 1.1.1.0），这里由 x.x.xxx 换算
    $parts = $Version.Split('.')
    $numericVersion = '{0}.{1}.{2}.0' -f [int]$parts[0], [int]$parts[1], [int]$parts[2]

    # 代码签名证书随安装包分发：复制到无空格的目录，再通过 /D 传给 ISCC
    if (-not (Test-Path $CertPath)) {
        throw "安装包需要代码签名证书：$CertPath（可用 -CertPath 指定）。"
    }

    $certDir = Join-Path $InstallerOutDir 'cert'
    New-Item -ItemType Directory -Path $certDir -Force | Out-Null
    $certStaged = Join-Path $certDir 'BytesThrongCert.pfx'
    Copy-Item -LiteralPath $CertPath -Destination $certStaged -Force

    try {
        Invoke-Tool -Exe $IsccPath -Arguments @(
            "/DMyAppVersion=$Version",
            "/DMyAppVersionNumeric=$numericVersion",
            "/DMyCertFile=$certStaged",
            "/DMyCertPassword=$CertPassword",
            $IssFile
        )
    }
    finally {
        # 编译完成后删除暂存证书，避免私钥长期留在产物目录
        Remove-Item -Path $certDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    $setup = Get-ChildItem $InstallerOutDir -Filter '*.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $setup) {
        throw "安装包编译完成但未找到产物，请检查 $InstallerOutDir"
    }

    Write-Ok "已生成 $($setup.FullName)"
    return $setup.FullName
}

# ------------------------------------------------------------------
# 主流程
# ------------------------------------------------------------------
Write-Host ''
Write-Host 'WindowsPowerTools 构建 & 打包' -ForegroundColor White
Write-Host "  编译：Release | 打包：$Configuration$(if ($IsDebug) { '（仅免安装 exe，不压缩）' }) | 平台：$Platform | 产物目录：$OutRoot" -ForegroundColor DarkGray

if (-not (Test-Path $AppProj)) { throw "未找到应用项目：$AppProj" }

$dotnet = Get-DotnetPath
$msbuild = if ($DoExe) { Get-MSBuildPath } else { $null }

$sevenZip = if ($DoPack) { Get-SevenZipPath } else { $null }
$signTool = if ($DoSign) { Get-SignToolPath } else { $null }
$iscc     = if ($DoInstaller) { Get-IsccPath -Override $InnoSetupPath } else { $null }

Write-Step '检查构建工具'
if ($dotnet) { Write-Ok "dotnet：$dotnet" } else { Write-Host '    [缺失] dotnet（需要安装 .NET SDK）' -ForegroundColor Yellow }
if ($DoExe) {
    if ($msbuild) { Write-Ok "MSBuild（原生 DLL）：$msbuild" } else { Write-Host '    [缺失] MSBuild（需要安装带 C++ 工作负载的 Visual Studio）' -ForegroundColor Yellow }
}
if ($DoPack) {
    if ($sevenZip) { Write-Ok "7z：$sevenZip" } else { Write-Host '    [缺失] 7z.exe（需要安装 7-Zip）' -ForegroundColor Yellow }
}
if ($DoSign) {
    if ($signTool) { Write-Ok "signtool：$signTool" } else { Write-Host '    [缺失] signtool.exe（需要安装 Windows SDK）' -ForegroundColor Yellow }
    if (Test-Path $CertPath) { Write-Ok "证书：$CertPath" } else { Write-Host "    [缺失] 证书：$CertPath" -ForegroundColor Yellow }
}
if ($DoInstaller) {
    if ($iscc) { Write-Ok "ISCC：$iscc" } else { Write-Host '    [缺失] ISCC.exe（需要安装 Inno Setup）' -ForegroundColor Yellow }
}

if ($DoExe -and -not $dotnet) { throw '发布独立 exe 需要 dotnet SDK，请安装后重试，或使用 -SkipExe。' }
if ($DoExe -and -not $msbuild) { throw '编译原生 DLL 需要 Visual Studio 的 MSBuild（含 C++ 工作负载），请安装后重试，或使用 -SkipExe。' }
if ($DoPack -and -not $sevenZip) { throw '7z 压缩需要 7-Zip 的 7z.exe，请安装后重试，或使用 -SkipPack。' }
if ($DoSign -and -not $signTool) { throw '签名需要 signtool.exe（Windows SDK），请安装后重试，或使用 -SkipSign。' }
if ($DoSign -and -not (Test-Path $CertPath)) { throw "找不到签名证书：$CertPath（可用 -CertPath 指定）。" }
if ($DoInstaller -and -not $iscc) { throw '编译安装包需要 Inno Setup 的 ISCC.exe，请安装后重试，或使用 -SkipInstaller。' }

# 版本号：x.x.xxx，第三段每次构建自增，并写回项目文件（exe / 安装包共用）
$previousVersion = Get-AppVersion
$version = Get-NextAppVersion -Version $previousVersion
Set-AppVersion -Version $version
Write-Info "应用版本：$previousVersion → $version"

# VS 自带的 MSBuild 有时无法自动定位 .NET SDK（例如 SDK 为免注册安装），
# 显式告知其 CLI 目录，避免 Microsoft.NET.Sdk 解析失败。
if ($dotnet) {
    $dotnetDir = Split-Path $dotnet -Parent
    $env:DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR = $dotnetDir
    Write-Info "已设置 DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR = $dotnetDir"
}

if ($Clean) { Invoke-Clean }

New-Item -ItemType Directory -Path $OutRoot -Force | Out-Null

$exeResult     = $null
$exeSignResult = $null
$packResult    = $null
$setupResult   = $null
$setupSignResult = $null
$failures = @()

if ($DoExe) {
    try {
        # 先编原生 DLL：发布时 csproj 的 Content 通配才能把它一并复制进产物
        Invoke-NativeBuild -MSBuildPath $msbuild -Platform $Platform
        # 再编内核驱动：发布时同样由 csproj 复制到 dist\exe\driver（避免发布旧驱动）
        Invoke-DriverBuild -MSBuildPath $msbuild -Platform $Platform
        $exeResult = Invoke-ExePublish -DotnetPath $dotnet
        # 精简：删除多余语言资源与符号文件（Debug / Release 均执行）
        Invoke-TrimOutput -TargetDir $ExeOutDir
    }
    catch {
        $failures += "exe：$($_.Exception.Message)"
        Write-Host "    [失败] $_" -ForegroundColor Red
    }
}

# 只签名可执行文件（exe / dll），其余资源文件签不了也不需要签；Debug 模式跳过
if ($DoSign -and $exeResult) {
    try {
        $files = @(Get-ChildItem $ExeOutDir -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in '.exe', '.dll' } |
            Select-Object -ExpandProperty FullName)
        Invoke-Sign -SignToolPath $signTool -Files $files -Label '免安装版（exe / dll）'
        $exeSignResult = $true
    }
    catch {
        $failures += "签名免安装版：$($_.Exception.Message)"
        Write-Host "    [失败] $_" -ForegroundColor Red
    }
}

if ($DoPack -and $exeResult) {
    try {
        $archivePath = Join-Path $OutRoot "WindowsPowerTools-$version-portable.7z"
        $packResult = Invoke-7zPack -SevenZipPath $sevenZip -SourceDir $ExeOutDir -ArchivePath $archivePath
    }
    catch {
        $failures += "7z 压缩：$($_.Exception.Message)"
        Write-Host "    [失败] $_" -ForegroundColor Red
    }
}

if ($DoInstaller) {
    try {
        $setupResult = Invoke-InstallerBuild -IsccPath $iscc -Version $version
    }
    catch {
        $failures += "安装包：$($_.Exception.Message)"
        Write-Host "    [失败] $_" -ForegroundColor Red
    }
}

if ($DoSign -and $setupResult) {
    try {
        Invoke-Sign -SignToolPath $signTool -Files @($setupResult) -Label '安装包'
        $setupSignResult = $true
    }
    catch {
        $failures += "签名安装包：$($_.Exception.Message)"
        Write-Host "    [失败] $_" -ForegroundColor Red
    }
}

# ------------------------------------------------------------------
# 结果汇总
# ------------------------------------------------------------------
Write-Step '构建结果'
$script:Timer.Stop()

if ($exeResult)       { Write-Ok "免安装 exe：$exeResult$(if ($exeSignResult) { '（已签名）' } else { '' })" }
if ($packResult)      { Write-Ok "7z 压缩包：$packResult" }
if ($setupResult)     { Write-Ok "安装包：$setupResult$(if ($setupSignResult) { '（已签名）' } else { '' })" }

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host '以下任务失败：' -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    Write-Host ''
    exit 1
}

Write-Host ''
Write-Host ("全部完成，耗时 {0:n1} 秒。" -f $script:Timer.Elapsed.TotalSeconds) -ForegroundColor Green
if ($exeResult) {
    Write-Host '免安装版：直接运行 dist\exe\WindowsPowerTools.exe（或解压 7z 包后运行）。' -ForegroundColor DarkGray
}
if ($setupResult) {
    Write-Host '安装包：双击 dist\installer 下的 Setup.exe 安装（需要管理员权限）。' -ForegroundColor DarkGray
}

# Debug 模式：编译完成后自动运行程序，省去手动打开
if ($IsDebug -and $exeResult) {
    Write-Host ''
    Write-Host "Debug 构建完成，正在启动：$exeResult" -ForegroundColor Cyan
    Start-Process -FilePath $exeResult
}

exit 0
