#!/usr/bin/env bash
# Tests and builds the Windows app and its setup program on a Mac or Linux PC, into windows/dist/:
#   ReaderDeck/                                     the self-contained app folder
#   ReaderDeck-<version>-windows-x64-setup.exe      the setup program (installer/ReaderDeck.nsi)
# The .NET runtime and PDFium (V8 build, form JavaScript) ship inside, so nothing else is installed.
# Needs NSIS (brew install makensis) and the .NET 10 SDK, or Docker when there is no SDK.
#   windows/build.sh              tests, app and setup program (about 3 minutes, mostly compression)
#   windows/build.sh --quick      the same with light compression: quicker, but a bigger setup program
#   windows/build.sh --test       only the unit tests
set -euo pipefail
WIN="$(cd "$(dirname "$0")" && pwd)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
VERSION="$(sed -n 's:.*<Version>\([0-9.]*\)</Version>.*:\1:p' "$WIN/Directory.Build.props")"
DIST="$WIN/dist"
QUICK=; [ "${1:-}" != --quick ] || QUICK=-DQUICK
"$WIN/scripts/fetch-pdfium.sh" v8
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT

# The newest .NET 10 patch goes into the app, whichever SDK builds it.
RUNTIME="$(curl -fsSL https://api.nuget.org/v3-flatcontainer/microsoft.windowsdesktop.app.runtime.win-x64/index.json | grep -oE '"10\.0\.[0-9]+"' | tr -d '"' | sort -t. -k3 -n | tail -1)"
echo ".NET runtime $RUNTIME"

# Built from a copy, so no bin and obj folders land in the project.
mkdir "$WORK/src" "$WORK/app"
cp -R "$WIN/Directory.Build.props" "$WIN/src" "$WIN/tests" "$WIN/installer" "$WIN/ThirdParty" "$WORK/src/"
find "$WORK/src" \( -name bin -o -name obj \) -type d -path '*/ReaderDeck.*/*' -prune -exec rm -rf {} +
# The tests of the PDF engine need a PDFium for this machine, and some use the generated corpus (tools/make_corpus.sh).
MACLIB="$WIN/../macos/ThirdParty/pdfium-v8/lib/libpdfium.dylib"
if [ "$(uname)" = Darwin ] && [ -f "$MACLIB" ]; then export READERDECK_PDFIUM="$MACLIB" READERDECK_CORPUS="$WIN/../testpdfs/generated"
else echo "no PDFium for this machine: the PDF engine tests are skipped"; fi
STEPS='set -e; cd "$1"; "$3" test tests/ReaderDeck.Tests -nologo -v q
[ "$4" = --test ] || "$3" publish src/ReaderDeck.App/ReaderDeck.App.csproj -c Release -r win-x64 --self-contained true -p:PdfiumVariant=v8 -p:EnableWindowsTargeting=true -p:RuntimeFrameworkVersion="$5" -o "$2" -nologo -v q'
DOTNET="$(command -v dotnet || true)"; [ -n "$DOTNET" ] || DOTNET="$HOME/.dotnet/dotnet"
if "$DOTNET" --list-sdks 2>/dev/null | grep -q '^10\.'; then
  bash -c "$STEPS" build "$WORK/src" "$WORK/app" "$DOTNET" "${1:-}" "$RUNTIME"
else
  docker run --rm --memory 3g -v "$WORK:/work" -v readerdeck-nuget:/root/.nuget -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    mcr.microsoft.com/dotnet/sdk:10.0 bash -c "$STEPS" build /work/src /work/app dotnet "${1:-}" "$RUNTIME"
fi
[ "${1:-}" != --test ] || exit 0

for f in ReaderDeck.exe pdfium.dll coreclr.dll wpfgfx_cor3.dll licenses/pdfium.txt; do
  [ -f "$WORK/app/$f" ] || { echo "the build is missing $f" >&2; exit 1; }
done

# The setup program installs, and the uninstaller removes, exactly these files.
python3 -I - "$WORK/app" "$WORK/in.nsh" "$WORK/out.nsh" <<'PY'
import os, sys
app, files_in, files_out = sys.argv[1:]
def esc(s): return s.replace("$", "$$").replace("/", "\\")
with open(files_in, "w") as i, open(files_out, "w") as o:
    dirs = []
    for root, sub, names in os.walk(app):
        sub.sort()
        rel = os.path.relpath(root, app)
        target = "$INSTDIR" if rel == "." else "$INSTDIR\\" + esc(rel)
        if rel != ".": dirs.append(target)
        i.write(f'SetOutPath "{target}"\n')
        for n in sorted(names):
            i.write(f'File "{os.path.join(root, n)}"\n')
            o.write(f'Delete "{target}\\{esc(n)}"\n')
    for d in reversed(dirs): o.write(f'RMDir "{d}"\n')
PY

rm -rf "$DIST"; mkdir -p "$DIST"
SETUP="$DIST/ReaderDeck-$VERSION-windows-x64-setup.exe"
# NSIS crashes on a Mac without a UTF-8 locale.
(cd "$WIN/installer" && LC_ALL=en_US.UTF-8 makensis -V2 -WX -INPUTCHARSET UTF8 "-DVERSION=$VERSION" "-DOUTFILE=$SETUP" "-DFILES_IN=$WORK/in.nsh" "-DFILES_OUT=$WORK/out.nsh" $QUICK ReaderDeck.nsi)
mv "$WORK/app" "$DIST/ReaderDeck"
du -sh "$DIST/ReaderDeck"; ls -l "$SETUP"; shasum -a 256 "$SETUP"
