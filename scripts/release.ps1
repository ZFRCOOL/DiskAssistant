param(
    [string]$Version = '',
    [switch]$SkipTests,
    [switch]$SkipSmoke,
    [switch]$PackageRelease
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_env.ps1')

$dotnet = Get-DotnetPath
Set-Location -LiteralPath $script:ProjectRoot

$propsPath = Join-Path $script:ProjectRoot 'Directory.Build.props'
if (-not (Test-Path -LiteralPath $propsPath)) {
    throw "未找到工程属性文件：$propsPath"
}

$propsContent = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "版本号格式无效：$Version（请使用如 0.6.1 的三段式版本号）"
    }
    $propsContent = [regex]::Replace($propsContent, '<Version>[^<]+</Version>', "<Version>$Version</Version>")
    [IO.File]::WriteAllText($propsPath, $propsContent, [Text.UTF8Encoding]::new($false))
    Write-Host "已将 Directory.Build.props 版本号更新为 $Version" -ForegroundColor Cyan
}

$versionMatch = [regex]::Match($propsContent, '<Version>([^<]+)</Version>')
$currentVersion = if ($versionMatch.Success) { $versionMatch.Groups[1].Value.Trim() } else { '0.0.0' }

$running = @(Get-Process -Name 'DiskAssistant' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    $pids = ($running | Select-Object -ExpandProperty Id) -join ', '
    throw "检测到 DiskAssistant.exe 正在运行（PID: $pids），请先关闭应用窗口后再执行发版。"
}

if (-not $SkipTests) {
    & (Join-Path $PSScriptRoot 'test.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "单元测试未通过（ExitCode=$LASTEXITCODE），已中止发版。"
    }
}

$stageDir = Join-Path $script:ProjectRoot '.test-data\_publish_stage'
$distDir = Join-Path $script:ProjectRoot 'dist'
$distExe = Join-Path $distDir 'DiskAssistant.exe'

Remove-SafeDirectory -Path $stageDir
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

try {
    Write-Host "正在打包独立单文件 Release 版本 v$currentVersion..." -ForegroundColor Cyan
    & $dotnet publish (Join-Path $script:ProjectRoot 'src\DiskAssistant.App') `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) {
        throw "Release 打包失败（ExitCode=$LASTEXITCODE）。"
    }

    $stagedExe = Join-Path $stageDir 'DiskAssistant.exe'
    if (-not (Test-Path -LiteralPath $stagedExe)) {
        throw "打包输出缺失主程序：$stagedExe"
    }

    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    Get-ChildItem -LiteralPath $distDir -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne 'DiskAssistant.exe' } |
        ForEach-Object {
            if ($_.PSIsContainer) { Remove-SafeDirectory -Path $_.FullName }
            else { Remove-Item -LiteralPath $_.FullName -Force }
        }

    Copy-Item -LiteralPath $stagedExe -Destination $distExe -Force
}
finally {
    Remove-SafeDirectory -Path $stageDir
    Remove-TestDataIfEmpty
}

if (-not $SkipSmoke) {
    & (Join-Path $PSScriptRoot 'test.ps1') -Smoke -ExePath $distExe
    if ($LASTEXITCODE -ne 0) {
        throw "发版后 UI 冒烟验证失败（ExitCode=$LASTEXITCODE）。"
    }
}

$exeInfo = Get-Item -LiteralPath $distExe
$hash = (Get-FileHash -LiteralPath $distExe -Algorithm SHA256).Hash
$sizeMb = [math]::Round($exeInfo.Length / 1MB, 2)

$zipPath = ''
$zipSizeMb = 0
$sumsPath = ''
$notesPath = ''

if ($PackageRelease) {
    $pkgStage = Join-Path $script:ProjectRoot '.test-data\_release_pkg'
    $zipName = "DiskAssistant-v$currentVersion-win-x64.zip"
    $zipPath = Join-Path $distDir $zipName
    $sumsPath = Join-Path $distDir 'SHA256SUMS.txt'
    $notesPath = Join-Path $distDir "RELEASE_NOTES_v$currentVersion.md"
    $licenseSrc = Join-Path $script:ProjectRoot 'LICENSE'
    if (-not (Test-Path -LiteralPath $licenseSrc)) {
        throw "未找到开源协议文件：$licenseSrc"
    }

    Remove-SafeDirectory -Path $pkgStage
    New-Item -ItemType Directory -Force -Path $pkgStage | Out-Null

    try {
        Copy-Item -LiteralPath $distExe -Destination (Join-Path $pkgStage 'DiskAssistant.exe') -Force
        Copy-Item -LiteralPath $licenseSrc -Destination (Join-Path $pkgStage 'LICENSE') -Force

        $readmeContent = @(
            "DiskAssistant（磁盘助手）v$currentVersion - 使用与撤回必读"
            "=================================================="
            "1. 直接运行：解压本压缩包后双击 DiskAssistant.exe 即可使用（已自带运行时，无需单独安装 .NET）。"
            "2. SmartScreen 安全提示：本软件为个人免费开源项目，暂未购买商业代码签名证书。"
            "   首次运行若弹出「Windows 已保护你的电脑」，点击「更多信息」→「仍要运行」即可。"
            "   有疑虑可核对 Releases 页面提供的 SHA256SUMS.txt，或拉取源码自行执行 .\scripts\release.ps1 编译。"
            "3. 安全撤回入口：目录联接搬家、默认路径改道与卸载注册表备份，均可在本软件左侧「还原与工具」中一键还原。"
            "   普通删除默认移入系统回收站，方便误删找回。"
            "4. AI 解释说明：默认关闭/完全可选，需自行填写兼容 OpenAI 协议的 API Key；"
            "   仅在主动点击时发送当前选中目录的元数据摘要，不会上传任何文件内容。"
            "5. 问题反馈：请前往 GitHub 或 Gitee 搜索 ZFRCOOL/DiskAssistant 提交 Issue，"
            "   反馈时请附带版本号、复现步骤与截图。"
            "6. 免责提醒：当前为 v0.7.x 开源公测阶段，涉及磁盘文件与注册表操作，"
            "   仅建议具备基础电脑操作认知的用户体验，操作前请自行备份重要数据。本项目基于 MIT 协议开源。"
        ) -join "`r`n"
        [IO.File]::WriteAllText((Join-Path $pkgStage '使用与撤回必读.txt'), $readmeContent, [Text.UTF8Encoding]::new($false))

        if (Test-Path -LiteralPath $zipPath) {
            Remove-Item -LiteralPath $zipPath -Force
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($pkgStage, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)

        $zipInfo = Get-Item -LiteralPath $zipPath
        $zipSizeMb = [math]::Round($zipInfo.Length / 1MB, 2)
        if ($zipInfo.Length -ge 100MB) {
            throw "分发包体积超出 Gitee Releases 100 MB 上限：$zipSizeMb MB（$zipPath）"
        }

        $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
        $sumsContent = @(
            "$hash  DiskAssistant.exe"
            "$zipHash  $zipName"
        ) -join "`r`n"
        [IO.File]::WriteAllText($sumsPath, $sumsContent + "`r`n", [Text.UTF8Encoding]::new($false))

        $notesContent = @"
# DiskAssistant（磁盘助手）v$currentVersion

Windows 10/11 x64 纯净本地磁盘治理工具（零广告、零捆绑、零遥测，全部数据在本地处理）。

## 本版亮点

- 新增自定义品牌图标并优化多处对话框视觉细节（单文件发布包完整内嵌）。
- 启用单文件压缩发布，分发包体积控制在 100 MB 以内，同时适配 GitHub 与 Gitee Releases 下载。
- 补齐标准 MIT 开源协议，完成公开前全仓隐私与合规脱敏。
- 提供普通用户三步上手说明、随包 `使用与撤回必读.txt` 及 `SHA256SUMS.txt` 校验文件。

## 快速使用（3 步）

1. 下载下方 ``$zipName`` 并解压，双击 ``DiskAssistant.exe`` 即可运行（已自带运行时，无需单独安装 `.NET 10`）。
2. **关于 Windows SmartScreen 提示**：个人免费开源项目暂未购买商业代码签名证书，首次运行弹出「Windows 已保护你的电脑」属于正常拦截，点击 **「更多信息」→「仍要运行」** 即可。如需验证完整性，请核对下方 SHA-256 哈希，或拉取源码执行 ``.\scripts\release.ps1`` 自行编译。
3. **安全撤回**：目录无感搬家、默认路径改道及卸载注册表残留清理均会先在本地留存记录/备份，可在左侧 **「还原与工具」** 中一键还原；普通删除默认移入系统回收站。

## AI 解释与免责说明

- AI 目录解释功能默认关闭且完全可选，需自行填写兼容 OpenAI 协议的 API Key；仅在主动点击解释时发送当前选中目录的元数据摘要，不上传文件内容。
- 当前为 `v0.7.x` 开源公测阶段，涉及磁盘文件与注册表操作，**仅建议具备基础电脑操作认知的用户体验，操作前请自行备份重要数据**。
- 个人业余时间维护，问题反馈请在仓库提 Issue 并附带版本号、复现步骤与截图。

## 文件校验（SHA-256）

``````text
$hash  DiskAssistant.exe
$zipHash  $zipName
``````

- 分发包体积：``$zipSizeMb MB``
- 开源协议：[MIT License](LICENSE)
"@
        [IO.File]::WriteAllText($notesPath, $notesContent, [Text.UTF8Encoding]::new($false))
    }
    finally {
        Remove-SafeDirectory -Path $pkgStage
        Remove-TestDataIfEmpty
    }
}

Write-Host ''
Write-Host '================ 发版完成 ================' -ForegroundColor Green
Write-Host "产品版本：$($exeInfo.VersionInfo.ProductVersion)"
Write-Host "交付路径：$distExe"
Write-Host "文件大小：$sizeMb MB"
Write-Host "更新时间：$($exeInfo.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))"
Write-Host "SHA-256 ：$hash"
if ($PackageRelease) {
    Write-Host "分发压缩包：$zipPath ($zipSizeMb MB)"
    Write-Host "校验文件  ：$sumsPath"
    Write-Host "发版说明  ：$notesPath"
}
Write-Host '==========================================' -ForegroundColor Green
