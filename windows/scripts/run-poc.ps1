# Builds readerdeck-poc, runs every Phase 0 / Phase 1 check against both
# PDFium builds (plain and v8), then verifies the outputs with parsers other
# than PDFium (tools\verify_windows.py: libqpdf via pikepdf, pyHanko).
#
#   powershell -ExecutionPolicy Bypass -File windows\scripts\run-poc.ps1 [v8|plain|both]
param([ValidateSet('v8', 'plain', 'both')] [string] $Variant = 'both')
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:PYTHONIOENCODING = 'utf-8'
$Win = Split-Path -Parent $PSScriptRoot
$Root = Split-Path -Parent $Win

& dotnet build (Join-Path $Win 'src\ReaderDeck.Poc\ReaderDeck.Poc.csproj') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
$Exe = Join-Path $Win 'src\ReaderDeck.Poc\bin\Release\net10.0\readerdeck-poc.exe'
$Py = Join-Path $Root 'tools\.venv\Scripts\python.exe'

$failed = $false
$variants = if ($Variant -eq 'both') { @('plain', 'v8') } else { @($Variant) }
foreach ($v in $variants) {
    Write-Host "===== readerdeck-poc all --variant $v"
    & $Exe all --variant $v
    if ($LASTEXITCODE -ne 0) { $failed = $true }
    if (Test-Path $Py) {
        Write-Host "===== host verification ($v)"
        & $Py -I (Join-Path $Root 'tools\verify_windows.py') (Join-Path $Win ".poc-out\$v") (Join-Path $Root 'testpdfs\generated')
        if ($LASTEXITCODE -ne 0) { $failed = $true }
    } else {
        Write-Host 'host verification skipped: run tools\make_corpus.ps1 first (creates tools\.venv)'
    }
}
if ($failed) { Write-Host 'SOME CHECKS FAILED'; exit 1 }
Write-Host 'ALL CHECKS PASSED'
