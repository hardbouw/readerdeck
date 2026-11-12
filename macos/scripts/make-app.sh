#!/usr/bin/env bash
# Builds macos/build/ReaderDeck.app (release, ad-hoc signed).
#   macos/scripts/make-app.sh [v8|plain]     default: v8 (JavaScript in forms)
# libpdfium.dylib is copied into Contents/Frameworks and the app's rpath is
# rewritten to @executable_path/../Frameworks, so the bundle is self-contained.
set -euo pipefail
cd "$(dirname "$0")/.."
variant="${1:-v8}"
[ -f "ThirdParty/pdfium-$variant/lib/libpdfium.dylib" ] || scripts/fetch-pdfium.sh
path=".build-release-$variant"
PDFIUM_VARIANT="$variant" swift build -c release --product ReaderDeck --build-path "$path"
bin="$path/release/ReaderDeck"
app="build/ReaderDeck.app"
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Frameworks" "$app/Contents/Resources"
cp "$bin" "$app/Contents/MacOS/ReaderDeck"
cp "ThirdParty/pdfium-$variant/lib/libpdfium.dylib" "$app/Contents/Frameworks/"
abs_rpath="$(pwd)/ThirdParty/pdfium-$variant/lib"
install_name_tool -delete_rpath "$abs_rpath" "$app/Contents/MacOS/ReaderDeck" 2>/dev/null || true
install_name_tool -add_rpath "@executable_path/../Frameworks" "$app/Contents/MacOS/ReaderDeck"
version="0.1.0"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>ReaderDeck</string>
  <key>CFBundleDisplayName</key><string>ReaderDeck</string>
  <key>CFBundleIdentifier</key><string>local.readerdeck.mac</string>
  <key>CFBundleExecutable</key><string>ReaderDeck</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>15.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSPrincipalClass</key><string>NSApplication</string>
  <key>CFBundleDocumentTypes</key><array><dict>
    <key>CFBundleTypeName</key><string>PDF document</string>
    <key>CFBundleTypeRole</key><string>Editor</string>
    <key>LSHandlerRank</key><string>Alternate</string>
    <key>LSItemContentTypes</key><array><string>com.adobe.pdf</string></array>
  </dict></array>
  <key>ReaderDeckPDFiumVariant</key><string>$variant</string>
</dict></plist>
PLIST
codesign --force -s - "$app/Contents/Frameworks/libpdfium.dylib"
codesign --force -s - "$app"
echo "built $app (PDFium $variant, $(du -sh "$app" | cut -f1))"
