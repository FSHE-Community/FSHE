<#
.SYNOPSIS
    一键构建 FSHE 发布包并编译 Inno Setup 安装程序。

.DESCRIPTION
    1. dotnet publish（Release / win-x64 / self-contained）到 artifacts\publish
    2. 校验 WinUI 运行时必需文件（*.xbf、FSHE.pri、Assets\AppIcon.ico）
    3. 镜像同步到 installer_src\（Inno Setup 脚本的源目录）
    4. 调用 ISCC 编译 FSHE-Setup.iss，产物在 installer_output\

.PARAMETER Configuration
    构建配置，默认 Release。

.PARAMETER Runtime
    目标运行时，默认 win-x64。

.PARAMETER IsccPath
    ISCC.exe 路径；不指定时自动查找。

.PARAMETER SkipInstaller
    只准备 installer_src，不编译安装包。

.EXAMPLE
    .\installer\publish-installer.ps1

.EXAMPLE
    .\installer\publish-installer.ps1 -SkipInstaller
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$IsccPath,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$stagingDir = Join-Path $repoRoot 'artifacts\publish'
$sourceDir = Join-Path $repoRoot 'installer_src'
$issFile = Join-Path $PSScriptRoot 'FSHE-Setup.iss'

function Write-Step([string]$text) {
    Write-Host ''
    Write-Host "==> $text" -ForegroundColor Cyan
}

function Assert-Files([string]$baseDir, [string[]]$relativePaths) {
    $missing = @()
    foreach ($rel in $relativePaths) {
        if (-not (Test-Path (Join-Path $baseDir $rel))) { $missing += $rel }
    }
    if ($missing.Count -gt 0) {
        throw "发布输出缺少运行时必需文件：`n  - $($missing -join "`n  - ")`n构建或 csproj 中的 CopyWinUIResourcesToPublish 目标可能失效。"
    }
}

# ---------------------------------------------------------------- 1. publish
Write-Step "发布 $Configuration / $Runtime（self-contained）"
if (Test-Path $stagingDir) { Remove-Item -Recurse -Force $stagingDir }
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

& dotnet publish (Join-Path $repoRoot 'FSHE.csproj') `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -o $stagingDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）。" }

Write-Step '精简发布输出'
# WinUI 自带的 70+ 语言 MUI 目录：FSHE 只有简中界面，保留简中/繁中/英文即可
$keepCultures = @('zh-CN', 'zh-TW', 'en-US', 'en-us')
$removedLangDirs = 0
Get-ChildItem $stagingDir -Directory | ForEach-Object {
    if ($keepCultures -contains $_.Name) { return }
    $directFiles = @(Get-ChildItem $_.FullName -File)
    $subDirs = @(Get-ChildItem $_.FullName -Directory)
    if ($directFiles.Count -gt 0 -and $subDirs.Count -eq 0 -and
        @($directFiles | Where-Object { $_.Extension -ne '.mui' }).Count -eq 0) {
        Remove-Item $_.FullName -Recurse -Force
        $removedLangDirs++
    }
}

# Windows App SDK 的 AI/ML/Workloads 组件：FSHE 不涉及任何 AI 功能，全部移除
$unusedFiles = @(
    'DirectML.dll', 'onnxruntime.dll', 'onnxruntime.lib', 'onnxruntime_providers_shared.dll',
    'Microsoft.ML.OnnxRuntime.dll',
    'Microsoft.Graphics.Imaging.dll', 'Microsoft.Graphics.Imaging.Projection.dll',
    'Microsoft.Graphics.ImagingInternal.ImageObjectRemover.winmd', 'Microsoft.Graphics.ImagingInternal.winmd',
    'Microsoft.Graphics.Internal.Imaging.winmd',
    'Microsoft.Windows.AI.ContentModerationInternal.winmd', 'Microsoft.Windows.AI.ContentSafety.dll',
    'Microsoft.Windows.AI.ContentSafety.Projection.dll', 'Microsoft.Windows.AI.Foundation.Projection.dll',
    'Microsoft.Windows.AI.FoundationInternal.winmd', 'Microsoft.Windows.AI.GenerativeInternal.winmd',
    'Microsoft.Windows.AI.Imaging.dll', 'Microsoft.Windows.AI.Imaging.Projection.dll',
    'Microsoft.Windows.AI.MachineLearning.dll', 'Microsoft.Windows.AI.MachineLearning.Projection.dll',
    'Microsoft.Windows.AI.Projection.dll', 'Microsoft.Windows.AI.Text.dll',
    'Microsoft.Windows.AI.Text.Projection.dll',
    'Microsoft.Windows.Internal.AI.ContentModeration.winmd', 'Microsoft.Windows.Internal.AI.Generative.winmd',
    'Microsoft.Windows.Internal.Vision.winmd', 'Microsoft.Windows.Private.Workloads.SessionManager.winmd',
    'Microsoft.Windows.PrivateCommon.winmd', 'Microsoft.Windows.SemanticSearch.winmd',
    'Microsoft.Windows.Vision.winmd', 'Microsoft.Windows.VisionInternal.winmd',
    'Microsoft.Windows.Workloads.dll', 'Microsoft.Windows.Workloads.pri',
    'Microsoft.Windows.Workloads.Resources_ec.dll', 'Microsoft.Windows.Workloads.Resources.dll',
    'SessionHandleIPCProxyStub.dll',
    'workloads.365.json', 'workloads.json', 'workloads.lnl.json', 'workloads.qnn.json', 'workloads.stx.json'
)
$removedFiles = 0
foreach ($name in $unusedFiles) {
    $path = Join-Path $stagingDir $name
    if (Test-Path $path) { Remove-Item $path -Force; $removedFiles++ }
}
foreach ($dirName in @('NpuDetect')) {
    $path = Join-Path $stagingDir $dirName
    if (Test-Path $path) { Remove-Item $path -Recurse -Force; $removedFiles++ }
}
$pdbCount = @(Get-ChildItem $stagingDir -Filter '*.pdb' -File).Count
Get-ChildItem $stagingDir -Filter '*.pdb' -File | Remove-Item -Force
Write-Host "  已移除 $removedLangDirs 个语言目录、$removedFiles 个 AI/ML 组件与 $pdbCount 个 PDB" -ForegroundColor Green

# ------------------------------------------------------------ 2. 校验必需文件
Write-Step '校验 WinUI 运行时资源'
$required = @(
    'FSHE.exe',
    'FSHE.dll',
    'FSHE.pri',
    'App.xbf',
    'Views\MainWindow.xbf',
    'Views\FileExplorerPage.xbf',
    'Views\HomePage.xbf',
    'Styles\DesignTokens.xbf',
    'Assets\AppIcon.ico'
)
Assert-Files $stagingDir $required
$fileCount = (Get-ChildItem $stagingDir -Recurse -File | Measure-Object).Count
Write-Host "  通过（$fileCount 个文件）" -ForegroundColor Green

# --------------------------------------------------------- 3. 同步源目录
Write-Step '同步到 installer_src'
robocopy $stagingDir $sourceDir /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy 同步失败（退出码 $LASTEXITCODE）。" }
Write-Host '  完成' -ForegroundColor Green

if ($SkipInstaller) {
    Write-Host ''
    Write-Host '已按 -SkipInstaller 跳过安装包编译。' -ForegroundColor Yellow
    return
}

# ------------------------------------------------------- 4. 查找 ISCC
Write-Step '定位 Inno Setup 编译器'
if (-not $IsccPath) {
    $candidates = @(
        'E:\Inno\Inno Setup 6\ISCC.exe',
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    foreach ($key in @(
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1')) {
        try {
            $loc = (Get-ItemProperty -Path $key -ErrorAction Stop).InstallLocation
            if ($loc) { $candidates += (Join-Path $loc 'ISCC.exe') }
        } catch { }
    }
    $IsccPath = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $IsccPath) {
        $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($cmd) { $IsccPath = $cmd.Source }
    }
}
if (-not $IsccPath -or -not (Test-Path $IsccPath)) {
    throw '未找到 ISCC.exe，请用 -IsccPath 指定，例如：-IsccPath "E:\Inno\Inno Setup 6\ISCC.exe"'
}
Write-Host "  $IsccPath"

# ------------------------------------------------------ 5. 编译安装包
Write-Step '编译安装程序'
# 先捕获 ISCC 输出：它会把控制台代码页改成 UTF-8，直接 Out-Host 会让后续中文乱码
$isccOutput = & $IsccPath $issFile 2>&1 | ForEach-Object { $_.ToString() }
$isccExit = $LASTEXITCODE
if ($isccExit -ne 0) {
    $isccOutput | ForEach-Object { Write-Host $_ }
    throw "ISCC 编译失败（退出码 $isccExit）。"
}
$isccOutput | Where-Object { $_ -match 'Successful compile|Resulting Setup|警告|Warning' } |
    ForEach-Object { Write-Host "  $_" }

$setup = Get-ChildItem (Join-Path $repoRoot 'installer_output') -Filter '*.exe' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
Write-Step '完成'
if ($setup) {
    Write-Host ("  安装包：{0}" -f $setup.FullName) -ForegroundColor Green
    Write-Host ("  大小：  {0:N1} MB   时间：{1}" -f ($setup.Length / 1MB), $setup.LastWriteTime)
}
