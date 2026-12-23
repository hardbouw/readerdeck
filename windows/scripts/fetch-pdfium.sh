#!/usr/bin/env bash
# Downloads the pinned PDFium for Windows x64 (bblanchon/pdfium-binaries) on a Mac or Linux PC,
# into windows/ThirdParty/pdfium-{v8,plain}/, checked against windows/PDFIUM_SHA256 and, when gh
# is signed in, its build attestation. fetch-pdfium.ps1 does the same on Windows.
#   windows/scripts/fetch-pdfium.sh [v8|plain|both]      (default v8, the one the app ships)
set -euo pipefail
WIN="$(cd "$(dirname "$0")/.." && pwd)"
TAG="$(tr -d '[:space:]' < "$WIN/PDFIUM_VERSION")"
case "${1:-v8}" in both) VARIANTS="plain v8";; v8|plain) VARIANTS="${1:-v8}";; *) echo "v8, plain or both" >&2; exit 2;; esac
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
for variant in $VARIANTS; do
  asset=pdfium-win-x64.tgz; [ "$variant" = v8 ] && asset=pdfium-v8-win-x64.tgz
  out="$WIN/ThirdParty/pdfium-$variant"
  if [ -f "$out/bin/pdfium.dll" ] && [ "${FORCE:-0}" != 1 ]; then echo "pdfium-$variant: present (FORCE=1 to refetch)"; continue; fi
  curl -fsSL -o "$TMP/$asset" "https://github.com/bblanchon/pdfium-binaries/releases/download/$TAG/$asset"
  (cd "$TMP" && grep " $asset\$" "$WIN/PDFIUM_SHA256" | shasum -a 256 -c -)
  if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
    gh attestation verify "$TMP/$asset" --repo bblanchon/pdfium-binaries >/dev/null && echo "pdfium-$variant: attestation OK"
  fi
  rm -rf "$out"; mkdir -p "$out"; tar -xzf "$TMP/$asset" -C "$out"
done
