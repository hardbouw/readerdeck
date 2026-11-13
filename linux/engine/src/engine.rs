//! One open PDF. Same API and behaviour as macos PdfEngine.swift and
//! android PdfEngine.kt. Every method hops to the PDFium thread and returns a
//! [`Reply`]: `.await` it on the GTK main loop, or `.wait()` it elsewhere.

use std::cell::RefCell;
use std::collections::HashMap;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};

use crate::doc::{self, Doc};
use crate::types::*;
use crate::worker::{self, Reply};
use crate::{encrypt_dictionary, incremental_pruner};

thread_local! {
    /// Open documents, by engine id. Only touched on the PDFium thread.
    static DOCS: RefCell<HashMap<u64, Doc>> = RefCell::new(HashMap::new());
}

static NEXT_ID: AtomicU64 = AtomicU64::new(1);

/// Which PDFium build is loaded into this process.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PdfiumVariant {
    Plain,
    /// V8 JavaScript + XFA.
    V8,
}

impl PdfiumVariant {
    /// Detected from the loaded library. The plain build ALSO exports
    /// FPDF_LoadXFA (as a stub), so this keys on a V8-only symbol.
    pub fn current() -> Self {
        worker::submit(|| if doc::is_v8() { Self::V8 } else { Self::Plain }).wait()
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Plain => "plain",
            Self::V8 => "v8",
        }
    }
}

pub struct PdfEngine {
    id: u64,
}

impl Default for PdfEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for PdfEngine {
    fn drop(&mut self) {
        let id = self.id;
        worker::submit_detached(move || {
            DOCS.with_borrow_mut(|m| m.remove(&id));
        });
    }
}

impl PdfEngine {
    pub fn new() -> Self {
        Self { id: NEXT_ID.fetch_add(1, Ordering::Relaxed) }
    }

    fn run<T: Send + 'static>(&self, f: impl FnOnce(&mut Doc) -> Result<T> + Send + 'static) -> Reply<Result<T>> {
        let id = self.id;
        worker::submit(move || DOCS.with_borrow_mut(|m| m.get_mut(&id).map_or(Err(EngineError::NotOpen), f)))
    }

    fn run_or<T: Send + 'static>(&self, default: T, f: impl FnOnce(&mut Doc) -> T + Send + 'static) -> Reply<T> {
        let id = self.id;
        worker::submit(move || DOCS.with_borrow_mut(|m| m.get_mut(&id).map_or(default, f)))
    }

    // ------------------------------------------------------------ open

    pub fn open_file(&self, path: &Path, password: Option<&str>) -> Reply<OpenResult> {
        match std::fs::read(path) {
            Ok(data) => self.open(data, password),
            Err(_) => {
                let id = self.id;
                worker::submit(move || {
                    DOCS.with_borrow_mut(|m| m.remove(&id));
                    OpenResult::Other { code: 2 }
                })
            }
        }
    }

    pub fn open(&self, data: Vec<u8>, password: Option<&str>) -> Reply<OpenResult> {
        let id = self.id;
        let password = password.map(str::to_owned);
        worker::submit(move || {
            DOCS.with_borrow_mut(|m| m.remove(&id));
            let has_password = password.as_deref().is_some_and(|p| !p.is_empty());
            // Kept for UnsupportedSecurity: PDFium reports nothing for those files.
            let probe = data.clone();
            match Doc::open(data, password) {
                Ok(d) => {
                    DOCS.with_borrow_mut(|m| m.insert(id, d));
                    OpenResult::Ok
                }
                Err(4) if has_password => OpenResult::WrongPassword,
                Err(4) => OpenResult::PasswordRequired,
                Err(5) => OpenResult::UnsupportedSecurity { filter: encrypt_dictionary::parse(&probe).map(|s| s.filter.name().to_string()) },
                Err(3) => OpenResult::Corrupt,
                Err(code) => OpenResult::Other { code },
            }
        })
    }

    pub fn close(&self) -> Reply<()> {
        let id = self.id;
        worker::submit(move || {
            DOCS.with_borrow_mut(|m| m.remove(&id));
        })
    }

    // ------------------------------------------------------------ info

    pub fn page_count(&self) -> Reply<usize> {
        self.run_or(0, |d| d.page_count())
    }

    /// Page size in points (width, height), rotation applied.
    pub fn page_size(&self, index: usize) -> Reply<Result<(f64, f64)>> {
        self.run(move |d| d.page_size(index))
    }

    pub fn form_type(&self) -> Reply<FormType> {
        self.run_or(FormType::None, |d| d.form_type())
    }

    pub fn xfa_loaded(&self) -> Reply<bool> {
        self.run_or(false, |d| d.xfa_loaded)
    }

    pub fn is_signed(&self) -> Reply<bool> {
        self.run_or(false, |d| d.signature_count() > 0)
    }

    pub fn metadata(&self, key: &str) -> Reply<Option<String>> {
        let key = key.to_owned();
        self.run_or(None, move |d| Some(d.meta_text(&key)).filter(|s| !s.is_empty()))
    }

    pub fn security_info(&self) -> Reply<SecurityInfo> {
        self.run_or(SecurityInfo::NONE, |d| {
            let mut info = encrypt_dictionary::parse(d.source()).unwrap_or(SecurityInfo::NONE);
            info.pdfium_revision = Some(d.security_revision());
            info
        })
    }

    /// Security info straight from file bytes (no PDFium; works for files
    /// PDFium refuses).
    pub fn security_info_of(data: &[u8]) -> Option<SecurityInfo> {
        encrypt_dictionary::parse(data)
    }

    // ------------------------------------------------------------ render

    pub fn render_page(&self, index: usize, width_px: usize, height_px: usize) -> Reply<Result<RenderedPage>> {
        self.render_tile(index, width_px, height_px, 0, 0, width_px, height_px, false)
    }

    /// Renders `width x height` pixels of the page laid out at
    /// `page_width_px x page_height_px`, starting at (`x`, `y`).
    #[allow(clippy::too_many_arguments)]
    pub fn render_tile(
        &self,
        index: usize,
        page_width_px: usize,
        page_height_px: usize,
        x: usize,
        y: usize,
        width: usize,
        height: usize,
        printing: bool,
    ) -> Reply<Result<RenderedPage>> {
        self.run(move |d| d.render(index, page_width_px as i32, page_height_px as i32, x as i32, y as i32, width, height, printing))
    }

    // ------------------------------------------------------------ forms

    pub fn list_form_fields(&self, page: usize) -> Reply<Result<Vec<FormField>>> {
        self.run(move |d| d.list_fields(page))
    }

    pub fn list_all_form_fields(&self) -> Reply<Result<Vec<FormField>>> {
        self.run(|d| {
            let mut all = Vec::new();
            for p in 0..d.page_count() {
                all.extend(d.list_fields(p)?);
            }
            Ok(all)
        })
    }

    pub fn set_field_value(&self, name: &str, value: FieldValue) -> Reply<Result<()>> {
        let name = name.to_owned();
        self.run(move |d| d.set_field_value(&name, &value))
    }

    pub fn field_at(&self, page: usize, at: Point) -> Reply<Option<FieldType>> {
        self.run_or(None, move |d| d.field_at(page, at.x, at.y))
    }

    /// Mouse event in page points.
    pub fn form_mouse(&self, kind: MouseKind, page: usize, at: Point) -> Reply<bool> {
        self.run_or(false, move |d| d.form_mouse(page, kind, at.x, at.y))
    }

    pub fn focused_page(&self) -> Reply<Option<usize>> {
        self.run_or(None, |d| d.focused_page())
    }

    pub fn form_key(&self, key: FormKey, page: usize) -> Reply<bool> {
        self.run_or(false, move |d| d.form_key(page, key))
    }

    pub fn form_type_text(&self, text: &str, page: usize) -> Reply<bool> {
        let text = text.to_owned();
        self.run_or(false, move |d| d.form_type_text(page, &text))
    }

    pub fn kill_form_focus(&self) -> Reply<()> {
        self.run_or((), |d| d.kill_focus())
    }

    /// Acrobat-style tint on fillable fields; None = off (default).
    pub fn set_field_highlight(&self, color: Option<Rgba>) -> Reply<()> {
        self.run_or((), move |d| d.set_field_highlight(color))
    }

    // ------------------------------------------------------------ save

    /// Full rewrite, or incremental update. With `prune_unchanged`, objects
    /// PDFium re-wrote without change are dropped (keeps signatures valid
    /// under strict validators; Phase 0 Q3).
    pub fn save_data(&self, incremental: bool, prune_unchanged: bool) -> Reply<Result<Vec<u8>>> {
        self.run(move |d| {
            let raw = d.save_raw(incremental)?;
            if !incremental || !prune_unchanged {
                return Ok(raw);
            }
            let Some(reference) = reference_save(d) else { return Ok(raw) };
            Ok(incremental_pruner::prune(d.source(), &raw, &reference).unwrap_or(raw))
        })
    }

    /// Saves to `path` atomically (temporary file + rename).
    pub fn save_file(&self, path: &Path, incremental: bool) -> Reply<Result<()>> {
        let path = path.to_owned();
        self.run(move |d| {
            let raw = d.save_raw(incremental)?;
            let data = if incremental {
                reference_save(d).and_then(|r| incremental_pruner::prune(d.source(), &raw, &r)).unwrap_or(raw)
            } else {
                raw
            };
            let tmp = path.with_extension("readerdeck-tmp");
            std::fs::write(&tmp, &data)
                .and_then(|_| std::fs::rename(&tmp, &path))
                .map_err(|e| EngineError::Failed(format!("write {}: {e}", path.display())))
        })
    }

    // ------------------------------------------------------------ text & search

    pub fn text(&self, page: usize) -> Reply<String> {
        self.run_or(String::new(), move |d| d.text(page, 0, None))
    }

    pub fn text_range(&self, page: usize, start: usize, count: usize) -> Reply<String> {
        self.run_or(String::new(), move |d| d.text(page, start, Some(count)))
    }

    pub fn char_index(&self, page: usize, at: Point) -> Reply<Option<usize>> {
        self.char_index_within(page, at, 6.0)
    }

    /// Nearest character within `tolerance` points (selections that overshoot the text).
    pub fn char_index_within(&self, page: usize, at: Point, tolerance: f64) -> Reply<Option<usize>> {
        self.run_or(None, move |d| d.char_index_at(page, at.x, at.y, tolerance))
    }

    pub fn text_rects(&self, page: usize, start: usize, count: usize) -> Reply<Vec<PageRect>> {
        self.run_or(Vec::new(), move |d| d.text_rects(page, start, count))
    }

    pub fn search(&self, query: &str, match_case: bool, whole_word: bool) -> Reply<Vec<SearchHit>> {
        let query = query.to_owned();
        self.run_or(Vec::new(), move |d| {
            let limit = 2000;
            let mut hits = Vec::new();
            if query.is_empty() {
                return hits;
            }
            for p in 0..d.page_count() {
                for (start, count) in d.search_page(p, &query, match_case, whole_word) {
                    if hits.len() >= limit {
                        return hits;
                    }
                    let ctx_start = start.saturating_sub(30);
                    let context = d.text(p, ctx_start, Some(start - ctx_start + count + 30)).replace("\r\n", " ").replace('\n', " ");
                    hits.push(SearchHit { page: p, char_index: start, char_count: count, rects: d.text_rects(p, start, count), context });
                }
            }
            hits
        })
    }

    pub fn outline(&self) -> Reply<Vec<OutlineItem>> {
        self.run_or(Vec::new(), |d| d.outline())
    }

    // ------------------------------------------------------------ page tools

    pub fn page_rotation(&self, page: usize) -> Reply<Result<i32>> {
        self.run(move |d| d.rotation(page))
    }

    pub fn rotate_page(&self, page: usize, quarter_turns: i32) -> Reply<Result<()>> {
        self.run(move |d| d.rotate(page, quarter_turns))
    }

    pub fn delete_page(&self, page: usize) -> Reply<Result<()>> {
        self.run(move |d| d.delete_page(page))
    }

    pub fn move_pages(&self, pages: &[usize], to: usize) -> Reply<Result<()>> {
        let pages = pages.to_vec();
        self.run(move |d| d.move_pages(&pages, to))
    }

    /// Default size: A4.
    pub fn insert_blank_page(&self, at: usize, size: Option<(f64, f64)>) -> Reply<Result<()>> {
        let (w, h) = size.unwrap_or((595.28, 841.89));
        self.run(move |d| {
            d.insert_blank_page(at, w, h);
            refresh_xfa_page_cache(d)
        })
    }

    /// Imports `pages` (all when None) of another PDF at `at`; returns the count.
    pub fn import_pages(&self, data: Vec<u8>, password: Option<&str>, pages: Option<Vec<usize>>, at: usize) -> Reply<Result<usize>> {
        let password = password.map(str::to_owned);
        self.run(move |d| {
            let src = Doc::open(data, password).map_err(|_| EngineError::Failed("cannot open source".into()))?;
            let list = pages.unwrap_or_else(|| (0..src.page_count()).collect());
            d.import_pages(&src, &list, at)?;
            refresh_xfa_page_cache(d)?;
            Ok(list.len())
        })
    }

    pub fn extract_pages(&self, pages: &[usize]) -> Reply<Result<Vec<u8>>> {
        let pages = pages.to_vec();
        self.run(move |d| d.extract_pages(&pages))
    }

    // ------------------------------------------------------------ annotations

    pub fn annotations(&self, page: usize) -> Reply<Result<Vec<AnnotationInfo>>> {
        self.run(move |d| d.annotations(page))
    }

    pub fn remove_annotation(&self, page: usize, index: usize) -> Reply<Result<()>> {
        self.run(move |d| d.remove_annotation(page, index))
    }

    /// Default colour: yellow for highlight, red otherwise.
    pub fn add_markup(&self, kind: MarkupKind, page: usize, rects: &[PageRect], color: Option<Rgba>) -> Reply<Result<()>> {
        let rects = rects.to_vec();
        let color = color.unwrap_or(if kind == MarkupKind::Highlight { Rgba::HIGHLIGHT } else { Rgba::RED });
        self.run(move |d| d.add_markup(page, kind, &rects, color))
    }

    pub fn add_ink(&self, page: usize, strokes: Vec<Vec<Point>>, color: Option<Rgba>, width: f32) -> Reply<Result<()>> {
        self.run(move |d| d.add_ink(page, &strokes, color.unwrap_or(Rgba::INK), width))
    }

    pub fn add_note(&self, page: usize, at: Point, text: &str) -> Reply<Result<()>> {
        let text = text.to_owned();
        self.run(move |d| d.add_note(page, at, &text, Rgba::HIGHLIGHT))
    }

    /// Text stamp (filling form-less PDFs). `origin` = first baseline, page points.
    pub fn add_text(&self, page: usize, text: &str, origin: Point, font_size: f64, color: Rgba) -> Reply<Result<PageRect>> {
        let text = text.to_owned();
        self.run(move |d| d.add_text(page, &text, origin, font_size, color))
    }

    /// Image stamp (saved signatures): straight-alpha BGRA, `width * 4` bytes per row.
    pub fn add_image(&self, page: usize, bgra: Vec<u8>, width: usize, height: usize, rect: PageRect) -> Reply<Result<()>> {
        self.run(move |d| d.add_image(page, &bgra, width, height, rect))
    }

    // ------------------------------------------------------------ coordinates

    /// Device pixel (top-left origin of a page laid out at w x h) -> page points.
    pub fn page_point(&self, page: usize, size_px: (usize, usize), device: Point) -> Reply<Option<Point>> {
        self.run_or(None, move |d| d.device_to_page(page, size_px.0 as i32, size_px.1 as i32, device.x.round() as i32, device.y.round() as i32))
    }

    /// Page rect (points) -> device rect (top-left origin).
    pub fn device_rect(&self, page: usize, size_px: (usize, usize), rect: PageRect) -> Reply<Option<DeviceRect>> {
        self.run_or(None, move |d| {
            let (w, h) = (size_px.0 as i32, size_px.1 as i32);
            let a = d.page_to_device(page, w, h, rect.left, rect.top)?;
            let b = d.page_to_device(page, w, h, rect.right, rect.bottom)?;
            let (x0, y0) = (a.0.min(b.0), a.1.min(b.1));
            Some(DeviceRect { x: x0 as f64, y: y0 as f64, width: (a.0.max(b.0) - x0) as f64, height: (a.1.max(b.1) - y0) as f64 })
        })
    }

    /// Batch of `device_rect` in one hop (overlays: search hits, selections).
    pub fn device_rects(&self, page: usize, size_px: (usize, usize), rects: Vec<PageRect>) -> Reply<Vec<DeviceRect>> {
        self.run_or(Vec::new(), move |d| {
            let (w, h) = (size_px.0 as i32, size_px.1 as i32);
            rects
                .iter()
                .filter_map(|r| {
                    let a = d.page_to_device(page, w, h, r.left, r.top)?;
                    let b = d.page_to_device(page, w, h, r.right, r.bottom)?;
                    let (x0, y0) = (a.0.min(b.0), a.1.min(b.1));
                    Some(DeviceRect { x: x0 as f64, y: y0 as f64, width: (a.0.max(b.0) - x0) as f64, height: (a.1.max(b.1) - y0) as f64 })
                })
                .collect()
        })
    }

    /// Batch of `page_point` in one hop (ink strokes, placements).
    pub fn page_points(&self, page: usize, size_px: (usize, usize), device: Vec<Point>) -> Reply<Vec<Point>> {
        self.run_or(Vec::new(), move |d| {
            device
                .iter()
                .filter_map(|p| d.device_to_page(page, size_px.0 as i32, size_px.1 as i32, p.x.round() as i32, p.y.round() as i32))
                .collect()
        })
    }
}

/// V8/XFA builds keep a per-index page cache in the XFA context that
/// FPDFPage_New and FPDF_ImportPagesByIndex do not update, so FPDF_LoadPage
/// would return the page that used to be at that index (the saved page tree
/// is right). Reopen from an incremental save of the current state: that
/// rebuilds every cache, and the bytes still start with the original file, so
/// later incremental saves keep existing signatures valid.
fn refresh_xfa_page_cache(d: &mut Doc) -> Result<()> {
    if !doc::is_xfa_build() {
        return Ok(());
    }
    let data = d.save_raw(true)?;
    let mut reopened = Doc::open(data, d.password.clone()).map_err(|code| EngineError::Failed(format!("reopen after page insert failed ({code})")))?;
    reopened.set_field_highlight(d.highlight);
    *d = reopened;
    Ok(())
}

/// Incremental save of a pristine copy after parsing the same pages.
fn reference_save(d: &Doc) -> Option<Vec<u8>> {
    let mut reference = Doc::open(d.source().to_vec(), d.password.clone()).ok()?;
    let count = reference.page_count();
    for i in d.touched_pages() {
        if i < count {
            reference.touch_page(i, d.has_text_page(i));
        }
    }
    reference.save_raw(true).ok()
}
