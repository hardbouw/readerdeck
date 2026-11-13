# ReaderDeck: specification

## Purpose

A minimal, fast, native PDF reader to replace Adobe Reader for personal use.
It is a set of native apps per platform that share **one engine, PDFium**:

| Platform | UI stack |
|---|---|
| Windows | WinUI 3 / C# |
| macOS | Swift, SwiftUI + AppKit |
| Android | Kotlin |
| Linux (Fedora) | Rust, GTK 4 + libadwaita (Flatpak for other distros) |

PDFium (not PDFKit or a platform engine) is used everywhere so that forms,
encryption and saving behave identically on all platforms.

Personal use only: no distribution, notarisation or App Store. Ad-hoc code
signing is enough.

## Features (basics only)

- Viewer for all PDF versions, including encrypted files
- Form detection and filling
- Filling text on non-form PDFs
- Saved signatures: draw, type, or upload an image
- Print
- Search
- Thumbnails
- Bookmarks
- Page tools
- Light markup

## Explicitly NOT building

- Cloud
- Accounts
- AI
- OCR
- Text or image editing
- PDF creation
- Compare
- Redaction
- Telemetry

## Phases

- **Phase 0** (this repo, per platform): engine wrapper, test corpus and a
  headless proof of concept answering four go/no-go questions:
  Q1 render, Q2 form round-trip, Q3 incremental save vs signatures,
  Q4 encryption is preserved on save. No UI.
- **Phase 1**: the actual apps. macOS app, Android (engine, Phase 0
  checks, app) and Linux (engine, Phase 0 checks, app, Flatpak) are built;
  Windows needs a Windows machine. Status:
  PHASE1_REPORT.md.
