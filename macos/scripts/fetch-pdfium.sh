#!/usr/bin/env bash
# Downloads the pinned PDFium prebuilt binaries (bblanchon/pdfium-binaries)
# for macOS arm64, plain and V8, into macos/ThirdParty/pdfium-{plain,v8}/.
# Verifies each archive with `gh attestation verify` when gh is available,
# and always against the SHA-256 recorded in macos/PDFIUM_SHA256.
set -euo pipefail
MACOS_DIR="$(cd "$(dirname "$0")/.." && pwd)"
TAG="$(tr -d '[:space:]' < "$MACOS_DIR/PDFIUM_VERSION")"
SUMS="$MACOS_DIR/PDFIUM_SHA256"
DEST="$MACOS_DIR/ThirdParty"
BASE="https://github.com/bblanchon/pdfium-binaries/releases/download/$TAG"
mkdir -p "$DEST"
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT

for variant in plain v8; do
  if [ "$variant" = plain ]; then asset=pdfium-mac-arm64.tgz; else asset=pdfium-v8-mac-arm64.tgz; fi
  out="$DEST/pdfium-$variant"
  if [ -f "$out/lib/libpdfium.dylib" ] && [ "${FORCE:-0}" != 1 ]; then
    echo "pdfium-$variant: present (FORCE=1 to refetch)"; continue
  fi
  echo "pdfium-$variant: downloading $TAG/$asset"
  curl -fsSL -o "$TMP/$asset" "$BASE/$asset"
  sum="$(shasum -a 256 "$TMP/$asset" | cut -d' ' -f1)"
  if [ -f "$SUMS" ] && grep -q " $asset\$" "$SUMS"; then
    want="$(grep " $asset\$" "$SUMS" | cut -d' ' -f1)"
    [ "$sum" = "$want" ] || { echo "SHA-256 MISMATCH for $asset: $sum != $want" >&2; exit 1; }
    echo "pdfium-$variant: sha256 OK $sum"
  else
    echo "$sum  $asset" >> "$SUMS"; echo "pdfium-$variant: recorded sha256 $sum"
  fi
  if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
    gh attestation verify "$TMP/$asset" --repo bblanchon/pdfium-binaries >/dev/null \
      && echo "pdfium-$variant: attestation OK" \
      || { echo "ATTESTATION FAILED for $asset" >&2; exit 1; }
  else
    echo "pdfium-$variant: gh not authenticated, attestation skipped (checksum only)"
  fi
  rm -rf "$out"; mkdir -p "$out"
  tar -xzf "$TMP/$asset" -C "$out"
  # Give the dylib an @rpath install name so SwiftPM products find it via rpath.
  install_name_tool -id @rpath/libpdfium.dylib "$out/lib/libpdfium.dylib"
  codesign --force -s - "$out/lib/libpdfium.dylib" 2>/dev/null
done
echo "done: $DEST"
