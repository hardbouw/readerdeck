#!/usr/bin/env bash
# Build (and optionally test) one or both PDFium variants.
#   macos/scripts/build.sh [plain|v8|both] [test]
# plain -> macos/.build     V8+XFA -> macos/.build-v8
set -euo pipefail
cd "$(dirname "$0")/.."
which="${1:-both}"; action="${2:-build}"
[ -f ThirdParty/pdfium-plain/lib/libpdfium.dylib ] && [ -f ThirdParty/pdfium-v8/lib/libpdfium.dylib ] || scripts/fetch-pdfium.sh
run() {
  local variant="$1" path=".build"; [ "$variant" = v8 ] && path=".build-v8"
  echo "== $variant ($path)"
  if [ "$action" = test ]; then PDFIUM_VARIANT="$variant" swift test --build-path "$path"
  else PDFIUM_VARIANT="$variant" swift build --build-path "$path"; fi
}
case "$which" in
  plain|v8) run "$which" ;;
  both) run plain; run v8 ;;
  *) echo "usage: $0 [plain|v8|both] [build|test]" >&2; exit 2 ;;
esac
