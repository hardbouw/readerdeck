# ReaderDeck: Phase 1 report (macOS app, Android and Linux Phase 0 + app)

Date: 2026-11-12. Same PDFium release on both platforms: bblanchon
chromium/8138 (PDFium 159.0.8138.0), plain and V8, attestation-verified.

## What exists now

| | macOS | Android | Linux (Fedora) | Windows |
|---|---|---|---|---|
| Engine | `macos/ReaderDeckEngine` (Swift 6, one serial PDFium executor) | `android/engine` (Kotlin + C JNI, one PDFium thread) | `linux/engine` (Rust, one PDFium thread) | not started |
| Phase 0 PoC (Q1-Q4) | `readerdeck-poc` + Swift tests | instrumented tests + host verification | `readerdeck-poc` + Rust tests + host verification | not started |
| App | `ReaderDeck.app` (SwiftUI + AppKit) | `local.readerdeck.app` (framework Views) | `readerdeck` (GTK 4 + libadwaita), Flatpak | not started |

Windows could not be started here: no .NET SDK or Windows SDK on this Mac,
and WinUI 3 builds only on Windows.

## Phase 0 results, final

| Q | macOS plain | macOS V8 | Android plain | Android V8 | Linux plain | Linux V8 |
|---|---|---|---|---|---|---|
| Q1 render | PASS | PASS | PASS | PASS | PASS | PASS |
| Q2 form round-trip | PASS | PASS | PASS | PASS | PASS | PASS |
| Q3 incremental save vs signature | **PASS** (was PARTIAL) | **PASS** | PASS | PASS | PASS | PASS |
| Q4 encryption preserved | PASS | PASS | PASS | PASS | PASS | PASS |

**Q3 fix: pruned incremental saves.** PDFium has no dirty tracking: on
`FPDF_INCREMENTAL` it re-writes every object it parsed. The engine now also
saves a pristine copy of the original incrementally, after parsing the same
pages. PDFium serialises deterministically, so objects that are byte-identical
in both update sections are dropped. Only objects that existed in the
original can be dropped, and the xref table and trailer are rebuilt
(`IncrementalPruner.swift` / `.kt`).

Evidence (signed.pdf, note field edited):
- **Before:** 11,944 → 16,607 bytes, 15 objects re-written (13 unchanged). pyHanko: level OTHER, `docmdp_ok=false`.
- **After:** 11,944 → 14,060 bytes, 4 objects re-written (the edited field, its new appearance stream, and a font and encoding referenced by it). pyHanko: `FORM_FILLING`, `docmdp_ok=true`, `bottom_line=true`.
- **No edit:** the saved bytes are identical to the original.

`qpdf --check` passes. With AES encryption, re-written strings get fresh
random IVs, so pruning keeps them. That output is still correct, just not
smaller.

Android numbers (Pixel 9 emulator, Android 15, arm64; host verification with
qpdf, poppler, mupdf and pyHanko):
- **Q1, 500-page file:** time to first page 4.3 ms (V8). Page 1 renders in 4.1 ms at 1x and 9.1 ms at 2x. All 500 thumbnails take 167 ms.
- **Q1 vs reference renderers:** 24 renders, none visibly different from poppler and mupdf.
- **Q2:** values visible 7/7 in poppler and in mupdf, and `qpdf --check` exits 0, for both full and incremental saves.
- **Q4:** all 6 encryption schemes keep identical R, P and cipher methods, and the same `--requires-password` result.

## Findings that matter for later phases

1. **Format scripts differ between platforms (Android V8).**
   - JavaScript calculation scripts run on both platforms (A+B → total).
   - The `AFNumber_Format` format script updates the appearance to "R 1,234.50" on macOS V8. On Android V8 the raw "1234.5" stays, whether the value is set or typed, with the same release tag and the same API calls. Most likely the script throws inside PDFium on Android and PDFium silently keeps the raw value.
   - Reported by `tools/verify_android.py` (VARIANT line).
   - Next step: build PDFium with a JS console hook, or test the `AFNumber_Format` pieces on their own.
2. **Backspace and Enter are characters for PDFium edit fields.** They must be sent with `FORM_OnChar`; `FORM_OnKeyDown` ignores them. Fixed in both engines.
3. **Stamp annotations:** set the annotation rect *before* `FPDFAnnot_AppendObject`, because PDFium builds the appearance BBox from the rect at append time. Otherwise the stamp is invisible. Fixed in both engines.
4. **Form-field highlight:** Android had it on by default, which tinted the Q1 renders. It is now an explicit engine call on both platforms (`setFieldHighlight`), off by default and turned on by the apps.
5. **Adobe Acrobat DC 26.002 is now installed on this Mac** (installed today at 19:34, after the Phase 0 check). The macOS app finds it (`com.adobe.Acrobat.Pro`) and offers "Open in Adobe Reader" for Adobe.APS, Adobe.PubSec and XFA files.

## Features (Phase 1 list) and how each was checked

✓ = automated test on both platforms, ▲ = checked on screen, ○ = not exercised in the UI yet.

| Feature | Engine | macOS app | Android app |
|---|---|---|---|
| View all PDF versions, encrypted (password prompt) | ✓ | ▲ password view | ▲ password dialog |
| Unsupported security (APS/PubSec) → hand-off to Adobe | ✓ | ▲ "Open in Adobe Reader" | ▲ message (button when Acrobat installed) |
| Form detection and filling (all field types, JS) | ✓ live typing, click, setFieldValue | ○ clicks blocked (see below) | ▲ tap-to-fill; JS total=5 on screen |
| Text on form-less PDFs (stamp annotation) | ✓ | ○ | ○ |
| Saved signatures (draw / type / image) | ✓ image stamp | ○ | ▲ drawn signature saved, placed and saved to file |
| Print | n/a | ○ (PDFium at 300 dpi via NSPrintOperation) | ○ (PrintManager, PDF passthrough) |
| Search | ✓ incl. CJK | ○ | ▲ 144 hits highlighted |
| Thumbnails | ✓ render | ▲ sidebar | ▲ pages grid |
| Bookmarks (outline) | ✓ | ○ | ○ |
| Page tools (rotate, delete, move, insert blank, import, extract) | ✓ | ○ (thumbnail context menu) | ○ (long-press in grid) |
| Light markup (highlight, underline, strike-out, ink, note; delete) | ✓ | ○ | ▲ highlight saved, rendered by poppler |
| Signed files saved incrementally (pruned) | ✓ pyHanko | ▲ banner | in code (`signed` → incremental) |
| Zoom with sharp tiles | ✓ tile = full render | ▲ 195% sharp | ○ |
| Recent files, remembered page and zoom, unsaved-changes prompt | n/a | in code | in code |

**macOS UI clicks:** during this session a password field kept keyboard
focus, so the automation tool refused to send clicks or typing to the app.
Only screenshots and accessibility presses (zoom, toolbar) were checked. The
underlying behaviour (live typing with JS, markup, stamps, page tools, pruned
saves, tiles, coordinate round-trips) is covered by the 23 engine tests on
both PDFium variants.

## How to check what I could not

1. **macOS app by hand:** `macos/scripts/make-app.sh && open macos/build/ReaderDeck.app`, then open `testpdfs/generated/form_js.pdf`:
   - Type 2 and 3 into A and B; total shows 5 and the amount is formatted.
   - Try each toolbar tool on `outline.pdf`, then Save, and reopen the file in Preview or Acrobat.
2. **Signatures in Acrobat:** open `macos/.poc-out/v8/q3_incremental.pdf` in Acrobat and check the Signatures panel. The signature should be valid, with one form-fill change.
3. **Real-world files:** put them in `testpdfs/manual/` (see the README there) and rerun `readerdeck-poc all` and `android/scripts/run-poc.sh`.
4. **Windows:** on a Windows machine with the .NET 8 SDK and Windows App SDK:
   - Fetch `pdfium-win-x64` / `pdfium-v8-win-x64` at the same tag.
   - Port the engine API (the same shape as `PdfEngine.kt`, P/Invoke instead of JNI).
   - Run Q1-Q4 against `testpdfs/generated` and compare with the macOS and Android tables.

## Commands

See README.md. In short:
- `swift test` and `PDFIUM_VARIANT=v8 swift test --build-path .build-v8` in `macos/`
- `macos/scripts/make-app.sh`
- `android/scripts/run-poc.sh v8|plain`
- `android/gw :app:installDebug`

## Update: signing UX and rendering order (both apps)

- **Left tool rail** (macOS and Android) with the common functions: tools, saved signatures, rotate, fit width, print, save.
- **Signature placement:**
  - Tapping or clicking a signature in the rail arms one placement.
  - The next click on a page drops it as a movable, resizable overlay. Drag it to move it, drag the corner handle to resize it.
  - Further page clicks do not place more; only clicking the signature in the rail again does.
  - Return, Place, a click outside it, a tool change, Save or Print writes it into the PDF; Delete, Esc or Remove discards it.
- **Annotations always render on top of form fields.** PDFium's `FPDF_FFLDraw` paints form fields after all other annotations, so a signature over a field was hidden. Pages with annotations are now rendered with and without them; after the fields are drawn, every pixel the annotations changed is copied back on top. Pages without annotations still render in a single pass.
- **Tests:** `stampRendersAboveFormFields` (macOS) and `stampAboveFormFields` (Android). In the saved file the stamp follows the widgets in /Annots, so poppler also draws it on top (checked).

## Linux (Fedora 45, GNOME on Wayland, x86_64), 2026-11-13

Rust engine, PoC and GTK 4 + libadwaita app; plan in LINUX_PLAN.md. Same
PDFium release (bblanchon chromium/8138, `pdfium-linux-x64` and
`pdfium-v8-linux-x64`), attestation-verified; the `.so` needs only glibc 2.17.

**Engine:** `linux/engine` is a port of the PDFium side of `pdfium_jni.c` with
the API of `PdfEngine.kt` / `PdfEngine.swift`; all fixes from the findings above
are carried over. The macOS engine tests are ported to `cargo test`
(`linux/engine/tests/engine_tests.rs` + unit tests), plus one new test for
finding 6 below: 27/27 pass on plain and on V8.

**Phase 0** (`linux/scripts/run-poc.sh plain|v8`, verified on the host with qpdf,
poppler, mupdf and pyHanko):
- **Q1:** 24 renders, none visibly different from poppler and mupdf. 500-page file (V8 / plain): first page in a fresh process 20.6 / 15.8 ms; warm open + first page median 8.5 / 6.6 ms; page 1 at 1x 5.8 / 6.3 ms and 2x 20.7 / 20.8 ms; all 500 pages at 0.25x 429 / 472 ms. Peak RSS 54 MiB for the whole Q1 run.
- **Q2:** values visible 7/7 in poppler and mupdf; `qpdf --check` exits 0; read back 7/7 (full and incremental saves).
- **Q3:** signed.pdf, note edited: 11,940 → 14,056 bytes pruned (16,598 unpruned). pyHanko: pruned `FORM_FILLING`, `docmdp_ok=true`, `bottom_line=true`; unpruned `OTHER`; full rewrite breaks the signature. No edit: saved bytes identical to the original.
- **Q4:** all 6 encryption schemes keep R, P and cipher methods and the same `--requires-password` result, for full and incremental saves.

**Finding 1 resolved for Linux:** the `AFNumber_Format` format script **runs on
Linux V8** (appearance "R 1,234.50", like macOS). The Android difference is
therefore specific to the Android build, not to non-Apple PDFium in general.

**Linux-specific findings:**
1. **CJK corpus font.** `cjk_embedded.pdf` needs a TrueType CJK font; Noto CJK
   (Fedora's default) has CFF outlines that reportlab cannot embed.
   `make_corpus.py` now also looks for WenQuanYi Zen Hei (`wqy-zenhei-fonts`).
2. **Text stamps with non-Latin-1 text** embed DejaVu Sans (Latin, Greek,
   Cyrillic) or Droid Sans Fallback (CJK) on Fedora; without them they fall back
   to Helvetica (Latin-1 only).
3. **Markup selections** snap the drag ends to the nearest character within 30 pt;
   with PDFium's 6 pt hit test a drag that overshoots the end of a line marked nothing.
4. **Signature stamp on a signed file:** saved incrementally, the original bytes
   stay an exact prefix and pyHanko reports the signature intact and valid; the
   modification level is `OTHER` (an annotation was added after signing), as it
   would be in any viewer. Form filling alone stays `FORM_FILLING` (Q3).
5. **No Acrobat on Linux:** Adobe.APS / Adobe.PubSec files and dynamic XFA get a
   message instead of the "Open in Adobe Reader" hand-off.
6. **V8/XFA builds: stale page index after inserting pages (affects all
   platforms).** In the XFA build, `FPDF_LoadPage` goes through the XFA
   context's per-index page cache, which `FPDFPage_New` and
   `FPDF_ImportPagesByIndex` do not update. After inserting a page in the
   middle, loading that index returns the page that used to be there, so
   "insert blank page, then rotate it" rotated the next page. The saved page
   tree is correct; moving and deleting pages are not affected. The Linux
   engine reopens the document from an incremental in-memory save after insert
   and import in XFA builds (the bytes still start with the original file, so
   signatures stay valid). Test: `pages_inserted_in_the_middle_load_correctly`.
   **The macOS and Android engines make the same calls without a refresh, so
   their V8 builds very likely have the same bug** (not run here: no Mac or
   Android device). Port the fix and the test there.

**App** (`linux/scripts/install.sh` → `~/.local`; the Flatpak manifest is written but not built yet): checked headless
with GTK's Broadway backend and the app's `READERDECK_SNAPSHOT` /
`READERDECK_SCRIPT` hook (README), on screenshots and on the saved files:

| Feature | Linux app |
|---|---|
| View all PDF versions, encrypted (password prompt) | ▲ password dialog |
| Unsupported security (APS/PubSec) | ▲ message (no Acrobat on Linux) |
| Form detection and filling (all field types, JS) | ▲ click + typing + Tab; JS total=5 and "R 1,234.50" on screen; saved total=42 read back with pikepdf |
| Text on form-less PDFs (stamp) | in code (Text tool → dialog); engine ✓ |
| Saved signatures (draw / type / image) | ▲ placed, moved, committed, saved; signature still intact + valid (pyHanko) |
| Print | ▲ print-to-PDF export: 8 pages, rotated page correct (300 dpi PDFium renders) |
| Search | ▲ 90 hits highlighted, results list |
| Thumbnails | ▲ sidebar, refresh after edits |
| Bookmarks (outline) | ▲ sidebar |
| Page tools (rotate, delete, move, insert blank, import, extract) | ▲ rotate; others in code (thumbnail context menu); engine ✓ |
| Light markup (highlight, underline, strike-out, ink, note; delete) | ▲ highlight, underline, strike-out, ink saved (pikepdf); note dialog and delete (right-click) in code |
| Signed files saved incrementally (pruned) | ▲ banner; original is an exact prefix after save |
| Zoom with sharp tiles | ▲ 500% sharp (full-resolution tile of the visible part) |
| Recent files, remembered page and zoom, unsaved-changes prompt | ▲ recent list on the start page; others in code |
