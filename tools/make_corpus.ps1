# Windows counterpart of make_corpus.sh: creates tools\.venv (if missing) and
# generates testpdfs\generated\. Needs Python 3 (py launcher) and openssl
# (Git for Windows puts one on PATH). The qpdf CLI is optional: without it the
# generator uses pikepdf, which wraps the same libqpdf.
#
#   powershell -ExecutionPolicy Bypass -File tools\make_corpus.ps1 [--force]
$ErrorActionPreference = 'Stop'
$Tools = $PSScriptRoot
$Py = Join-Path $Tools '.venv\Scripts\python.exe'
if (-not (Test-Path $Py)) {
    & py -3 -m venv (Join-Path $Tools '.venv')
    & $Py -m pip install -q --upgrade pip
    & $Py -m pip install -q -r (Join-Path $Tools 'requirements.txt')
}
$env:PYTHONIOENCODING = 'utf-8'
& $Py -I -X utf8 (Join-Path $Tools 'make_corpus.py') @args
exit $LASTEXITCODE
