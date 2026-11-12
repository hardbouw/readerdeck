#!/usr/bin/env bash
# Android Phase 0/1 run: builds the engine tests for one PDFium variant,
# runs them on a connected device/emulator (arm64), pulls the outputs and
# verifies them on the host (qpdf, poppler, mupdf, pyHanko).
#   android/scripts/run-poc.sh [v8|plain]
# Needs: a running arm64 emulator or device (adb), tools/.venv, qpdf, poppler.
set -euo pipefail
cd "$(dirname "$0")/.."
variant="${1:-v8}"
[ -f "ThirdParty/pdfium-$variant/lib/libpdfium.so" ] || scripts/fetch-pdfium.sh
adb get-state >/dev/null || { echo "no device: start an arm64 emulator first" >&2; exit 1; }
out=".poc-out/$variant"; rm -rf "$out"; mkdir -p "$out"
./gw -q -Ppdfium="$variant" :engine:installDebug :engine:installDebugAndroidTest
pkg=local.readerdeck.engine.test
adb shell am instrument -w "$pkg/androidx.test.runner.AndroidJUnitRunner" | tee "$out/instrument.txt"
adb pull "/sdcard/Android/data/$pkg/files/poc/." "$out/" >/dev/null
adb uninstall "$pkg" >/dev/null || true
echo "---- device report ($variant)"; cat "$out/report.txt"
echo "---- host verification ($variant)"
../tools/.venv/bin/python -I ../tools/verify_android.py "$out" ../testpdfs/generated | tee "$out/host.txt"
grep -q "^OK (" "$out/instrument.txt" || { echo "INSTRUMENTED TESTS FAILED" >&2; exit 1; }
