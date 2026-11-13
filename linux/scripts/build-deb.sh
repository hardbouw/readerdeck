#!/usr/bin/env bash
# Builds an Ubuntu .deb (amd64, V8 PDFium) inside an Ubuntu 24.04 container,
# so the binary links against Ubuntu's glibc, GTK 4.14 and libadwaita 1.5
# (a build from this Fedora host would need Fedora's newer glibc).
#
#   linux/scripts/build-deb.sh [v8|plain]   -> linux/dist/readerdeck_<version>_amd64.deb
#
# Needs podman. Rust comes from rustup inside the container; the toolchain and
# the cargo cache live in linux/target-deb/ so later runs are fast.
# Installed layout matches scripts/install.sh with prefix /usr:
#   /usr/bin/readerdeck, /usr/lib/readerdeck/libpdfium.so (rpath $ORIGIN/../lib/readerdeck)
set -euo pipefail
LINUX_DIR="$(cd "$(dirname "$0")/.." && pwd)"
VARIANT="${1:-v8}"
IMAGE="${READERDECK_DEB_IMAGE:-docker.io/library/ubuntu:24.04}"

if [ "${READERDECK_IN_CONTAINER:-}" != 1 ]; then
  [ -f "$LINUX_DIR/ThirdParty/pdfium-$VARIANT/lib/libpdfium.so" ] || "$LINUX_DIR/scripts/fetch-pdfium.sh"
  exec podman run --rm -e READERDECK_IN_CONTAINER=1 \
    -v "$LINUX_DIR:/src:Z" -w /src "$IMAGE" bash scripts/build-deb.sh "$VARIANT"
fi

# ---- inside the container ----
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends ca-certificates curl build-essential pkg-config \
  clang libclang-dev libgtk-4-dev libadwaita-1-dev dpkg-dev >/dev/null

export RUSTUP_HOME=/src/target-deb/rustup CARGO_HOME=/src/target-deb/cargo
[ -x "$CARGO_HOME/bin/cargo" ] || curl -sSf https://sh.rustup.rs | sh -s -- -y -q --profile minimal --no-modify-path
export PATH="$CARGO_HOME/bin:$PATH"

TARGET=/src/target-deb/build-$VARIANT
READERDECK_INSTALL=1 PDFIUM_VARIANT="$VARIANT" cargo build --release --locked -p readerdeck --target-dir "$TARGET"

VERSION="$(sed -n 's/^version = "\(.*\)"/\1/p' Cargo.toml | head -1)"
ID=local.readerdeck.ReaderDeck
DATA=app/data
PDFIUM=ThirdParty/pdfium-$VARIANT
PKG="$(mktemp -d)/readerdeck"
install -Dm755 "$TARGET/release/readerdeck" "$PKG/usr/bin/readerdeck"
install -Dm644 "$PDFIUM/lib/libpdfium.so" "$PKG/usr/lib/readerdeck/libpdfium.so"
install -Dm644 "$DATA/$ID.desktop" "$PKG/usr/share/applications/$ID.desktop"
install -Dm644 "$DATA/icons/$ID.svg" "$PKG/usr/share/icons/hicolor/scalable/apps/$ID.svg"
install -Dm644 "$DATA/$ID.metainfo.xml" "$PKG/usr/share/metainfo/$ID.metainfo.xml"
install -Dm644 "$PDFIUM/LICENSE" "$PKG/usr/share/doc/readerdeck/PDFIUM_LICENSE"
cp -r "$PDFIUM/licenses" "$PKG/usr/share/doc/readerdeck/pdfium-licenses"
strip --strip-unneeded "$PKG/usr/bin/readerdeck"

# Runtime dependencies from the binary's linked libraries (libpdfium.so is ours).
DEPS="$(cd "$PKG/.." && mkdir -p debian && printf 'Source: readerdeck\n\nPackage: readerdeck\nArchitecture: amd64\n' > debian/control \
  && dpkg-shlibdeps -O -l"$PKG/usr/lib/readerdeck" --ignore-missing-info readerdeck/usr/bin/readerdeck \
  | sed -n 's/^shlibs:Depends=//p')"

mkdir -p "$PKG/DEBIAN"
cat > "$PKG/DEBIAN/control" <<EOF
Package: readerdeck
Version: $VERSION
Architecture: amd64
Maintainer: Hardus Bouwer <github@hbit.co.za>
Depends: $DEPS
Section: graphics
Priority: optional
Installed-Size: $(du -sk "$PKG/usr" | cut -f1)
Description: Minimal PDF reader on PDFium ($VARIANT)
 Read, fill, sign and mark up PDF files. GTK 4 + libadwaita.
EOF

mkdir -p /src/dist
OUT="/src/dist/readerdeck_${VERSION}_amd64.deb"
[ "$VARIANT" = v8 ] || OUT="/src/dist/readerdeck-${VARIANT}_${VERSION}_amd64.deb"
dpkg-deb --root-owner-group --build "$PKG" "$OUT" >/dev/null
echo "built ${OUT#/src/} ($VARIANT PDFium)"
echo "Depends: $DEPS"
