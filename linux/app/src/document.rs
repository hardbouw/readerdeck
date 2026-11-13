//! One open PDF in a window: the engine, where it came from, and per-page
//! geometry. Counterpart of DocumentModel.swift (the non-UI part).

use std::cell::{Cell, RefCell};
use std::path::{Path, PathBuf};

use readerdeck_engine::*;

/// Reference layout for coordinate conversions: a page laid out 10000 px wide.
const REF_W: f64 = 10_000.0;

/// Where a page is: its size in points (rotation applied) and the affine map
/// from page fractions (0..1, top-left origin, as on screen) to PDF page
/// points. Computed once per page with PDFium (so rotation and crop box
/// offsets are right) and then used synchronously for every pointer event
/// and overlay.
#[derive(Debug, Clone, Copy)]
pub struct PageGeom {
    pub width: f64,
    pub height: f64,
    origin: Point,
    ex: Point,
    ey: Point,
}

/// Rectangle in page fractions (top-left origin).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct FRect {
    pub x: f64,
    pub y: f64,
    pub w: f64,
    pub h: f64,
}

impl FRect {
    pub fn contains(&self, fx: f64, fy: f64) -> bool {
        fx >= self.x && fx <= self.x + self.w && fy >= self.y && fy <= self.y + self.h
    }
}

impl PageGeom {
    fn ref_size(width: f64, height: f64) -> (usize, usize) {
        (REF_W as usize, (REF_W * height / width).round().max(1.0) as usize)
    }

    pub fn to_page(self, fx: f64, fy: f64) -> Point {
        Point::new(self.origin.x + self.ex.x * fx + self.ey.x * fy, self.origin.y + self.ex.y * fx + self.ey.y * fy)
    }

    pub fn to_frac(self, p: Point) -> (f64, f64) {
        let det = self.ex.x * self.ey.y - self.ey.x * self.ex.y;
        if det.abs() < 1e-9 {
            return (0.0, 0.0);
        }
        let (dx, dy) = (p.x - self.origin.x, p.y - self.origin.y);
        ((dx * self.ey.y - self.ey.x * dy) / det, (self.ex.x * dy - dx * self.ex.y) / det)
    }

    pub fn rect_to_frac(&self, r: &PageRect) -> FRect {
        let (ax, ay) = self.to_frac(Point::new(r.left, r.top));
        let (bx, by) = self.to_frac(Point::new(r.right, r.bottom));
        FRect { x: ax.min(bx), y: ay.min(by), w: (ax - bx).abs(), h: (ay - by).abs() }
    }

    pub fn frac_to_rect(&self, f: &FRect) -> PageRect {
        let a = self.to_page(f.x, f.y);
        let b = self.to_page(f.x + f.w, f.y + f.h);
        PageRect::new(a.x, a.y, b.x, b.y)
    }
}

pub struct Document {
    pub engine: PdfEngine,
    pub path: RefCell<Option<PathBuf>>,
    pub password: RefCell<Option<String>>,
    pub pages: RefCell<Vec<PageGeom>>,
    pub signed: Cell<bool>,
    pub dirty: Cell<bool>,
    pub form_type: Cell<FormType>,
    /// Bumped whenever page content changes; renders and thumbnails are keyed by it.
    pub generation: Cell<u64>,
}

impl Document {
    pub fn new() -> Self {
        Self {
            engine: PdfEngine::new(),
            path: RefCell::new(None),
            password: RefCell::new(None),
            pages: RefCell::new(Vec::new()),
            signed: Cell::new(false),
            dirty: Cell::new(false),
            form_type: Cell::new(FormType::None),
            generation: Cell::new(1),
        }
    }

    pub fn is_open(&self) -> bool {
        self.path.borrow().is_some()
    }

    pub fn page_count(&self) -> usize {
        self.pages.borrow().len()
    }

    pub fn geom(&self, page: usize) -> Option<PageGeom> {
        self.pages.borrow().get(page).copied()
    }

    pub fn bump(&self) {
        self.generation.set(self.generation.get() + 1);
    }

    pub fn title(&self) -> String {
        self.path.borrow().as_ref().and_then(|p| p.file_name()).map_or("ReaderDeck".into(), |n| n.to_string_lossy().into_owned())
    }

    pub async fn open(&self, path: &Path, password: Option<&str>) -> OpenResult {
        let r = self.engine.open_file(path, password).await;
        if r == OpenResult::Ok {
            *self.path.borrow_mut() = Some(path.to_owned());
            *self.password.borrow_mut() = password.map(str::to_owned);
            self.signed.set(self.engine.is_signed().await);
            self.form_type.set(self.engine.form_type().await);
            self.dirty.set(false);
            if self.form_type.get() != FormType::None {
                self.engine.set_field_highlight(Some(Rgba::new(204, 215, 255, 100))).await;
            }
            self.load_geometry().await;
        }
        r
    }

    /// Re-reads page sizes and transforms (after open and page tools).
    pub async fn load_geometry(&self) {
        let n = self.engine.page_count().await;
        // Queue every request first: they run back to back on the PDFium thread.
        let sizes: Vec<_> = (0..n).map(|i| self.engine.page_size(i)).collect();
        let mut dims = Vec::with_capacity(n);
        for s in sizes {
            dims.push(s.await.unwrap_or((612.0, 792.0)));
        }
        let corners: Vec<_> = dims
            .iter()
            .enumerate()
            .map(|(i, &(w, h))| {
                let (rw, rh) = PageGeom::ref_size(w, h);
                let (rw, rh) = (rw as f64, rh as f64);
                self.engine.page_points(i, PageGeom::ref_size(w, h), vec![Point::new(0.0, 0.0), Point::new(rw, 0.0), Point::new(0.0, rh)])
            })
            .collect();
        let mut pages = Vec::with_capacity(n);
        for ((w, h), c) in dims.into_iter().zip(corners) {
            let c = c.await;
            let geom = if c.len() == 3 {
                PageGeom {
                    width: w,
                    height: h,
                    origin: c[0],
                    ex: Point::new(c[1].x - c[0].x, c[1].y - c[0].y),
                    ey: Point::new(c[2].x - c[0].x, c[2].y - c[0].y),
                }
            } else {
                PageGeom { width: w, height: h, origin: Point::new(0.0, h), ex: Point::new(w, 0.0), ey: Point::new(0.0, -h) }
            };
            pages.push(geom);
        }
        *self.pages.borrow_mut() = pages;
        self.bump();
    }

    /// Saves, then reopens from the saved file so engine state matches the
    /// disk. Signed files are always saved incrementally (pruned), which keeps
    /// existing signatures valid.
    pub async fn save_to(&self, path: &Path) -> Result<()> {
        let incremental = self.signed.get();
        self.engine.save_file(path, incremental).await?;
        let password = self.password.borrow().clone();
        match self.engine.open_file(path, password.as_deref()).await {
            OpenResult::Ok => {}
            other => return Err(EngineError::Failed(format!("saved, but reopening failed: {}", other.label()))),
        }
        if self.form_type.get() != FormType::None {
            self.engine.set_field_highlight(Some(Rgba::new(204, 215, 255, 100))).await;
        }
        *self.path.borrow_mut() = Some(path.to_owned());
        self.dirty.set(false);
        self.bump();
        Ok(())
    }
}
