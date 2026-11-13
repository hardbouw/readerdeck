# ReaderDeck: Fedora Linux plan

Date: 2026-11-13. Target: Fedora 45 Workstation (GNOME, Wayland), x86_64.
Same rules as SPEC.md: one engine (PDFium, same bblanchon tag `chromium/8138`,
plain and V8), personal use, no store or distribution packaging.

## Status (2026-11-13)

| Milestone | Status |
|---|---|
| L0 PDFium on Linux | Done: `linux/scripts/fetch-pdfium.sh`, checksums + attestation, glibc 2.17 floor |
| L1 Engine port | Done: `linux/engine`, 27/27 tests on plain and V8 (macOS suite + XFA page-cache test) |
| L2 Phase 0 PoC | Done: Q1-Q4 PASS on plain and V8, host-verified; AFNumber_Format runs on Linux V8 |
| L3 Viewer shell | Done |
| L4 Sidebar, search, navigation | Done |
| L5 Forms and editing | Done (tool rail, markup, ink, notes, text, signatures, page tools, save) |
| L6 Print | Done (300 dpi PDFium renders; checked via print-to-PDF export) |
| L7 Flatpak | Manifest written (`linux/flatpak/`), **not built yet**: the GNOME 50 SDK download was stopped (low memory on this machine). Build with the commands in README; test on a second distro still to do |
| L8 Install and report | Done: `linux/scripts/install.sh`, README, SPEC, PHASE1_REPORT |

Results and findings: PHASE1_REPORT.md, section "Linux".

## Stack decision

| | Choice | Why |
|---|---|---|
| Language | **Rust** (stable, Fedora's `rust`/`cargo`) | Safe FFI over PDFium's C API; the engine is a straight port of `PdfEngine.swift` / `PdfEngine.kt` |
| UI | **GTK 4 + libadwaita** (`gtk4-rs`, `libadwaita-rs`), API floor **libadwaita 1.5 / GTK 4.14** (crate features `v1_5` / `v4_14`, nothing newer) | Native on GNOME/Wayland, which is what this machine runs; the floor keeps it building on current Ubuntu LTS and Debian stable |
| PDFium bindings | `bindgen` over the headers in the prebuilt archive (no `pdfium-render` crate) | Same calls as the other two engines, so findings carry over 1:1 |
| Threading | One dedicated `pdfium` OS thread, requests over a channel, replies as futures on the GLib main loop | Counterpart of `PDFiumActor` / `PdfiumDispatcher` (PDFium is not thread-safe) |
| Build | Cargo workspace; `build.rs` links `libpdfium.so` with rpath `$ORIGIN/../lib` | Mirrors the macOS `@rpath` layout |

Alternatives considered: C++/Qt 6 (fine, but foreign on GNOME) and C/GTK
reusing `pdfium_jni.c` (the PDFium logic there is tangled with JNI types).
Decided 2026-11-13: Rust + GTK 4/libadwaita, with Flatpak for other distros.

## Repository layout

```
linux/
  PDFIUM_VERSION            chromium/8138 (same as macos/, android/)
  PDFIUM_SHA256
  Cargo.toml                workspace
  scripts/fetch-pdfium.sh   pdfium-linux-x64.tgz + pdfium-v8-linux-x64.tgz -> ThirdParty/pdfium-{plain,v8}/
  scripts/build.sh          plain|v8|both, test
  scripts/install.sh        -> ~/.local/{bin,lib/readerdeck,share/applications,share/icons}
  engine/                   crate readerdeck-engine (ffi.rs, worker.rs, engine.rs, edit.rs,
                            form_events.rs, text.rs, incremental_pruner.rs, encrypt_dictionary.rs, types.rs)
  poc/                      crate readerdeck-poc (open, q1..q4, variants; same tags and RESULT lines)
  app/                      crate readerdeck (GTK app)
tools/verify_linux.py       host verification (generalised from verify_android.py)
```

The PDFium variant is a build-time choice, as on macOS:
`PDFIUM_VARIANT=v8 cargo build --target-dir target-v8`.

## Fedora host setup

```sh
sudo dnf install -y rust cargo clang-devel gcc pkgconf-pkg-config \
  gtk4-devel libadwaita-devel qpdf poppler-utils mupdf openssl python3
```

`gh` is already installed and authenticated (needed for attestation checks).
`tools/make_corpus.sh` works unchanged (Python hashlib, qpdf, openssl);
only its "brew install" comment needs a Fedora note.

## Milestones

### L0 - PDFium on Linux (half a day)
- `linux/scripts/fetch-pdfium.sh`: copy the macOS script; assets
  `pdfium-linux-x64.tgz` / `pdfium-v8-linux-x64.tgz`; `sha256sum`
  instead of `shasum`; no `install_name_tool` / `codesign`.
- `gh attestation verify` as on the other platforms.
- **Exit:** both archives verified, `nm -D libpdfium.so` shows `FPDF_InitLibraryWithConfig`.

### L1 - Engine port (largest step)
Port the engine API with the same shape as `PdfEngine.kt` (open, info,
render/tiles, forms, form events, save, text/search, outline, page tools,
annotations, coordinate mapping). Carry over every lesson from PHASE1_REPORT:
- Backspace and Enter go through `FORM_OnChar`, not `FORM_OnKeyDown`.
- Stamp annotations: set the rect before `FPDFAnnot_AppendObject`.
- Field highlight is off by default; `set_field_highlight` turns it on.
- Annotations render above form fields (two-pass render, copy changed pixels back).
- Pruned incremental saves (`IncrementalPruner`) and `EncryptDictionary` parsing.
- `FPDF_FORMFILLINFO` / `IPDF_JSPLATFORM` callbacks implemented in Rust
  (`extern "C"`), with the V8 platform initialised once on the PDFium thread.

Render output is BGRA → `gdk::MemoryTexture` (`MemoryFormat::B8g8r8a8Premultiplied`).
- **Exit:** the 23 engine tests ported to `cargo test`, green on plain and V8.

### L2 - Phase 0 PoC on Linux
- `readerdeck-poc open|q1|q2|q3|q4|variants|all`, outputs in `linux/.poc-out/<variant>/`.
- `tools/verify_linux.py`: share code with `verify_android.py` (pull the
  common checks into a module) and verify with qpdf, poppler, mupdf, pyHanko.
- Record the `AFNumber_Format` result on Linux V8. This tells us whether the
  Android difference (finding 1) is Android-specific or affects all non-macOS builds.
- **Exit:** a Q1-Q4 column for Linux plain and V8 added to PHASE1_REPORT.md.

### L3 - Viewer shell
- `AdwApplication`, one window per document, `AdwHeaderBar`, `AdwToolbarView`.
- Page view: `GtkScrolledWindow` over a custom widget that requests tiles
  from the engine thread; render at `scale_factor()` (fractional scaling on Wayland).
- Zoom (Ctrl+scroll, pinch via `GtkGestureZoom`, fit width / fit page), sharp tiles at any zoom.
- Open through `GtkFileDialog` (portal), drag and drop, command line, recent files
  (`GtkRecentManager`), remembered page and zoom per file.
- Password prompt (`AdwAlertDialog` with an entry); unsupported security
  (APS/PubSec) and XFA show a message. There is no Acrobat on Linux, so
  there is no hand-off button.
- `.desktop` file with `MimeType=application/pdf;`, icon, and
  `xdg-mime default` documented (not forced).
- **Exit:** opens the whole generated corpus; 500-page file scrolls smoothly.

### L4 - Sidebar, search and navigation
- Thumbnails (`GtkGridView`, lazy), outline (`GtkListView` over a tree model).
- Search bar (Ctrl+F), hit highlights, next/previous, CJK.

### L5 - Forms and editing
- Mouse and keyboard through `GtkGestureClick`/`GtkEventControllerMotion`/
  `GtkEventControllerKey` → `form_mouse` / `form_key` / `form_type`;
  text input through a `GtkIMContext` so IME and dead keys work.
- Left tool rail (same as macOS/Android): tools, saved signatures, rotate,
  fit width, print, save.
- Markup: highlight, underline, strike-out, ink, note, delete.
- Text on form-less PDFs (stamp).
- Signatures: draw (GtkDrawingArea), type, image (via `gdk-pixbuf`/`glycin`);
  stored in `~/.local/share/readerdeck/signatures/`. Same placement UX as the
  other apps (armed once, movable/resizable overlay, commit/discard rules).
- Page tools from the thumbnail context menu: rotate, delete, move, insert
  blank, import, extract.
- Save / Save As, signed files saved incrementally (pruned) with a banner;
  unsaved-changes prompt on close.

### L6 - Print
- `GtkPrintOperation`: render each page with PDFium at 300 dpi (`printing=true`)
  into a Cairo image surface and paint it on the print context.
- **Exit:** printing to "Print to File" (PDF) matches screen output.

### L7 - Flatpak (other distros)
- `linux/flatpak/local.readerdeck.ReaderDeck.yml` on the GNOME runtime
  (`org.gnome.Platform`), Rust from `org.freedesktop.Sdk.Extension.rust-stable`,
  `libpdfium.so` (V8) shipped in `/app/lib`, cargo sources vendored.
- File access through portals only (`GtkFileDialog`), print through the print portal.
- **Exit:** `flatpak-builder --user --install` works on Fedora; the same
  bundle (`flatpak build-bundle`) installs and opens the corpus on one other
  distro (Ubuntu LTS in a VM or toolbox).

### L8 - Install and report
- `linux/scripts/install.sh` (release build, V8, into `~/.local`), uninstall too.
- README "Linux" section, SPEC table gets a Linux row, PHASE1_REPORT gets the
  Linux column and the feature table with ✓/▲/○.

## Risks and open points

1. **V8 PDFium on Linux:** bigger binary and a JS platform to set up; same
   code paths as macOS, so low risk. Plain stays available.
2. **Fractional scaling (125%/150%) on Wayland:** render at device pixels and
   map clicks through `page_point`/`device_rect` to avoid off-by-one fields.
3. **Key handling:** GTK keyvals must map to PDFium's Windows-style key codes;
   build a table and test it like the Android `FormKey` mapping.
4. **glibc:** a native build from Fedora 45 needs Fedora 45's glibc, so
   other distros either build from source (works thanks to the 1.5 floor)
   or use the Flatpak. The bblanchon PDFium `.so` is built against an old
   sysroot and is not the limiting factor.
