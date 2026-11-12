#!/usr/bin/env bash
# Downloads the pinned PDFium prebuilt (bblanchon/pdfium-binaries) for
# Android arm64-v8a, plain and V8, into android/ThirdParty/pdfium-{plain,v8}/.
# Verified with `gh attestation verify` (when gh is authenticated) and against
# android/PDFIUM_SHA256. Same release tag as macOS (android/PDFIUM_VERSION).
set -euo pipefail
DIR="$(cd "$(dirname "$0")/.." && pwd)"
TAG="$(tr -d '[:space:]' < "$DIR/PDFIUM_VERSION")"
SUMS="$DIR/PDFIUM_SHA256"
DEST="$DIR/ThirdParty"
BASE="https://github.com/bblanchon/pdfium-binaries/releases/download/$TAG"
mkdir -p "$DEST"
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
for variant in plain v8; do
  if [ "$variant" = plain ]; then asset=pdfium-android-arm64.tgz; else asset=pdfium-v8-android-arm64.tgz; fi
  out="$DEST/pdfium-$variant"
  if [ -f "$out/lib/libpdfium.so" ] && [ "${FORCE:-0}" != 1 ]; then echo "pdfium-$variant: present"; continue; fi
  echo "pdfium-$variant: downloading $TAG/$asset"
  curl -fsSL -o "$TMP/$asset" "$BASE/$asset"
  sum="$(shasum -a 256 "$TMP/$asset" | cut -d' ' -f1)"
  if [ -f "$SUMS" ] && grep -q " $asset\$" "$SUMS"; then
    want="$(grep " $asset\$" "$SUMS" | cut -d' ' -f1)"
    [ "$sum" = "$want" ] || { echo "SHA-256 MISMATCH for $asset" >&2; exit 1; }
    echo "pdfium-$variant: sha256 OK"
  else
    echo "$sum  $asset" >> "$SUMS"; echo "pdfium-$variant: recorded sha256 $sum"
  fi
  if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
    gh attestation verify "$TMP/$asset" --repo bblanchon/pdfium-binaries >/dev/null && echo "pdfium-$variant: attestation OK" \
      || { echo "ATTESTATION FAILED for $asset" >&2; exit 1; }
  fi
  rm -rf "$out"; mkdir -p "$out"; tar -xzf "$TMP/$asset" -C "$out"
done
