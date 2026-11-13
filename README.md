# ReaderDeck

Minimal native PDF reader on PDFium. See [SPEC.md](SPEC.md) for scope and
[PHASE1_REPORT.md](PHASE1_REPORT.md) for the current state.

```
macos/      Swift package: PDFium engine (ReaderDeckEngine), headless PoC (readerdeck-poc), the app (ReaderDeck)
android/    Gradle project: :engine (Kotlin + JNI over PDFium), :app (viewer)
linux/      Cargo workspace: engine (Rust over PDFium), poc (readerdeck-poc), app (GTK 4 + libadwaita)
tools/      corpus generation and verification scripts (Python venv, gitignored)
testpdfs/   generated/ (recreated by script, gitignored) and manual/ (files you supply)
```

Common first step (both platforms use the generated corpus):

```sh
tools/make_corpus.sh               # creates tools/.venv and generates testpdfs/generated/
```

Host tools: `brew install qpdf poppler mupdf-tools openssl` (Fedora: `sudo dnf
install qpdf poppler-utils mupdf openssl wqy-zenhei-fonts`), `python3`, and `gh`
(authenticated) to verify the PDFium build attestations.

## macOS

Requires Xcode (full) and Swift 6. PDFium: `macos/scripts/fetch-pdfium.sh`
(pinned in `macos/PDFIUM_VERSION`, SHA-256 in `macos/PDFIUM_SHA256`).

### Build, test, PoC

The PDFium variant is a **build-time** choice, one build directory each:

```sh
cd macos
swift build && swift test                                        # plain PDFium   -> .build/
PDFIUM_VARIANT=v8 swift build --build-path .build-v8             # V8 + XFA PDFium -> .build-v8/
PDFIUM_VARIANT=v8 swift test  --build-path .build-v8
swift run readerdeck-poc all                                     # open table + Q1..Q4 + variant probe
.build/debug/readerdeck-poc variants                             # plain vs V8 (build both first)
```

Single questions: `swift run readerdeck-poc q1|q2|q3|q4|open`. Every line is
tagged (`Q1`..`Q4`, `OPEN`, `VARIANT`); sections end with
`<TAG> RESULT: PASS|FAIL|PARTIAL|SKIP`. Outputs: `macos/.poc-out/<variant>/`.
Shortcut for both variants: `macos/scripts/build.sh both test`.

### The app

```sh
macos/scripts/make-app.sh          # -> macos/build/ReaderDeck.app (release, V8 PDFium, ad-hoc signed)
macos/scripts/make-app.sh plain    # same with plain PDFium (no form JavaScript)
open macos/build/ReaderDeck.app
```

The bundle is self-contained (`libpdfium.dylib` in `Contents/Frameworks`,
rpath `@executable_path/../Frameworks`) and registers as an alternate PDF
viewer. Copy it to `/Applications` if you like; no notarisation.

## Android

Requires the Android SDK with NDK 30.0.16248370 (Android Studio → SDK
Manager), an arm64 device or emulator, and a full JDK. `android/gw` wraps
`./gradlew` and picks Android Studio's bundled JDK (the default JDK on this
Mac lacks `jlink`). No CMake: the JNI bridge builds with `ndk-build`.

```sh
android/scripts/fetch-pdfium.sh                 # PDFium android-arm64, plain + V8 (same tag as macOS)
cd android
./gw :engine:assembleDebug :app:assembleDebug   # V8 by default; -Ppdfium=plain for plain
scripts/run-poc.sh v8                           # instrumented tests on the device + host verification
scripts/run-poc.sh plain
./gw :app:installDebug                          # install the viewer on the connected device
```

`run-poc.sh` installs the engine test APK (the corpus ships as test assets),
runs it with `am instrument`, pulls `poc/` outputs to `android/.poc-out/<variant>/`
and verifies them on the host with qpdf, poppler, mupdf and pyHanko
(`tools/verify_android.py`).

A headless emulator for the tests:

```sh
~/Library/Android/sdk/emulator/emulator -avd Pixel_9 -no-window -no-audio -no-boot-anim -no-snapshot-save
```

## Linux (Fedora)

Targets Fedora Workstation (GNOME, Wayland); builds on any distro with GTK 4.14+
and libadwaita 1.5+, and runs everywhere through Flatpak. Plan and status:
[LINUX_PLAN.md](LINUX_PLAN.md).

```sh
sudo dnf install -y rust cargo clang-devel gcc pkgconf-pkg-config gtk4-devel libadwaita-devel \
  qpdf poppler-utils mupdf openssl python3 wqy-zenhei-fonts
linux/scripts/fetch-pdfium.sh      # PDFium linux-x64, plain + V8 (same tag), checksum + attestation
```

### Engine tests and PoC

The PDFium variant is a **build-time** choice, one target directory each:

```sh
cd linux
cargo test                                                   # plain PDFium -> target/
PDFIUM_VARIANT=v8 cargo test --target-dir target-v8          # V8 + XFA PDFium -> target-v8/
scripts/run-poc.sh v8                                        # open table + Q1..Q4 + variant probe, then host verification
scripts/run-poc.sh plain
```

`run-poc.sh` builds `readerdeck-poc`, which writes its outputs to
`linux/.poc-out/<variant>/poc/` (same layout as Android), then runs
`tools/verify_linux.py` (qpdf, poppler, mupdf, pyHanko).

### The app

```sh
linux/scripts/install.sh            # release build, V8 PDFium, into ~/.local (bin, lib, desktop file, icon)
linux/scripts/install.sh plain      # same with plain PDFium (no form JavaScript)
linux/scripts/install.sh --uninstall
xdg-mime default local.readerdeck.ReaderDeck.desktop application/pdf   # optional: default PDF viewer
```

During development: `cd linux && PDFIUM_VARIANT=v8 cargo run -p readerdeck --target-dir target-v8 -- file.pdf`.
Saved signatures live in `~/.local/share/readerdeck/signatures/`, last page and
zoom per file in `~/.local/state/readerdeck/positions.json`.

Headless screenshots (no window on your desktop) use GTK's Broadway backend and a
small dev hook in the app:

```sh
gtk4-broadwayd :7 &
GDK_BACKEND=broadway BROADWAY_DISPLAY=:7 READERDECK_SNAPSHOT=/tmp/shot.png \
  READERDECK_SCRIPT="search=lazy dog;zoom=2;tool=highlight;drag=1,0.3,0.34,0.6,0.34;action=win.save" \
  linux/target-v8/debug/readerdeck copy-of.pdf
```

Steps: `zoom=`, `page=`, `search=`, `tool=`, `action=win.<name>`, `sidebar=`,
`click=page,fx,fy`, `drag=page,fx0,fy0,fx1,fy1`, `type=`, `key=<GDK key name>`,
`arm` (first saved signature), `export=<file.pdf>` (print to PDF), `wait=ms`.
`READERDECK_SNAPSHOT_EARLY=1` snapshots 2.5 s after start (dialogs while opening)
and prints the open dialog's text.

### Ubuntu .deb (amd64)

```sh
linux/scripts/build-deb.sh          # V8 PDFium -> linux/dist/readerdeck_<version>_amd64.deb
sudo apt install ./readerdeck_0.1.0_amd64.deb
```

Builds in an Ubuntu 24.04 container (podman), so it links against Ubuntu's
glibc, GTK 4.14 and libadwaita 1.5. Runs on Ubuntu 24.04 and newer (and
derivatives such as Mint 22 and Pop!_OS 24.04); not on 22.04, which has no
GTK 4.14 / libadwaita 1.5. Installs to `/usr/bin` and `/usr/lib/readerdeck`.

### Flatpak (other distros)

```sh
flatpak install --user flathub org.gnome.Sdk//50 org.freedesktop.Sdk.Extension.rust-stable//25.08
flatpak-builder --user --install --force-clean linux/.flatpak-build linux/flatpak/local.readerdeck.ReaderDeck.yml
flatpak run local.readerdeck.ReaderDeck
flatpak build-bundle ~/.local/share/flatpak/repo readerdeck.flatpak local.readerdeck.ReaderDeck   # one file for another machine
```

## Windows

Not started: this Mac has no .NET SDK / Windows SDK (WinUI 3 cannot be
built here). See PHASE1_REPORT.md for what to run on a Windows machine.

## Updating PDFium

Edit `macos/PDFIUM_VERSION`, `android/PDFIUM_VERSION` and `linux/PDFIUM_VERSION`,
delete the lines in the matching `PDFIUM_SHA256`, run the fetch scripts with
`FORCE=1` (they re-verify the attestation and record new sums), update the URL
and sha256 in `linux/flatpak/local.readerdeck.ReaderDeck.yml`, then rerun all PoCs.

## Regenerating the corpus

```sh
tools/make_corpus.sh            # only missing files
tools/make_corpus.sh --force    # everything
```

Passwords are in `testpdfs/generated/passwords.json`. To try the apps, open
**copies** of these files: saving over a generated file makes the tests fail
(`MANIFEST.sha256` records each file as generated); delete it and rerun
`tools/make_corpus.sh` to restore it. Files you must supply
by hand are listed in [testpdfs/manual/README.md](testpdfs/manual/README.md).
