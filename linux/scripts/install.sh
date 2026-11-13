#!/usr/bin/env bash
# Installs ReaderDeck for the current user (no root):
#   ~/.local/bin/readerdeck
#   ~/.local/lib/readerdeck/libpdfium.so        (found via rpath $ORIGIN/../lib/readerdeck)
#   ~/.local/share/applications/local.readerdeck.ReaderDeck.desktop
#   ~/.local/share/icons/hicolor/scalable/apps/local.readerdeck.ReaderDeck.svg
#   ~/.local/share/metainfo/local.readerdeck.ReaderDeck.metainfo.xml
#
#   linux/scripts/install.sh [v8|plain]   build (release) and install; default v8 (form JavaScript)
#   linux/scripts/install.sh --uninstall  remove all of the above (keeps saved signatures)
#
# Make it the default PDF viewer (optional):
#   xdg-mime default local.readerdeck.ReaderDeck.desktop application/pdf
set -euo pipefail
LINUX_DIR="$(cd "$(dirname "$0")/.." && pwd)"
PREFIX="${PREFIX:-$HOME/.local}"
ID=local.readerdeck.ReaderDeck
DATA="$LINUX_DIR/app/data"
FILES=("$PREFIX/bin/readerdeck" "$PREFIX/lib/readerdeck/libpdfium.so"
       "$PREFIX/share/applications/$ID.desktop"
       "$PREFIX/share/icons/hicolor/scalable/apps/$ID.svg"
       "$PREFIX/share/metainfo/$ID.metainfo.xml")

refresh() {
  command -v update-desktop-database >/dev/null && update-desktop-database -q "$PREFIX/share/applications" || true
  command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -qtf "$PREFIX/share/icons/hicolor" 2>/dev/null || true
}

if [ "${1:-}" = --uninstall ]; then
  rm -f "${FILES[@]}"; rmdir "$PREFIX/lib/readerdeck" 2>/dev/null || true
  refresh; echo "uninstalled (signatures kept in ~/.local/share/readerdeck)"; exit 0
fi

VARIANT="${1:-v8}"
[ -f "$LINUX_DIR/ThirdParty/pdfium-$VARIANT/lib/libpdfium.so" ] || "$LINUX_DIR/scripts/fetch-pdfium.sh"
TARGET="$LINUX_DIR/target-install-$VARIANT"
(cd "$LINUX_DIR" && READERDECK_INSTALL=1 PDFIUM_VARIANT="$VARIANT" cargo build --release -p readerdeck --target-dir "$TARGET")

install -Dm755 "$TARGET/release/readerdeck" "$PREFIX/bin/readerdeck"
install -Dm644 "$LINUX_DIR/ThirdParty/pdfium-$VARIANT/lib/libpdfium.so" "$PREFIX/lib/readerdeck/libpdfium.so"
install -Dm644 "$DATA/$ID.desktop" "$PREFIX/share/applications/$ID.desktop"
install -Dm644 "$DATA/icons/$ID.svg" "$PREFIX/share/icons/hicolor/scalable/apps/$ID.svg"
install -Dm644 "$DATA/$ID.metainfo.xml" "$PREFIX/share/metainfo/$ID.metainfo.xml"
# Absolute Exec so the launcher works even when ~/.local/bin is not on PATH.
sed -i "s|^Exec=readerdeck|Exec=$PREFIX/bin/readerdeck|" "$PREFIX/share/applications/$ID.desktop"
refresh
echo "installed ReaderDeck ($VARIANT PDFium) into $PREFIX"
echo "default PDF viewer (optional): xdg-mime default $ID.desktop application/pdf"
