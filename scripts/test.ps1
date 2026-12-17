param(
    [switch]$Smoke,
    [string]$ExePath = '',
    [switch]$KeepSandbox,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExtraArgs = @()
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_env.ps1')

$dotnet = Get-DotnetPath
Set-Location -LiteralPath $script:ProjectRoot

if ($Smoke) {
    $targetExe = if ([string]::IsNullOrWhiteSpace($ExePath)) {
        Join-Path $script:ProjectRoot 'dist\DiskAssistant.exe'
    }
    elseif ([IO.Path]::IsPathRooted($ExePath)) {
        $ExePath
    }
    else {
        Join-Path $script:ProjectRoot $ExePath
    }

    if (-not (Test-Path -LiteralPath $targetExe)) {
        throw "未找到待冒烟测试的可执行文件：$targetExe"
    }

    $smokeOut = Join-Path $script:ProjectRoot '.test-data\ui-smoke-check'
    $smokeIndex = Join-Path $script:ProjectRoot '.test-data\ui-smoke-index'
    Remove-SafeDirectory -Path $smokeOut
    Remove-SafeDirectory -Path $smokeIndex

    Write-Host "正在执行 UI 冒烟验证：$targetExe" -ForegroundColor Cyan
    $proc = Start-Process -FilePath $targetExe -ArgumentList '--smoke', $smokeOut, '--smoke-scan', 'src' -WorkingDirectory $script:ProjectRoot -Wait -PassThru

    $smokeTxt = Join-Path $smokeOut 'smoke.txt'
    $screen0 = Join-Path $smokeOut 'screen-0.png'
    if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $smokeTxt) -or -not (Test-Path -LiteralPath $screen0)) {
        throw "UI 冒烟验证失败（ExitCode=$($proc.ExitCode)），现场保留在：$smokeOut"
    }

    $summary = (Get-Content -LiteralPath $smokeTxt -Raw).Trim()
    Write-Host "UI 冒烟通过：$summary" -ForegroundColor Green

    Remove-SafeDirectory -Path $smokeOut
    Remove-SafeDirectory -Path $smokeIndex
    Remove-TestDataIfEmpty
    exit 0
}

$fixtureRoot = Join-Path $script:ProjectRoot '.test-data\link-root'
$fixtureTarget = Join-Path $script:ProjectRoot '.test-data\link-target'
$junction = Join-Path $fixtureRoot 'junction'
New-Item -ItemType Directory -Force -Path $fixtureRoot, $fixtureTarget | Out-Null
if (-not (Test-Path -LiteralPath $junction)) {
    New-Item -ItemType Junction -Path $junction -Target $fixtureTarget | Out-Null
}

$testArgs = @($ExtraArgs)
if ($KeepSandbox -and -not ($testArgs -contains '--keep-sandbox')) {
    $testArgs += '--keep-sandbox'
}

Write-Host '正在运行单元测试套件...' -ForegroundColor Cyan
& $dotnet run --project (Join-Path $script:ProjectRoot 'tests\DiskAssistant.Tests') -- @testArgs
$exitCode = $LASTEXITCODE

if ($exitCode -eq 0 -and -not $KeepSandbox -and -not ($testArgs -contains '--keep-sandbox')) {
    Remove-SafeDirectory -Path $fixtureRoot
    Remove-SafeDirectory -Path $fixtureTarget
    Remove-SafeDirectory -Path (Join-Path $script:ProjectRoot '.test-data\runs')
    Remove-SafeDirectory -Path (Join-Path $script:ProjectRoot '.test-data\disk-tree')
    Remove-TestDataIfEmpty
}

exit $exitCode
