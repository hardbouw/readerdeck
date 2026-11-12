# ReaderDeck Phase 0: macOS report

Date: 2026-11-12. Machine: MacBook Air, Apple Silicon (arm64), macOS 27.0.1.
Toolchain: Xcode 27.2 (27B52), Swift 6.4.2 (Swift 6 language mode, strict concurrency, no warnings).
PDFium: bblanchon/pdfium-binaries **chromium/8138** (PDFium 159.0.8138.0), mac-arm64, plain and V8.
Both archives were verified with `gh attestation verify` and their SHA-256 values recorded in `macos/PDFIUM_SHA256`.
Evidence logs: `macos/.poc-out/final-plain.txt`, `macos/.poc-out/final-v8.txt` (regenerate with `readerdeck-poc all`).

## Linking

- `CPDFium` is a SwiftPM system-library target. Its module map wraps `shim.h`, which includes the PDFium public headers. The plain and V8 headers are identical.
- `install_name_tool` sets the dylib install name to `@rpath/libpdfium.dylib`; the fetch script then ad-hoc re-signs it.
- `Package.swift` adds `-L` and `-rpath` pointing at `ThirdParty/pdfium-<variant>/lib`, on the engine target only, so the flags propagate to the executable and test bundles. No `DYLD_*` variables are used.
- The variant is chosen at build time with `PDFIUM_VARIANT=plain|v8`, and each variant gets its own build path (`.build`, `.build-v8`). Both dylibs share an install name, so one process can only load one of them. That is why it is two build configurations rather than a runtime switch.
- `FPDF_LoadXFA` is resolved with `dlsym`, gated on the XFA-only `FPDF_BStr_Init`, because the plain dylib exports a stub `FPDF_LoadXFA`.

## Results

| Q | Result | Evidence |
|---|---|---|
| Q1 render | **PASS** | 22 pages from 17 openable files rendered at 100 dpi and compared with poppler and mupdf; 0 visibly different. The largest PDFium-vs-mupdf difference is 0.38% of 4x4 blocks (formless.pdf). 500-page file: cold time to first page (fresh process) 14.5 ms plain / 21 ms V8; warm median 1.6 / 2.0 ms; page 1 render 1x 1.4 ms vs 2x Retina 3.3 ms; all 500 pages at 0.25x in 100 ms (0.2 ms/page); fresh-process peak RSS 20.9 MiB plain / 30.9 MiB V8 |
| Q2 forms | **PASS** | text, multi-line, checkbox, radio, dropdown, list and date fields set, then saved both full and incremental. `qpdf --check` exits 0 on both. A fresh engine reads back 7/7 values. pdftoppm and mutool both show 7/7 values in the field regions |
| Q3 signature | **PARTIAL** | Incremental save: original 11,944 bytes are an exact prefix of the 16,607-byte output; pyHanko reports intact=true valid=true. **But** pyHanko's modification analysis fails (docmdp_ok=false, level OTHER) because PDFium re-wrote 13 unchanged objects (pages, fonts, AcroForm, signature widget and its appearance). A no-edit incremental save rewrites only 3 objects and passes pyHanko. Full rewrite gives intact=false, so the rule "after signing, save incrementally" is evidenced |
| Q4 encryption | **PASS** | RC4-40 (R2), RC4-128 (R3), AES-128 (R4), AES-256 R5 and R6, and owner-only (R6, P=-3392). Full and incremental saves keep identical R, P and stream/string methods (`qpdf --show-encryption`). `--requires-password` matches the source, the file opens with the same password and not without, and the edit reads back |

### Before / after (first full run vs final)

| Q | First run | Final | What changed |
|---|---|---|---|
| Q1 | PARTIAL (14 pages "visibly differ") | PASS | Measurement bug: poppler on this Mac renders non-embedded Helvetica-Bold as regular, while PDFium and mupdf draw it bold. Fix: mupdf added as a second reference; a page counts as different only if PDFium disagrees with both |
| Q2 | PASS | PASS | none |
| Q3 | PASS | PARTIAL | The first run only checked prefix and crypto. The added pyHanko modification-analysis check and object-level diff exposed the rewritten objects. This is a PDFium limitation, recorded, not hidden |
| Q4 | FAIL (owner-only) | PASS | Bug in my check: I misread `qpdf --requires-password` exit codes (3 = encrypted but no password needed). It now compares against the source file's code |

Other bugs fixed during development:
- Variant detection keyed on `FPDF_LoadXFA`, which plain also exports.
- Duplicate `-rpath` linker warnings.
- reportlab list-box crash on an empty value.
- `qpdf --allow-weak-crypto` was in the wrong argument position.

## V8 vs plain

| | plain | V8 (+XFA) |
|---|---|---|
| dylib size | 7.2 MiB | 41.6 MiB |
| library init + first open of form_js.pdf (fresh process) | 0.7 ms | 23.9 ms |
| peak RSS, variant probe (fresh process) | 16.5 MiB | 65.3 MiB |
| AFSimple_Calculate (a=2, b=3 -> total) | no (total empty) | yes (5) |
| AFNumber_Format (1234.5) | no (appearance "1234.5") | yes ("R 1,234.50") |
| `FPDF_LoadXFA` on synthetic XFA | n/a | true |
| formType() on synthetic XFA | xfaFull / xfaForeground | same |
| extra runtime files | none | none (snapshot built in, ICU disabled; no `FPDF_InitEmbeddedLibraries` in this release; NULL isolate/platform works) |

**Recommendation: V8.**
- Real forms rely on calculation and format scripts. Without V8, totals stay empty and amounts unformatted, which is the most visible form failure next to Adobe Reader.
- The cost (34 MiB on disk, about 50 MiB RAM, about 23 ms one-off init) does not matter for a personal desktop app.
- Trade-off: it runs JavaScript from untrusted PDFs, as Adobe Reader does.
- Revisit for Android if APK size matters.

## open() per corpus file

| file | no password | with password | form | security (raw /Encrypt + PDFium R) |
|---|---|---|---|---|
| plain_v1.3/1.4/1.7/2.0.pdf | ok | - | none | none |
| formless.pdf, large_500p.pdf, cjk_embedded.pdf | ok | - | none | none |
| form_all_types.pdf, form_js.pdf, signed.pdf | ok | - | acroForm | none |
| xfa_full_synthetic.pdf | ok | - | xfaFull | none |
| xfa_foreground_synthetic.pdf | ok | - | xfaForeground | none |
| enc_rc4_40.pdf | passwordRequired | ok | acroForm | Standard RC4-40 V1 R2 |
| enc_rc4_128.pdf | passwordRequired | ok | acroForm | Standard RC4-128 V2 R3 |
| enc_aes_128.pdf | passwordRequired | ok | acroForm | Standard AES-128 V4 R4 |
| enc_aes_256_r5.pdf | passwordRequired | ok | acroForm | Standard AES-256 V5 R5 |
| enc_aes_256_r6.pdf | passwordRequired | ok | acroForm | Standard AES-256 V5 R6 |
| enc_owner_only.pdf | ok | - | acroForm | Standard AES-256 V5 R6, P=-3392 |
| (any of the above, wrong password) | | wrongPassword | | |
| enc_pubsec.pdf (pyHanko) | unsupportedSecurity(Adobe.PubSec) | - | - | Adobe.PubSec AES-256 V5 |
| synthetic_adobe_aps.pdf | unsupportedSecurity(Adobe.APS) | unsupportedSecurity(Adobe.APS) | - | Adobe.APS |
| synthetic_unknown_filter.pdf | unsupportedSecurity(FooBar12) | same | - | FooBar12 |
| truncated.pdf (60% of file) | corrupt | - | - | - |
| garbage.pdf | corrupt | - | - | - |

`FPDF_ERR_PASSWORD` covers both the missing and the wrong password; the engine distinguishes them by whether a password was passed. This was verified on real files.

## Not generated; supply by hand (testpdfs/manual/README.md)

- A real Adobe.APS (DRM) file.
- A real Acrobat certificate-encrypted file.
- A real dynamic XFA form.
- A real scanned PDF.
- A few real forms.

The synthetic APS and XFA files prove detection and reporting only.

## Addendum (Phase 1, same day)

- **Q3 is now PASS.** The engine prunes unchanged objects from PDFium's incremental update section (`IncrementalPruner.swift`). pyHanko now reports `FORM_FILLING`, `docmdp_ok=true` and `bottom_line=true`. Evidence and method are in `PHASE1_REPORT.md`.
- **Adobe Acrobat DC 26.002 was installed** on this Mac later the same day (19:34), after the check above.
- The same Phase 0 questions now also run on Android, where all four pass. Details in `PHASE1_REPORT.md`.
