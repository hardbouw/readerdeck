# Downloads the pinned PDFium prebuilt binaries (bblanchon/pdfium-binaries)
# for Windows x64, plain and V8, into windows/ThirdParty/pdfium-{plain,v8}/.
# Same release tag as macOS and Android (windows/PDFIUM_VERSION). Verified
# against windows/PDFIUM_SHA256 (first download records the sum) and with
# `gh attestation verify` when gh is installed and authenticated.
#
#   powershell -ExecutionPolicy Bypass -File windows\scripts\fetch-pdfium.ps1
#   $env:FORCE = '1'; ...   # re-download even when present
#
# Works in Windows PowerShell 5.1 (built into Windows) and PowerShell 7.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar

$WinDir = Split-Path -Parent $PSScriptRoot
$Tag = (Get-Content (Join-Path $WinDir 'PDFIUM_VERSION') -Raw).Trim()
$Sums = Join-Path $WinDir 'PDFIUM_SHA256'
$Dest = Join-Path $WinDir 'ThirdParty'
$Base = "https://github.com/bblanchon/pdfium-binaries/releases/download/$Tag"
New-Item -ItemType Directory -Force $Dest | Out-Null
$Tmp = Join-Path ([IO.Path]::GetTempPath()) ("pdfium-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $Tmp | Out-Null

$gh = Get-Command gh -ErrorAction SilentlyContinue
$ghReady = $false
if ($gh) { & gh auth status *> $null; $ghReady = ($LASTEXITCODE -eq 0) }

try {
    foreach ($variant in 'plain', 'v8') {
        $asset = if ($variant -eq 'plain') { 'pdfium-win-x64.tgz' } else { 'pdfium-v8-win-x64.tgz' }
        $out = Join-Path $Dest "pdfium-$variant"
        if ((Test-Path (Join-Path $out 'bin\pdfium.dll')) -and $env:FORCE -ne '1') {
            Write-Host "pdfium-${variant}: present (FORCE=1 to refetch)"; continue
        }
        Write-Host "pdfium-${variant}: downloading $Tag/$asset"
        $file = Join-Path $Tmp $asset
        Invoke-WebRequest -UseBasicParsing -Uri "$Base/$asset" -OutFile $file
        $sum = (Get-FileHash -Algorithm SHA256 $file).Hash.ToLowerInvariant()

        $want = $null
        if (Test-Path $Sums) {
            foreach ($line in Get-Content $Sums) {
                $parts = $line -split '\s+', 2
                if ($parts.Count -eq 2 -and $parts[1].Trim() -eq $asset) { $want = $parts[0] }
            }
        }
        if ($want) {
            if ($sum -ne $want) { throw "SHA-256 MISMATCH for ${asset}: $sum != $want" }
            Write-Host "pdfium-${variant}: sha256 OK $sum"
        } else {
            # LF line endings, same format as the macOS/Android files ("<sum>  <asset>")
            [IO.File]::AppendAllText($Sums, "$sum  $asset`n")
            Write-Host "pdfium-${variant}: recorded sha256 $sum"
        }

        if ($ghReady) {
            & gh attestation verify $file --repo bblanchon/pdfium-binaries *> $null
            if ($LASTEXITCODE -ne 0) { throw "ATTESTATION FAILED for $asset" }
            Write-Host "pdfium-${variant}: attestation OK"
        } else {
            Write-Host "pdfium-${variant}: gh not available/authenticated, attestation skipped (checksum only)"
        }

        if (Test-Path $out) { Remove-Item -Recurse -Force $out }
        New-Item -ItemType Directory -Force $out | Out-Null
        # tar.exe (bsdtar) ships with Windows 10 1803+ and Windows 11
        & "$env:SystemRoot\System32\tar.exe" -xzf $file -C $out
        if ($LASTEXITCODE -ne 0) { throw "extract failed for $asset" }
        if (-not (Test-Path (Join-Path $out 'bin\pdfium.dll'))) { throw "bin\pdfium.dll missing in $asset" }
    }
} finally {
    Remove-Item -Recurse -Force $Tmp -ErrorAction SilentlyContinue
}
Write-Host "done: $Dest"
