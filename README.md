# ReaderDeck

Minimal native PDF reader on PDFium. See [SPEC.md](SPEC.md) for scope and
[PHASE1_REPORT.md](PHASE1_REPORT.md) for the current state.

```
macos/      Swift package: PDFium engine (ReaderDeckEngine), headless PoC (readerdeck-poc), the app (ReaderDeck)
android/    Gradle project: :engine (Kotlin + JNI over PDFium), :app (viewer)
tools/      corpus generation and verification scripts (Python venv, gitignored)
testpdfs/   generated/ (recreated by script, gitignored) and manual/ (files you supply)
```

Common first step (both platforms use the generated corpus):

```sh
tools/make_corpus.sh               # creates tools/.venv and generates testpdfs/generated/
```

Host tools: `brew install qpdf poppler mupdf-tools openssl`, `python3`, and `gh`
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

## Windows

Not started: this Mac has no .NET SDK / Windows SDK (WinUI 3 cannot be
built here). See PHASE1_REPORT.md for what to run on a Windows machine.

## Updating PDFium

Edit `macos/PDFIUM_VERSION` and `android/PDFIUM_VERSION`, delete the lines in
the matching `PDFIUM_SHA256`, run the fetch scripts with `FORCE=1` (they
re-verify the attestation and record new sums), then rerun both PoCs.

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
