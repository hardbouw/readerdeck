# ReaderDeck

A fast, minimal PDF reader for Windows, Mac, Linux and Android.

## Description

ReaderDeck opens a PDF, lets you fill in the form, sign it, mark it up and print it, with no accounts, cloud or telemetry. All four apps use the same PDF engine (PDFium, the one in Chrome), so a form filled in on one device behaves the same on the others. It is meant as a plain replacement for Adobe Reader for everyday work.

## Download

Each platform has its own version. All builds are on the [releases page](https://github.com/hardbouw/readerdeck/releases).

| Platform | Download | Version |
|---|---|---|
| macOS (Apple silicon) | [ReaderDeck-0.1.1-mac-arm64.zip](https://github.com/hardbouw/readerdeck/releases/download/mac-v0.1.1/ReaderDeck-0.1.1-mac-arm64.zip) (14 MB) | 0.1.1 |
| Android (arm64) | [ReaderDeck-0.1.1.apk](https://github.com/hardbouw/readerdeck/releases/download/android-v0.1.1/ReaderDeck-0.1.1.apk) (53 MB) | 0.1.1 |
| Fedora 45 (x86_64) | [readerdeck-1.0.0-49.fc45.x86_64.rpm](https://github.com/hardbouw/readerdeck/releases/download/fedora-1.0.0-49/readerdeck-1.0.0-49.fc45.x86_64.rpm) (12 MB) | 1.0.0 |
| Windows 10 or 11 (x64) | [ReaderDeck-1.3.0-windows-x64-setup.exe](https://github.com/hardbouw/readerdeck/releases/download/windows-v1.3.0/ReaderDeck-1.3.0-windows-x64-setup.exe) (53 MB) | 1.3.0 |

On Windows, run the setup program. It installs for you only, so it asks for no administrator rights. It is not signed, so SmartScreen may warn the first time; choose **More info**, then **Run anyway**. To open PDFs in ReaderDeck when you double-click them, choose **Tools → Make ReaderDeck the default PDF app** in the app; Windows then asks you to confirm it in Settings. On a Mac, open the app once, then choose **Open Anyway** under **System Settings → Privacy & Security**.

## Features

- **Viewing**: all PDF versions, including encrypted files (password prompt), with sharp zoom, fit width and remembered page and zoom per file.
- **Forms**: form detection and filling for all field types, including JavaScript calculations in the V8 build of PDFium.
- **Text on any PDF**: an Add text tool for documents that are not forms.
- **Signatures**: draw, type or upload an image, save it, and place it on a page with a movable, resizable overlay.
- **Markup**: highlight, underline, strike out, draw (ink) and notes, with delete.
- **Page tools**: rotate, delete, move, insert blank pages, import pages and extract pages.
- **Navigation**: thumbnails, bookmarks (outline) and search (including CJK text).
- **Print**: pages are rendered at 300 dpi.
- **Safe saving**: signed files are saved incrementally, with unchanged objects pruned so the original signature stays valid; encryption settings are preserved on save.
- **Unsupported security** (Adobe rights-managed and certificate-encrypted files): a message, with an "Open in Adobe Reader" hand-off when Acrobat is installed.
- **Desktop apps**: documents open as tabs. Opening a file that is already open brings it to the front, and a second launch hands its file to the running copy.

- **Windows**: clickable links (it shows a web address and asks before opening it), undo and redo, fit page, two-page view, full screen, pinch zoom and touch. A setup program, "Open with", and help to make ReaderDeck the default PDF app.

## Screenshots
**Mac**

![Reading a PDF with a highlight](docs/screenshots/mac-reader.png)

**Android**

<img src="docs/screenshots/android-reader.png" alt="Reading a PDF on Android" width="270">

The sample PDF is a made-up handbook.

## Project structure

```
readerdeck/
├── macos/            # Swift package
│   ├── ReaderDeckEngine/  # PDFium engine (Swift 6)
│   ├── ReaderDeckApp/     # SwiftUI and AppKit app
│   ├── ReaderDeckPoc/     # Headless proof of concept (readerdeck-poc)
│   └── scripts/      # fetch-pdfium.sh, make-app.sh, build.sh
├── android/          # Gradle project
│   ├── engine/       # Kotlin and JNI over PDFium
│   ├── app/          # Viewer app
│   └── scripts/      # fetch-pdfium.sh, run-poc.sh
├── linux/            # Cargo workspace
│   ├── engine/       # Rust over PDFium
│   ├── app/          # GTK 4 and libadwaita app
│   ├── poc/          # readerdeck-poc
│   ├── flatpak/      # Flatpak manifest
│   ├── packaging/rpm/ # RPM spec
│   └── scripts/      # fetch-pdfium.sh, install.sh, build-deb.sh, build-rpm.sh
├── windows/          # .NET solution
│   ├── src/          # ReaderDeck.Engine, ReaderDeck.App (WPF), ReaderDeck.Poc
│   ├── tests/        # Unit tests (run on any platform)
│   ├── installer/    # NSIS setup program
│   ├── scripts/      # fetch-pdfium.sh, fetch-pdfium.ps1, run-poc.ps1
│   └── build.sh      # Tests, app and setup program, on a Mac or Linux PC
├── tools/            # Test corpus generation and verification scripts
├── assets/icon/      # App icon masters
├── SPEC.md           # Scope
└── PHASE1_REPORT.md  # State and test results
```

## Tech stack

- **Engine (all platforms)**: PDFium from bblanchon's builds, pinned at `chromium/8138`, plain and V8 variants.
- **macOS**: Swift 6 (swift-tools 6.0), SwiftUI and AppKit; macOS 15 or newer. App version 0.1.0.
- **Android**: Kotlin with a C JNI bridge built with CMake (NDK 30.0.16248370), arm64-v8a only; Android Gradle Plugin 9.5.1, Gradle 9.9.0; compileSdk and targetSdk 35, minSdk 29. App version 0.1.0.
- **Linux**: Rust (edition 2024), `gtk4` 0.11 (GTK 4.14 floor) and `libadwaita` 0.9 (1.5 floor), `bindgen` over PDFium's headers. App version 1.0.0.
- **Windows**: C# 14 on .NET 10 (WPF), self-contained, with an NSIS setup program; Windows 10 and 11, x64. App version 1.3.0.
- **Tools**: Python (corpus generation; qpdf, poppler, mupdf and pyHanko for verification).

## Build & run locally

Common first step (generates the test corpus; host tools: `brew install qpdf poppler mupdf-tools openssl`, or on Fedora `sudo dnf install qpdf poppler-utils mupdf openssl wqy-zenhei-fonts`):

```sh
tools/make_corpus.sh
```

**macOS** (full Xcode and Swift 6):

```sh
macos/scripts/fetch-pdfium.sh   # downloads the pinned PDFium build into macos/ThirdParty
```

```sh
cd macos && swift build && swift test
```

```sh
macos/scripts/make-app.sh
```

This writes `macos/build/ReaderDeck.app` (V8 PDFium, ad-hoc signed). Add `plain` to use plain PDFium.

**Android** (Android SDK with NDK 30.0.16248370, an arm64 device or emulator, and a full JDK; `android/gw` picks a JDK that includes `jlink`):

```sh
android/scripts/fetch-pdfium.sh   # downloads the pinned PDFium build into android/ThirdParty
```

```sh
cd android && ./gw :engine:assembleDebug :app:assembleDebug
```

```sh
cd android && ./gw :app:installDebug
```

A release build (`./gw :app:assembleRelease`) is signed with the debug signing config, because the app is for personal use and not on a store. No release key is needed, and none is stored in the repo.

**Linux** (Fedora; builds on any distro with GTK 4.14 and libadwaita 1.5; run these on Linux):

```sh
sudo dnf install -y rust cargo clang-devel gcc pkgconf-pkg-config gtk4-devel libadwaita-devel qpdf poppler-utils mupdf openssl python3 wqy-zenhei-fonts
```

```sh
linux/scripts/fetch-pdfium.sh
```

```sh
linux/scripts/install.sh
```

`install.sh` does a release build into `~/.local`; `install.sh plain` uses plain PDFium and `install.sh --uninstall` removes it. For development: `cd linux && cargo test`.

**Windows** (built on a Mac or Linux PC with NSIS, `brew install makensis`, and the .NET 10 SDK or Docker):

```sh
windows/build.sh
```

This runs the unit tests and writes the setup program and the app folder to `windows/dist/`. `windows/build.sh --test` runs only the tests, and `--quick` compresses less, for trying things out. The engine checks (`windows\scripts\run-poc.ps1`) run on Windows itself.

## Deployment notes

- **Windows**: the setup program installs to `%LOCALAPPDATA%\Programs\ReaderDeck` for the current user, replaces an older version there, and registers ReaderDeck under "Open with" and in Default apps without changing your default PDF app. `/S` installs silently. Uninstall it under **Settings → Apps → Installed apps**; it asks before deleting your saved signatures and settings. Nothing else needs to be installed.
- **Linux**: `linux/scripts/build-deb.sh` builds an Ubuntu 24.04 `.deb` in a podman container. The Fedora RPM is built on the Mac in the `fedora-builder:45` container using `fbuild` from the separate buildhost repo (`fbuild ~/"Documents/Coding Projects/ReaderDeck" linux/scripts/build-rpm.sh`, which needs Docker), and installs with `sudo dnf install ./readerdeck-<version>-*.fc45.x86_64.rpm`. The Flatpak is built with `flatpak-builder` from `linux/flatpak/local.readerdeck.ReaderDeck.yml`; the docs record it as written but not yet built.
- **Mac**: the app is ad-hoc signed and not notarised; copy it to `/Applications`.
- **Android**: sideload the APK.

## About

ReaderDeck is a free app by Hardus Bouwer. It has no accounts, cloud, subscriptions or telemetry.

- **Support my work:** a small gift keeps these apps free. Pay any amount with PayShap (ShapID `0723755590@fnb`), or e-mail for bank details.
- **Get in touch:** [apps@hbit.co.za](mailto:apps@hbit.co.za) · [hbit.co.za](https://hbit.co.za). Questions, ideas or a bug? No sign-up, it goes straight to me.
- **Built with Claude:** designed and directed by Hardus Bouwer; the code was written with Claude Code by Anthropic.
- **More apps:** Free: [Disk Scout](https://github.com/hardbouw/diskscout), [DroidDeck](https://github.com/hardbouw/droiddeck), [Photo Measure](https://github.com/hardbouw/photo-measure), [ImagePrinter](https://github.com/hardbouw/ImagePrinter), [PhotoMark](https://github.com/hardbouw/photomark), [ReaderDeck](https://github.com/hardbouw/readerdeck), [Sonoff Dashboard](https://github.com/hardbouw/sonoff-dashboard), [ScanDeck](https://github.com/hardbouw/scandeck), [CodeDeck](https://github.com/hardbouw/codedeck), [SpeedDeck](https://github.com/hardbouw/speeddeck), [Keyboard Cleaner](https://github.com/hardbouw/keyboard-cleaner), WatchDesk, YoutubeDeck. For businesses: ServiceDeck, Toolify, MailDeck.
- **Need a custom app?** [E-mail me](mailto:apps@hbit.co.za?subject=I%20need%20a%20custom%20app).

## Licence
[MIT](LICENSE). Third-party software it uses or includes keeps its own licences, listed on the app's About page, with texts in [licenses/](licenses/).

## Author

Hardus Bouwer ([hardbouw](https://github.com/hardbouw)).
