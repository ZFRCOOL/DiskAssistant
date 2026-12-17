$ErrorActionPreference = 'Stop'
$testScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\test.ps1'
& $testScript @args
exit $LASTEXITCODE
