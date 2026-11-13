#!/usr/bin/env python3
"""Host-side verification of Linux PoC outputs (written by readerdeck-poc to
linux/.poc-out/<variant>/poc/). The Linux PoC writes the same layout as the
Android instrumented tests, so this runs the checks of verify_android.py:

  Q1  PDFium PNGs vs poppler and mupdf at the same size
  Q2  qpdf --check; values visible in pdftoppm and mutool renders
  Q3  original bytes are a prefix; pyHanko on pruned / unpruned / full rewrite
  Q4  qpdf --show-encryption / --requires-password match the source
  VARIANT  is the AFNumber_Format output in the saved appearance stream?

usage: verify_linux.py POC_DIR CORPUS_DIR
"""
import importlib.util
import sys
from pathlib import Path

# Loaded by path: scripts run with `python -I`, which keeps tools/ off sys.path.
spec = importlib.util.spec_from_file_location("verify_android", Path(__file__).resolve().parent / "verify_android.py")
checks = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checks)

if __name__ == "__main__":
    sys.exit(checks.main())
