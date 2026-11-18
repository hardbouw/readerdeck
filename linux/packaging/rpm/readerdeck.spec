# ReaderDeck for Fedora (x86_64, V8 PDFium). Built by linux/scripts/build-rpm.sh from a staged
# install tree (rd_stage) with the same layout as build-deb.sh and install.sh with prefix /usr:
#   /usr/bin/readerdeck                     rpath $ORIGIN/../lib/readerdeck
#   /usr/lib/readerdeck/libpdfium.so        pinned, SHA-256 checked (linux/PDFIUM_VERSION, PDFIUM_SHA256)
#   /usr/share/applications, icons (scalable SVG), metainfo, PDFium licences
%global debug_package %{nil}
%global _build_id_links none
# The binary is stripped by build-rpm.sh; libpdfium.so stays exactly as pdfium-binaries ships it.
%global __os_install_post %{nil}
# Our private PDFium is neither offered to nor demanded from the system.
%global __provides_exclude_from ^/usr/lib/readerdeck/.*$
%global __requires_exclude ^libpdfium\\.so.*$

Name:           readerdeck
Version:        %{rd_version}
Release:        %{rd_release}%{?dist}
Summary:        Minimal PDF reader on PDFium (V8): read, fill, sign and mark up PDF files
License:        LicenseRef-Proprietary AND BSD-3-Clause AND Apache-2.0
URL:            https://github.com/hardbouw/readerdeck
ExclusiveArch:  x86_64
# GTK 4 and libadwaita come from the binary's own library requirements (rpm finds them).

%description
ReaderDeck reads, fills, signs and marks up PDF files. GTK 4 + libadwaita on PDFium
(the V8 build, so form JavaScript runs). PDFium is bundled in /usr/lib/readerdeck.

Make it the default PDF viewer (optional):
  xdg-mime default local.readerdeck.ReaderDeck.desktop application/pdf

%install
cp -a %{rd_stage}/. %{buildroot}/

%files
%{_bindir}/readerdeck
/usr/lib/readerdeck/
%{_datadir}/applications/local.readerdeck.ReaderDeck.desktop
%{_datadir}/icons/hicolor/scalable/apps/local.readerdeck.ReaderDeck.svg
%{_datadir}/metainfo/local.readerdeck.ReaderDeck.metainfo.xml
%license %{_datadir}/licenses/readerdeck/

%changelog
* %{rd_date} ReaderDeck - %{rd_version}-%{rd_release}
- ReaderDeck for Fedora %{rd_version}
