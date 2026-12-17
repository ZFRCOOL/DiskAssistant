param(
    [string]$Version = '',
    [switch]$SkipTests,
    [switch]$SkipSmoke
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

Write-Host ''
Write-Host '================ 发版完成 ================' -ForegroundColor Green
Write-Host "产品版本：$($exeInfo.VersionInfo.ProductVersion)"
Write-Host "交付路径：$distExe"
Write-Host "文件大小：$sizeMb MB"
Write-Host "更新时间：$($exeInfo.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))"
Write-Host "SHA-256 ：$hash"
Write-Host '==========================================' -ForegroundColor Green
