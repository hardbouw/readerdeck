#!/usr/bin/env bash
# Creates tools/.venv (if missing) and generates testpdfs/generated/.
# Needs: python3, qpdf, openssl (macOS: brew install qpdf openssl;
# Fedora: sudo dnf install qpdf openssl wqy-zenhei-fonts).
set -euo pipefail
TOOLS="$(cd "$(dirname "$0")" && pwd)"
if [ ! -x "$TOOLS/.venv/bin/python" ]; then
  python3 -m venv "$TOOLS/.venv"
  "$TOOLS/.venv/bin/pip" install -q --upgrade pip
  "$TOOLS/.venv/bin/pip" install -q -r "$TOOLS/requirements.txt"
fi
exec "$TOOLS/.venv/bin/python" -I "$TOOLS/make_corpus.py" "$@"
