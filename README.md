# ReaderDeck

Minimal native PDF reader on PDFium. See [SPEC.md](SPEC.md) for scope.

```
macos/      Swift package: PDFium engine (ReaderDeckEngine) + headless PoC (readerdeck-poc)
tools/      corpus generation and signature validation scripts (Python venv, gitignored)
testpdfs/   generated/ (recreated by script, gitignored) and manual/ (files you supply)
```

## macOS

### Requirements

- Xcode (full, not only the Command Line Tools), Swift 6
- Homebrew tools: `brew install qpdf poppler mupdf-tools openssl`
- `python3` (for the corpus venv)
- `gh`, authenticated, to verify the PDFium build attestations (otherwise only the SHA-256 is checked)

### First time / clean checkout

```sh
macos/scripts/fetch-pdfium.sh      # downloads the pinned PDFium (plain + V8) into macos/ThirdParty/
tools/make_corpus.sh               # creates tools/.venv and generates testpdfs/generated/
```

### Build and test

The PDFium variant is a **build-time** choice. Each variant has its own build
directory, so both coexist:

```sh
cd macos
swift build && swift test                                        # plain PDFium   -> .build/
PDFIUM_VARIANT=v8 swift build --build-path .build-v8             # V8 + XFA PDFium -> .build-v8/
PDFIUM_VARIANT=v8 swift test  --build-path .build-v8
```

Shortcut: `macos/scripts/build.sh both test`.

No `DYLD_*` variables are needed: the dylib's install name is
`@rpath/libpdfium.dylib` and the manifest bakes an rpath to the chosen variant.

### Proof of concept

```sh
cd macos
swift run readerdeck-poc q1          # render vs poppler/mupdf, time-to-first-page, Retina, memory
swift run readerdeck-poc q2          # form round-trip
swift run readerdeck-poc q3          # incremental save vs signature
swift run readerdeck-poc q4          # encryption preserved
swift run readerdeck-poc open        # open() result per corpus file
swift run readerdeck-poc all         # everything above + variant probe
.build/debug/readerdeck-poc variants # plain vs V8 side by side (build both first)

# the same against V8:
PDFIUM_VARIANT=v8 swift run --build-path .build-v8 readerdeck-poc all
```

Every output line starts with its tag (`Q1`, `Q2`, `Q3`, `Q4`, `OPEN`,
`VARIANT`); each section ends with `<TAG> RESULT: PASS|FAIL|PARTIAL|SKIP`.
Renders and saved PDFs go to `macos/.poc-out/<variant>/`.

### PDFium

- Pinned release: [`macos/PDFIUM_VERSION`](macos/PDFIUM_VERSION) (bblanchon/pdfium-binaries),
  SHA-256 in [`macos/PDFIUM_SHA256`](macos/PDFIUM_SHA256).
- To update: edit `PDFIUM_VERSION`, delete the two lines in `PDFIUM_SHA256`, run
  `FORCE=1 macos/scripts/fetch-pdfium.sh` (it re-verifies the attestation and records new sums).
- The V8 build needs no extra runtime files: the V8 snapshot is built in
  (`v8_use_external_startup_data=false`) and ICU is disabled
  (`v8_enable_i18n_support=false`). This release has no
  `FPDF_InitEmbeddedLibraries()`. `FPDF_InitLibraryWithConfig` with a NULL
  isolate/platform initialises V8 itself (verified: JS calculation scripts run).

### Regenerating the corpus

```sh
tools/make_corpus.sh            # only missing files
tools/make_corpus.sh --force    # everything
```

Passwords are in `testpdfs/generated/passwords.json`. Files you must supply
by hand are listed in [testpdfs/manual/README.md](testpdfs/manual/README.md).
