$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_env.ps1')

$dotnet = Get-DotnetPath
Set-Location -LiteralPath $script:ProjectRoot
& $dotnet run --project (Join-Path $script:ProjectRoot 'src\DiskAssistant.App') -c Debug -- @args
exit $LASTEXITCODE
