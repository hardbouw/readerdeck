# ReaderDeck

Minimal native PDF reader on PDFium. See [SPEC.md](SPEC.md) for scope and
[PHASE1_REPORT.md](PHASE1_REPORT.md) for the current state.

```
macos/      Swift package: PDFium engine (ReaderDeckEngine), headless PoC (readerdeck-poc), the app (ReaderDeck)
android/    Gradle project: :engine (Kotlin + JNI over PDFium), :app (viewer)
linux/      Cargo workspace: engine (Rust over PDFium), poc (readerdeck-poc), app (GTK 4 + libadwaita)
windows/    .NET solution: ReaderDeck.Engine (C# P/Invoke over PDFium), readerdeck-poc, the WPF app, the MSI
tools/      corpus generation and verification scripts (Python venv, gitignored)
testpdfs/   generated/ (recreated by script, gitignored) and manual/ (files you supply)
```

Common first step (both platforms use the generated corpus):

```sh
tools/make_corpus.sh               # creates tools/.venv and generates testpdfs/generated/
```

On Windows: `powershell -ExecutionPolicy Bypass -File tools\make_corpus.ps1` (same
generator; uses pikepdf when the qpdf CLI is absent, and YaHei + Malgun Gothic
for the CJK file since Windows has no Arial Unicode).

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

Documents open as tabs of one window, whatever the system's "Prefer tabs"
setting. Drag a tab out of the tab bar, or right-click it and choose Move Tab to
New Window, for a window of its own; Window > Merge All Windows brings them back.

All four apps open a file only once: opening a file that is already open (from
Finder/Explorer/Files, the Open dialog, Recent or a drop) brings its window, tab
or viewer to the front. The desktop apps compare the file itself, so a hard
link, symlink or other spelling of its path counts; Android compares the
document URI.

## Android

Requires the Android SDK with NDK 30.0.16248370 (Android Studio → SDK
Manager), an arm64 device or emulator, and a full JDK. `android/gw` wraps
`./gradlew` and picks Android Studio's bundled JDK (the default JDK on this
Mac lacks `jlink`). The JNI bridge builds with CMake (`engine/src/main/jni/CMakeLists.txt`); ndk-build can't handle the space in the repo's path.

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

Each open document is its own task (its own card in Recents, named after the
file); opening one that is already open brings its task to the front.

A headless emulator for the tests:

```sh
~/Library/Android/sdk/emulator/emulator -avd Pixel_9 -no-window -no-audio -no-boot-anim -no-snapshot-save
```

## About page

Every platform shows the shared About page from AboutKit (`~/Documents/Coding Projects/AboutKit`).
ReaderDeck's changelog and licences are in `about-page.json` at the repo root. Android reads it at
build time; for macOS, Linux and Windows run this after changing it and before each release, and
commit the copies it writes:

```sh
python3 -I "$HOME/Documents/Coding Projects/AboutKit/tools/aboutkit.py" sync "$HOME/Documents/Coding Projects/ReaderDeck"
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

Documents open as tabs (Ctrl+T new tab, Ctrl+N new window, Ctrl+W closes a
tab). Drag a tab to another window, or out of its window for a new one, or
right-click it: Move to New Window, Close Other Tabs, Close. The tab bar shows
once a window has two tabs.

During development: `cd linux && PDFIUM_VARIANT=v8 cargo run -p readerdeck --target-dir target-v8 -- file.pdf`.
ReaderDeck runs once per session (D-Bus `local.readerdeck.ReaderDeck`): a later
`readerdeck file.pdf` hands the file to the running one and exits, so quit an
installed ReaderDeck before trying a dev build (snapshot runs below stay separate).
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
sudo apt install ./readerdeck_1.0.0_amd64.deb
```

Builds in an Ubuntu 24.04 container (podman), so it links against Ubuntu's
glibc, GTK 4.14 and libadwaita 1.5. Runs on Ubuntu 24.04 and newer (and
derivatives such as Mint 22 and Pop!_OS 24.04); not on 22.04, which has no
GTK 4.14 / libadwaita 1.5. Installs to `/usr/bin` and `/usr/lib/readerdeck`.

### Fedora RPM (x86_64, built on the Mac)

```sh
fbuild ~/"Documents/Coding Projects/ReaderDeck" linux/scripts/build-rpm.sh   # -> linux/dist/readerdeck-<version>-<commits>.fc45.x86_64.rpm
sudo dnf install ./readerdeck-1.0.0-*.fc45.x86_64.rpm
```

Builds in the `fedora-builder:45` linux/amd64 container on the Mac (`fbuild` from the private
`hardbouw/buildhost` repo; the RPM is also copied to `~/Builds/readerdeck/`), from
`linux/packaging/rpm/readerdeck.spec`. Same layout as the .deb: `/usr/bin/readerdeck`, the pinned
V8 PDFium in `/usr/lib/readerdeck/libpdfium.so` (rpath `$ORIGIN/../lib/readerdeck`), the desktop
entry, icon, metainfo and PDFium's licences. Run `linux/scripts/fetch-pdfium.sh` on the Mac first
so `gh` checks PDFium's attestation as well as its SHA-256 (the container has no `gh`).
`readerdeck --version` prints the version without opening a window. The release number is the
commit count, so a newer build upgrades the installed one.

### Flatpak (other distros)

```sh
flatpak install --user flathub org.gnome.Sdk//50 org.freedesktop.Sdk.Extension.rust-stable//25.08
flatpak-builder --user --install --force-clean linux/.flatpak-build linux/flatpak/local.readerdeck.ReaderDeck.yml
flatpak run local.readerdeck.ReaderDeck
flatpak build-bundle ~/.local/share/flatpak/repo readerdeck.flatpak local.readerdeck.ReaderDeck   # one file for another machine
```

## Windows

WPF on .NET 10 (LTS), published **self-contained**: the .NET runtime and PDFium
(V8 build) ship inside the app, so the target PC needs nothing installed (no
.NET, no Visual C++ redistributable). Windows 10 and 11, x64.

Build machine: the .NET SDK 10 or newer (built with 11.0.100), Python 3 and
Git for Windows (for `openssl`). WiX and the .NET runtime packs come from NuGet.

```powershell
powershell -ExecutionPolicy Bypass -File windows\scripts\fetch-pdfium.ps1     # PDFium win-x64, plain + V8 (same tag)
powershell -ExecutionPolicy Bypass -File tools\make_corpus.ps1                # test corpus
powershell -ExecutionPolicy Bypass -File windows\scripts\run-poc.ps1          # Q1-Q4 + Phase 1 checks, both variants + host verification
powershell -ExecutionPolicy Bypass -File windows\scripts\build-installer.ps1  # deliverables in windows\dist\
```

| Project | What it is |
|---|---|
| `windows/src/ReaderDeck.Engine` | The engine: same API as `PdfEngine.kt`, P/Invoke instead of JNI, one PDFium thread (`PdfiumThread`) |
| `windows/src/ReaderDeck.Poc` | `readerdeck-poc [all\|open\|q1\|q2\|q3\|q4\|variant\|p1] [--variant v8\|plain]`; outputs in `windows/.poc-out/<variant>/`, verified by `tools/verify_windows.py` (libqpdf via pikepdf, pyHanko) |
| `windows/src/ReaderDeck.App` | The app (`ReaderDeck.exe`) |
| `windows/installer` | WiX v5 MSI (pinned below v6, which adds a maintenance-fee EULA) |

### Deliverables (`windows\dist\`)

- `ReaderDeck-<version>-x64.msi`: installs to Program Files\ReaderDeck (UAC
  prompt), adds Start menu and desktop shortcuts, and registers ReaderDeck under
  "Open with" and Settings > Apps > Default apps without changing the current
  default PDF app. Upgrades replace older versions; uninstall from Settings > Apps.
- `ReaderDeck-<version>-win-x64-portable.zip`: unzip anywhere and run
  `ReaderDeck.exe` (no install, no registry).
- `ReaderDeck\`: the unzipped app folder.

To make ReaderDeck the default PDF app: Settings > Apps > Default apps >
ReaderDeck > .pdf.

Per-user data lives in `%APPDATA%\ReaderDeck` (settings, recent files,
remembered page and zoom, saved signatures as PNG, `error.log`).

ReaderDeck runs once per session: a later launch (double-clicking another PDF)
sends its files to the running ReaderDeck over a named pipe and exits
(`SingleInstance.cs`); `--snapshot` runs stay separate.

### Developer aid: scripted UI runs

`ReaderDeck.exe file.pdf --snapshot out.png [--zoom 1.5] [--page 3] [--search text] [--script "..."]`
opens the file, runs the script through the real input handlers, writes
`out.png` (screen capture), `out.png.txt` (state) and `out.png.script.txt`
(per step), then exits without saving. Script steps (page points from the top
left of the page as shown): `click:P,X,Y`, `drag:P,X1,Y1,X2,Y2`, `type:TEXT`,
`key:Tab`, `tool:Ink`, `sig:Name` (temporary typed signature), `page:N`,
`zoom:Z`, `rotate:P`, `delpage:P`, `printxps:PATH`, `save:PATH`, `wait:MS`.
Use copies of the corpus files.

## Updating PDFium

Edit `macos/PDFIUM_VERSION`, `android/PDFIUM_VERSION`, `linux/PDFIUM_VERSION`
and `windows/PDFIUM_VERSION`, delete the lines in the matching `PDFIUM_SHA256`,
run the fetch scripts with `FORCE=1` (they re-verify the attestation and record
new sums; on Windows `$env:FORCE='1'`), update the URL and sha256 in
`linux/flatpak/local.readerdeck.ReaderDeck.yml`, then rerun all PoCs.

## App icon

One design for every platform: a deck of pages with a red bookmark ribbon.
`tools/make_icons.py` draws it from a single set of shapes and writes every
format. Rerun it after changing the design and commit the outputs:

```sh
tools/.venv/bin/python -I tools/make_icons.py          # Windows: tools\.venv\Scripts\python.exe
```

| Output | Used by |
|---|---|
| `assets/icon/readerdeck.svg`, `readerdeck-plate.svg`, `*-1024.png` | masters (shape only / on a rounded plate) |
| `windows/src/ReaderDeck.App/Assets/ReaderDeck.ico` / `.png` | exe, taskbar, window, installer, "Open with" |
| `macos/Resources/ReaderDeck.icns` | `ReaderDeck.app` (`make-app.sh`, `CFBundleIconFile`) |
| `android/app/src/main/res/mipmap-*` + `drawable/ic_launcher_background.xml` | adaptive launcher icon (incl. themed monochrome) |
| `linux/app/data/icons/local.readerdeck.ReaderDeck.svg` | GTK app, `.desktop`, Flatpak |

Sizes of 32 px and below use a simplified drawing so the taskbar icon stays readable.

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
