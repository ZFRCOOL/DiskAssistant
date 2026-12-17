$script:ProjectRoot = Split-Path -Parent $PSScriptRoot

function Get-DotnetPath {
    $localDotnet = Join-Path $script:ProjectRoot '.tools\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $localDotnet) {
        $env:DOTNET_ROOT = Join-Path $script:ProjectRoot '.tools\dotnet'
        $env:DOTNET_CLI_HOME = Join-Path $script:ProjectRoot '.tools\cli'
        return $localDotnet
    }

    $globalDotnet = Get-Command 'dotnet' -ErrorAction SilentlyContinue
    if ($globalDotnet) {
        return $globalDotnet.Source
    }

    throw '未找到 .NET SDK：请确认项目内 .tools\dotnet\dotnet.exe 存在，或在本机安装 .NET 10 SDK。'
}

function Remove-SafeDirectory {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) { return }

    Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue |
        Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } |
        Sort-Object { $_.FullName.Length } -Descending |
        ForEach-Object {
            if ($_.PSIsContainer) { [IO.Directory]::Delete($_.FullName, $false) }
            else { [IO.File]::Delete($_.FullName) }
        }

    for ($attempt = 1; $attempt -le 2; $attempt++) {
        try {
            if (Test-Path -LiteralPath $Path) {
                [IO.Directory]::Delete($Path, $true)
            }
            return
        }
        catch {
            if ($attempt -eq 2) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Remove-TestDataIfEmpty {
    $testDataDir = Join-Path $script:ProjectRoot '.test-data'
    if (-not (Test-Path -LiteralPath $testDataDir)) { return }
    $remaining = @(Get-ChildItem -LiteralPath $testDataDir -Force -ErrorAction SilentlyContinue)
    if ($remaining.Count -eq 0) {
        [IO.Directory]::Delete($testDataDir, $false)
    }
}
