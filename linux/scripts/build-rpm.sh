#!/usr/bin/env bash
# Builds the ReaderDeck RPM for Fedora (x86_64, V8 PDFium) from linux/packaging/rpm/readerdeck.spec.
# Run it on Fedora, or from the Mac in the fedora-builder:45 container (hardbouw/buildhost):
#
#   fbuild ~/"Documents/Coding Projects/ReaderDeck" linux/scripts/build-rpm.sh
#
#   -> linux/dist/readerdeck-<version>-<release>.fc45.x86_64.rpm, <release> = the commit count
#
# The layout is build-deb.sh's: /usr/bin/readerdeck, /usr/lib/readerdeck/libpdfium.so (rpath
# $ORIGIN/../lib/readerdeck, READERDECK_INSTALL=1 leaves out the dev rpath), the desktop entry,
# icon, metainfo and PDFium's licences. PDFium is the pinned, SHA-256 checked V8 build from
# fetch-pdfium.sh (run it on the Mac first to also verify its attestation with gh).
set -euo pipefail
LINUX_DIR="$(cd "$(dirname "$0")/.." && pwd)"
cd "$LINUX_DIR"
die() { echo "build-rpm: $*" >&2; exit 1; }
[ "$(uname -s)-$(uname -m)" = Linux-x86_64 ] || die "build on x86_64 Linux (from a Mac: fbuild <repo> linux/scripts/build-rpm.sh)"
for tool in cargo rpmbuild desktop-file-validate appstreamcli readelf; do
  command -v "$tool" >/dev/null || die "$tool is missing"
done

VARIANT=v8
PDFIUM=ThirdParty/pdfium-$VARIANT
[ -f "$PDFIUM/lib/libpdfium.so" ] || scripts/fetch-pdfium.sh
# Whatever fetched it, the archive's own checksum was checked then; check the library is Linux x86-64.
file -L "$PDFIUM/lib/libpdfium.so" | grep -q 'ELF 64-bit.*x86-64' || die "$PDFIUM/lib/libpdfium.so isn't an x86-64 library"

TARGET="${CARGO_TARGET_DIR:-$LINUX_DIR/target-rpm}/rpm-$VARIANT"
echo "build-rpm: cargo build (release, $VARIANT PDFium)"
READERDECK_INSTALL=1 PDFIUM_VARIANT="$VARIANT" cargo build --release --locked -p readerdeck --target-dir "$TARGET"
BIN="$TARGET/release/readerdeck"
readelf -d "$BIN" | grep -q 'R[UN]*PATH.*\$ORIGIN/../lib/readerdeck' || die "readerdeck has no \$ORIGIN/../lib/readerdeck rpath"
if readelf -d "$BIN" | grep -E 'R[UN]*PATH' | grep -q ThirdParty; then die "readerdeck still has the dev rpath"; fi

VERSION="$(sed -n 's/^version = "\(.*\)"/\1/p' Cargo.toml | head -1)"
[[ "$VERSION" =~ ^[0-9]+(\.[0-9]+)*$ ]] || die "bad workspace version '$VERSION'"
# The commit count, so newer builds upgrade; never guess one (a worktree's .git points outside /src).
RELEASE=$(git rev-list --count HEAD 2>/dev/null) || die "no git history here; build from a clone or the main checkout"
ID=local.readerdeck.ReaderDeck
DATA=app/data

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
PKG="$work/stage"
install -Dm755 "$BIN" "$PKG/usr/bin/readerdeck"
strip --strip-unneeded "$PKG/usr/bin/readerdeck"
install -Dm755 "$PDFIUM/lib/libpdfium.so" "$PKG/usr/lib/readerdeck/libpdfium.so"
install -Dm644 "$DATA/$ID.desktop" "$PKG/usr/share/applications/$ID.desktop"
install -Dm644 "$DATA/icons/$ID.svg" "$PKG/usr/share/icons/hicolor/scalable/apps/$ID.svg"
install -Dm644 "$DATA/$ID.metainfo.xml" "$PKG/usr/share/metainfo/$ID.metainfo.xml"
install -Dm644 "$PDFIUM/LICENSE" "$PKG/usr/share/licenses/readerdeck/PDFIUM_LICENSE"
cp -r "$PDFIUM/licenses" "$PKG/usr/share/licenses/readerdeck/pdfium-licenses"
desktop-file-validate "$PKG/usr/share/applications/$ID.desktop"
appstreamcli validate --no-net "$PKG/usr/share/metainfo/$ID.metainfo.xml" >/dev/null \
  || echo "build-rpm: appstreamcli has remarks on the metainfo (not fatal)" >&2

top="$work/rpm"
mkdir -p "$top"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
rpmbuild --quiet -bb packaging/rpm/readerdeck.spec \
  --define "_topdir $top" --define "rd_stage $PKG" \
  --define "rd_version $VERSION" --define "rd_release $RELEASE" \
  --define "rd_date $(LC_ALL=C date -u '+%a %b %d %Y')"

mkdir -p dist
for rpm in "$top"/RPMS/x86_64/*.rpm; do
  cp -f "$rpm" dist/
  [ -n "${FBUILD_OUT:-}" ] && cp -f "$rpm" "$FBUILD_OUT/"
  echo "build-rpm: linux/dist/$(basename "$rpm") ($VARIANT PDFium $(tr -d '[:space:]' < PDFIUM_VERSION))"
done
