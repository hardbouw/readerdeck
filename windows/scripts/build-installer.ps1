# Builds the Windows deliverables into windows\dist\:
#   ReaderDeck\                                   self-contained app folder (copy anywhere, run ReaderDeck.exe)
#   ReaderDeck-<version>-win-x64-portable.zip     the same folder, zipped
#   ReaderDeck-<version>-x64.msi                  installer (Program Files, shortcuts, "Open with")
# Nothing needs to be installed on the target machine: the .NET runtime and
# PDFium (V8 build, form JavaScript + XFA) ship inside the app.
#
#   powershell -ExecutionPolicy Bypass -File windows\scripts\build-installer.ps1 [-Version 1.0.1]
param([string] $Version = '1.0.1')
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$Win = Split-Path -Parent $PSScriptRoot
$Dist = Join-Path $Win 'dist'
$AppOut = Join-Path $Dist 'ReaderDeck'

if (-not (Test-Path (Join-Path $Win 'ThirdParty\pdfium-v8\bin\pdfium.dll'))) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'fetch-pdfium.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'fetch-pdfium failed' }
}

Write-Host "== publish (self-contained, win-x64, v$Version)"
if (Test-Path $AppOut) { Remove-Item -Recurse -Force $AppOut }
& dotnet publish (Join-Path $Win 'src\ReaderDeck.App\ReaderDeck.App.csproj') -c Release -r win-x64 --self-contained true `
    -p:PdfiumVariant=v8 -p:Version=$Version -o $AppOut -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
foreach ($f in 'ReaderDeck.exe', 'pdfium.dll', 'coreclr.dll', 'wpfgfx_cor3.dll') {
    if (-not (Test-Path (Join-Path $AppOut $f))) { throw "publish output is missing $f" }
}

Write-Host '== portable zip'
$Zip = Join-Path $Dist "ReaderDeck-$Version-win-x64-portable.zip"
if (Test-Path $Zip) { Remove-Item -Force $Zip }
Compress-Archive -Path $AppOut -DestinationPath $Zip -CompressionLevel Optimal

Write-Host '== MSI (WiX v5 via NuGet)'
$Wixproj = Join-Path $Win 'installer\ReaderDeck.Installer.wixproj'
& dotnet build $Wixproj -c Release -p:ProductVersion=$Version -p:AppDir="$AppOut" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'installer build failed' }
$Msi = Get-ChildItem (Join-Path $Win 'installer\bin') -Recurse -Filter "ReaderDeck-$Version-x64.msi" | Select-Object -First 1
Copy-Item $Msi.FullName $Dist -Force

Write-Host ''
Write-Host 'Deliverables:'
Get-ChildItem $Dist -File | ForEach-Object { '  {0,-45} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
'  {0,-45} {1,8:N1} MB' -f 'ReaderDeck\ (folder)', ((Get-ChildItem $AppOut -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
