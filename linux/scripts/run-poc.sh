#!/usr/bin/env bash
# Builds and runs the Linux Phase 0 PoC for one PDFium variant, then verifies
# its outputs on the host (qpdf, poppler, mupdf, pyHanko).
#   linux/scripts/run-poc.sh [plain|v8] [open|q1|q2|q3|q4|variant|all]
set -euo pipefail
LINUX_DIR="$(cd "$(dirname "$0")/.." && pwd)"
ROOT="$(dirname "$LINUX_DIR")"
VARIANT="${1:-v8}"; CMD="${2:-all}"
TARGET="$LINUX_DIR/target"; [ "$VARIANT" = v8 ] && TARGET="$LINUX_DIR/target-v8"
[ -x "$ROOT/tools/.venv/bin/python" ] || "$ROOT/tools/make_corpus.sh"
(cd "$LINUX_DIR" && PDFIUM_VARIANT="$VARIANT" cargo build --release -q -p readerdeck-poc --target-dir "$TARGET")
status=0
"$TARGET/release/readerdeck-poc" "$CMD" || status=$?
if [ "$CMD" = all ]; then
  "$ROOT/tools/.venv/bin/python" -I "$ROOT/tools/verify_linux.py" "$LINUX_DIR/.poc-out/$VARIANT/poc" "$ROOT/testpdfs/generated" || status=$?
fi
exit $status
