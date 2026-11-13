//! The page view: all pages in one scrolling column. Counterpart of
//! Canvas.swift. Each page is an Overlay of
//!   - a Picture with the page rendered at device pixels (sharp at any
//!     fractional scale),
//!   - a Picture with a full-resolution tile of the visible part when the
//!     whole page would be too large to render (high zoom),
//!   - a DrawingArea on top for overlays (search hits, selection preview,
//!     ink, signature placement) and pointer input.
//!
//! Renders run on the PDFium thread; only visible pages are rendered.

use std::cell::{Cell, RefCell};
use std::rc::{Rc, Weak};

use adw::prelude::*;
use gtk::{gdk, glib};
use readerdeck_engine::*;

use crate::document::{Document, FRect};
use crate::signatures::Signature;

const MARGIN: i32 = 16;
const SPACING: i32 = 16;
/// 100% zoom = actual size on a 96 dpi screen.
const PX_PER_PT: f64 = 96.0 / 72.0;
/// Larger full-page renders switch to a lower-resolution base plus a sharp tile.
const MAX_PAGE_PX: f64 = 16.0e6;
const TILE_GRID: f64 = 512.0;
/// Markup drags snap to the nearest character within this distance (points).
const SNAP_PT: f64 = 30.0;
pub const MIN_ZOOM: f64 = 0.1;
pub const MAX_ZOOM: f64 = 8.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Tool {
    Select,
    Highlight,
    Underline,
    StrikeOut,
    Ink,
    Note,
    Text,
}

impl Tool {
    pub fn id(self) -> &'static str {
        match self {
            Tool::Select => "select",
            Tool::Highlight => "highlight",
            Tool::Underline => "underline",
            Tool::StrikeOut => "strikeout",
            Tool::Ink => "ink",
            Tool::Note => "note",
            Tool::Text => "text",
        }
    }

    pub fn from_id(s: &str) -> Tool {
        match s {
            "highlight" => Tool::Highlight,
            "underline" => Tool::Underline,
            "strikeout" => Tool::StrikeOut,
            "ink" => Tool::Ink,
            "note" => Tool::Note,
            "text" => Tool::Text,
            _ => Tool::Select,
        }
    }

    fn markup(self) -> Option<MarkupKind> {
        match self {
            Tool::Highlight => Some(MarkupKind::Highlight),
            Tool::Underline => Some(MarkupKind::Underline),
            Tool::StrikeOut => Some(MarkupKind::StrikeOut),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Fit {
    None,
    Width,
    Page,
}

/// What a render is for; a finished render is shown only if still wanted.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct RenderKey {
    generation: u64,
    page_w: usize,
    page_h: usize,
    x: usize,
    y: usize,
    w: usize,
    h: usize,
}

struct Slot {
    overlay: gtk::Overlay,
    picture: gtk::Picture,
    tile: gtk::Picture,
    layer: gtk::DrawingArea,
    base_key: Option<RenderKey>,
    base_inflight: Option<RenderKey>,
    tile_key: Option<RenderKey>,
    tile_inflight: Option<RenderKey>,
}

/// A signature dropped on a page, still movable (not yet in the PDF).
pub struct Placement {
    pub page: usize,
    pub signature: Rc<Signature>,
    pub rect: FRect,
}

#[derive(Default)]
enum Drag {
    #[default]
    None,
    Form { page: usize },
    Markup { page: usize, start: (f64, f64), end: (f64, f64), preview: Vec<FRect> },
    Ink { page: usize, points: Vec<(f64, f64)> },
    Click { page: usize, at: (f64, f64) },
    MovePlacement { start: FRect, at: (f64, f64) },
    ResizePlacement { start: FRect, at: (f64, f64) },
}

type Handler<A> = Option<Box<dyn Fn(A)>>;
type MessageHandler = Option<Box<dyn Fn(&str)>>;

#[derive(Default)]
struct Callbacks {
    page_changed: Handler<usize>,
    zoom_changed: Handler<f64>,
    edited: Option<Box<dyn Fn()>>,
    ask_text: Handler<(Tool, usize, Point)>,
    message: MessageHandler,
}

pub struct PageView {
    pub widget: gtk::ScrolledWindow,
    column: gtk::Box,
    doc: Rc<Document>,
    slots: RefCell<Vec<Slot>>,
    zoom: Cell<f64>,
    fit: Cell<Fit>,
    tool: Cell<Tool>,
    current: Cell<usize>,
    pending_scroll: Cell<Option<(usize, f64)>>,
    hits: RefCell<Vec<(SearchHit, Vec<FRect>)>>,
    current_hit: Cell<Option<usize>>,
    drag: RefCell<Drag>,
    placement: RefCell<Option<Placement>>,
    armed: RefCell<Option<Rc<Signature>>>,
    form_focus: Cell<Option<usize>>,
    key: gtk::EventControllerKey,
    im: gtk::IMMulticontext,
    callbacks: RefCell<Callbacks>,
    update_queued: Cell<bool>,
    me: Weak<PageView>,
}

fn texture(page: RenderedPage) -> gdk::Texture {
    let (w, h, stride) = (page.width as i32, page.height as i32, page.stride);
    gdk::MemoryTexture::new(w, h, gdk::MemoryFormat::B8g8r8a8Premultiplied, &glib::Bytes::from_owned(page.bgra), stride).upcast()
}

impl PageView {
    pub fn new(doc: Rc<Document>) -> Rc<Self> {
        let column = gtk::Box::builder()
            .orientation(gtk::Orientation::Vertical)
            .spacing(SPACING)
            .halign(gtk::Align::Center)
            .margin_top(MARGIN)
            .margin_bottom(MARGIN)
            .margin_start(MARGIN)
            .margin_end(MARGIN)
            .build();
        let widget = gtk::ScrolledWindow::builder().child(&column).hexpand(true).vexpand(true).build();
        widget.add_css_class("readerdeck-pages");
        let key = gtk::EventControllerKey::new();
        key.set_propagation_phase(gtk::PropagationPhase::Capture);
        let im = gtk::IMMulticontext::new();
        let view = Rc::new_cyclic(|me| PageView {
            me: me.clone(),
            widget,
            column,
            doc,
            slots: RefCell::new(Vec::new()),
            zoom: Cell::new(1.0),
            fit: Cell::new(Fit::Width),
            tool: Cell::new(Tool::Select),
            current: Cell::new(0),
            pending_scroll: Cell::new(None),
            hits: RefCell::new(Vec::new()),
            current_hit: Cell::new(None),
            drag: RefCell::new(Drag::None),
            placement: RefCell::new(None),
            armed: RefCell::new(None),
            form_focus: Cell::new(None),
            key,
            im,
            callbacks: RefCell::default(),
            update_queued: Cell::new(false),
        });
        view.connect_signals();
        view
    }

    fn connect_signals(self: &Rc<Self>) {
        let weak = Rc::downgrade(self);
        let vadj = self.widget.vadjustment();
        {
            let weak = weak.clone();
            vadj.connect_value_changed(move |_| {
                if let Some(v) = weak.upgrade() {
                    v.queue_update();
                }
            });
        }
        {
            let weak = weak.clone();
            vadj.connect_changed(move |_| {
                if let Some(v) = weak.upgrade() {
                    v.apply_pending_scroll();
                    v.queue_update();
                }
            });
        }
        {
            let weak = weak.clone();
            self.widget.hadjustment().connect_value_changed(move |_| {
                if let Some(v) = weak.upgrade() {
                    v.queue_update();
                }
            });
        }
        {
            // Viewport width changes: refit.
            let weak = weak.clone();
            self.widget.hadjustment().connect_notify_local(Some("page-size"), move |_, _| {
                if let Some(v) = weak.upgrade() {
                    v.refit();
                }
            });
        }
        {
            let weak = weak.clone();
            self.widget.vadjustment().connect_notify_local(Some("page-size"), move |_, _| {
                if let Some(v) = weak.upgrade()
                    && v.fit.get() == Fit::Page
                {
                    v.refit();
                }
            });
        }
        {
            // Monitor scale changes (moving between screens): re-render.
            let weak = weak.clone();
            self.widget.connect_scale_factor_notify(move |_| {
                if let Some(v) = weak.upgrade() {
                    v.queue_update();
                }
            });
        }

        // Ctrl+scroll zoom
        let scroll = gtk::EventControllerScroll::new(gtk::EventControllerScrollFlags::VERTICAL);
        scroll.set_propagation_phase(gtk::PropagationPhase::Capture);
        {
            let weak = weak.clone();
            scroll.connect_scroll(move |c, _, dy| {
                let Some(v) = weak.upgrade() else { return glib::Propagation::Proceed };
                if c.current_event_state().contains(gdk::ModifierType::CONTROL_MASK) {
                    v.set_zoom(v.zoom.get() * if dy < 0.0 { 1.1 } else { 1.0 / 1.1 });
                    return glib::Propagation::Stop;
                }
                glib::Propagation::Proceed
            });
        }
        self.widget.add_controller(scroll);

        // Pinch zoom
        let pinch = gtk::GestureZoom::new();
        let start_zoom = Rc::new(Cell::new(1.0));
        {
            let (weak, start_zoom) = (weak.clone(), start_zoom.clone());
            pinch.connect_begin(move |_, _| {
                if let Some(v) = weak.upgrade() {
                    start_zoom.set(v.zoom.get());
                }
            });
        }
        {
            let weak = weak.clone();
            pinch.connect_scale_changed(move |_, s| {
                if let Some(v) = weak.upgrade() {
                    v.set_zoom(start_zoom.get() * s);
                }
            });
        }
        self.widget.add_controller(pinch);

        // Keyboard: form fields (through the input method) and the placement.
        self.im.set_client_widget(Some(&self.widget));
        {
            let weak = weak.clone();
            self.im.connect_commit(move |_, text| {
                if let Some(v) = weak.upgrade()
                    && let Some(page) = v.form_focus.get()
                {
                    let r = v.doc.engine.form_type_text(text, page);
                    v.after_form_input(r);
                }
            });
        }
        {
            let weak = weak.clone();
            self.key.connect_key_pressed(move |c, key, _, state| {
                let Some(v) = weak.upgrade() else { return glib::Propagation::Proceed };
                v.key_pressed(c, key, state)
            });
        }
        self.widget.add_controller(self.key.clone());
    }

    // ------------------------------------------------------------ callbacks

    pub fn on_page_changed(&self, f: impl Fn(usize) + 'static) {
        self.callbacks.borrow_mut().page_changed = Some(Box::new(f));
    }
    pub fn on_zoom_changed(&self, f: impl Fn(f64) + 'static) {
        self.callbacks.borrow_mut().zoom_changed = Some(Box::new(f));
    }
    pub fn on_edited(&self, f: impl Fn() + 'static) {
        self.callbacks.borrow_mut().edited = Some(Box::new(f));
    }
    pub fn on_ask_text(&self, f: impl Fn(Tool, usize, Point) + 'static) {
        self.callbacks.borrow_mut().ask_text = Some(Box::new(move |(t, p, at)| f(t, p, at)));
    }
    pub fn on_message(&self, f: impl Fn(&str) + 'static) {
        self.callbacks.borrow_mut().message = Some(Box::new(f));
    }

    fn edited(&self) {
        self.doc.dirty.set(true);
        self.doc.bump();
        self.queue_update();
        if let Some(f) = &self.callbacks.borrow().edited {
            f();
        }
    }

    fn message(&self, s: &str) {
        if let Some(f) = &self.callbacks.borrow().message {
            f(s);
        }
    }

    // ------------------------------------------------------------ layout

    /// Rebuilds the page widgets (after open and page tools).
    pub fn reload(self: &Rc<Self>) {
        while let Some(c) = self.column.first_child() {
            self.column.remove(&c);
        }
        let n = self.doc.page_count();
        let mut slots = Vec::with_capacity(n);
        for i in 0..n {
            let picture = gtk::Picture::builder().can_shrink(true).content_fit(gtk::ContentFit::Fill).build();
            let tile = gtk::Picture::builder().can_shrink(true).content_fit(gtk::ContentFit::Fill).halign(gtk::Align::Start).valign(gtk::Align::Start).visible(false).build();
            let layer = gtk::DrawingArea::builder().focusable(true).build();
            let overlay = gtk::Overlay::builder().child(&picture).css_classes(["readerdeck-page"]).overflow(gtk::Overflow::Hidden).build();
            overlay.add_overlay(&tile);
            overlay.add_overlay(&layer);
            overlay.set_halign(gtk::Align::Center);
            self.connect_page_input(i, &layer);
            let weak = Rc::downgrade(self);
            layer.set_draw_func(move |_, cr, w, h| {
                if let Some(v) = weak.upgrade() {
                    v.draw_overlay(i, cr, w as f64, h as f64);
                }
            });
            self.column.append(&overlay);
            slots.push(Slot { overlay, picture, tile, layer, base_key: None, base_inflight: None, tile_key: None, tile_inflight: None });
        }
        *self.slots.borrow_mut() = slots;
        self.hits.borrow_mut().clear();
        self.current_hit.set(None);
        self.form_focus.set(None);
        self.key.set_im_context(None::<&gtk::IMContext>);
        self.relayout();
        let cur = self.current.get().min(n.saturating_sub(1));
        self.go_to_page(cur);
    }

    fn page_px(&self, page: usize) -> (i32, i32) {
        let g = self.doc.geom(page);
        let z = self.zoom.get() * PX_PER_PT;
        g.map_or((100, 100), |g| ((g.width * z).round().max(1.0) as i32, (g.height * z).round().max(1.0) as i32))
    }

    fn relayout(&self) {
        let slots = self.slots.borrow();
        for (i, s) in slots.iter().enumerate() {
            let (w, h) = self.page_px(i);
            s.overlay.set_size_request(w, h);
            s.layer.queue_draw();
        }
        drop(slots);
        self.queue_update();
    }

    /// Top of page `i` in column coordinates (layout is deterministic).
    fn page_top(&self, page: usize) -> f64 {
        (MARGIN + (0..page).map(|i| self.page_px(i).1 + SPACING).sum::<i32>()) as f64
    }

    pub fn zoom(&self) -> f64 {
        self.zoom.get()
    }

    pub fn fit(&self) -> Fit {
        self.fit.get()
    }

    pub fn set_fit(self: &Rc<Self>, fit: Fit) {
        self.fit.set(fit);
        self.refit();
    }

    fn refit(&self) {
        let fit = self.fit.get();
        if fit == Fit::None || self.doc.page_count() == 0 {
            return;
        }
        let vw = self.widget.hadjustment().page_size();
        let vh = self.widget.vadjustment().page_size();
        if vw < 50.0 {
            return;
        }
        let pages = self.doc.pages.borrow();
        let maxw = pages.iter().map(|g| g.width).fold(1.0, f64::max);
        let cur = pages.get(self.current.get()).copied();
        drop(pages);
        let mut z = (vw - 2.0 * MARGIN as f64 - 2.0) / (maxw * PX_PER_PT);
        if fit == Fit::Page
            && let Some(g) = cur
        {
            z = z.min((vh - 2.0 * MARGIN as f64) / (g.height * PX_PER_PT));
        }
        self.apply_zoom(z.clamp(MIN_ZOOM, MAX_ZOOM));
    }

    /// Zoom chosen by the user (turns fitting off).
    pub fn set_zoom(&self, z: f64) {
        self.fit.set(Fit::None);
        self.apply_zoom(z.clamp(MIN_ZOOM, MAX_ZOOM));
    }

    fn apply_zoom(&self, z: f64) {
        if (z - self.zoom.get()).abs() < 1e-4 {
            return;
        }
        // keep the current reading position
        let page = self.current.get();
        let vadj = self.widget.vadjustment();
        let frac = if self.doc.page_count() > 0 { ((vadj.value() - self.page_top(page)) / self.page_px(page).1 as f64).clamp(-0.5, 1.0) } else { 0.0 };
        self.zoom.set(z);
        self.pending_scroll.set(Some((page, frac)));
        self.relayout();
        self.apply_pending_scroll();
        if let Some(f) = &self.callbacks.borrow().zoom_changed {
            f(z);
        }
    }

    fn apply_pending_scroll(&self) {
        let Some((page, frac)) = self.pending_scroll.get() else { return };
        let vadj = self.widget.vadjustment();
        let target = self.page_top(page) + frac * self.page_px(page).1 as f64;
        if vadj.upper() - vadj.page_size() + 0.5 >= target || vadj.upper() >= self.page_top(self.doc.page_count()) {
            self.pending_scroll.set(None);
            vadj.set_value(target);
        }
    }

    pub fn current_page(&self) -> usize {
        self.current.get()
    }

    pub fn go_to_page(&self, page: usize) {
        if page >= self.doc.page_count() {
            return;
        }
        self.pending_scroll.set(Some((page, -(SPACING as f64 / 2.0) / self.page_px(page).1 as f64)));
        self.apply_pending_scroll();
        self.set_current(page);
    }

    fn set_current(&self, page: usize) {
        if self.current.get() != page {
            self.current.set(page);
            if let Some(f) = &self.callbacks.borrow().page_changed {
                f(page);
            }
        }
    }

    // ------------------------------------------------------------ rendering

    fn device_scale(&self) -> f64 {
        self.widget.native().and_then(|n| n.surface()).map_or(self.widget.scale_factor() as f64, |s| s.scale())
    }

    fn queue_update(&self) {
        if self.update_queued.replace(true) {
            return;
        }
        // Coalesce scroll events; run after layout.
        let weak = self.me.clone();
        glib::idle_add_local_once(move || {
            if let Some(v) = weak.upgrade() {
                v.update_queued.set(false);
                v.update_visible();
            }
        });
    }

    fn update_visible(self: &Rc<Self>) {
        let n = self.doc.page_count();
        if n == 0 {
            return;
        }
        let vadj = self.widget.vadjustment();
        let (top, height) = (vadj.value(), vadj.page_size());
        let generation = self.doc.generation.get();
        let scale = self.device_scale();
        let center = top + height / 3.0;
        let mut current = self.current.get();
        let mut tasks = Vec::new();
        {
            let mut slots = self.slots.borrow_mut();
            for (i, slot) in slots.iter_mut().enumerate() {
                let (lw, lh) = self.page_px(i);
                let y0 = self.page_top(i);
                let y1 = y0 + lh as f64;
                if y0 <= center && center < y1 + SPACING as f64 {
                    current = i;
                }
                let near = y1 >= top - height && y0 <= top + 2.0 * height;
                if !near {
                    // far away: free the memory
                    if y1 < top - 4.0 * height || y0 > top + 5.0 * height {
                        if slot.base_key.is_some() {
                            slot.picture.set_paintable(None::<&gdk::Paintable>);
                            slot.base_key = None;
                        }
                        slot.tile.set_visible(false);
                        slot.tile_key = None;
                    }
                    continue;
                }
                let (dw, dh) = ((lw as f64 * scale).round(), (lh as f64 * scale).round());
                let reduce = (MAX_PAGE_PX / (dw * dh)).sqrt().min(1.0);
                let (bw, bh) = ((dw * reduce).round().max(1.0) as usize, (dh * reduce).round().max(1.0) as usize);
                let base = RenderKey { generation, page_w: bw, page_h: bh, x: 0, y: 0, w: bw, h: bh };
                if slot.base_key != Some(base) && slot.base_inflight != Some(base) {
                    slot.base_inflight = Some(base);
                    tasks.push((i, base, false));
                }
                if reduce < 1.0 {
                    // visible part at full resolution, on a grid so small scrolls reuse it
                    let Some(p) = slot.overlay.compute_point(&self.widget, &gtk::graphene::Point::new(0.0, 0.0)) else { continue };
                    let (vw, vh) = (self.widget.width() as f64, self.widget.height() as f64);
                    let lx0 = (-(p.x() as f64)).max(0.0);
                    let ly0 = (-(p.y() as f64)).max(0.0);
                    let lx1 = (vw - p.x() as f64).min(lw as f64);
                    let ly1 = (vh - p.y() as f64).min(lh as f64);
                    if lx1 <= lx0 || ly1 <= ly0 {
                        slot.tile.set_visible(false);
                        continue;
                    }
                    let g = TILE_GRID;
                    let x0 = ((lx0 * scale / g).floor() * g) as usize;
                    let y0 = ((ly0 * scale / g).floor() * g) as usize;
                    let x1 = (((lx1 * scale / g).ceil() * g) as usize).min(dw as usize);
                    let y1 = (((ly1 * scale / g).ceil() * g) as usize).min(dh as usize);
                    let key = RenderKey { generation, page_w: dw as usize, page_h: dh as usize, x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
                    if slot.tile_key != Some(key) && slot.tile_inflight != Some(key) {
                        slot.tile_inflight = Some(key);
                        tasks.push((i, key, true));
                    }
                } else if slot.tile.is_visible() {
                    slot.tile.set_visible(false);
                    slot.tile_key = None;
                }
            }
        }
        self.set_current(current);
        for (i, key, is_tile) in tasks {
            let reply = self.doc.engine.render_tile(i, key.page_w, key.page_h, key.x, key.y, key.w, key.h, false);
            let weak = Rc::downgrade(self);
            glib::spawn_future_local(async move {
                let result = reply.await;
                let Some(v) = weak.upgrade() else { return };
                let scale = v.device_scale();
                let mut slots = v.slots.borrow_mut();
                let Some(slot) = slots.get_mut(i) else { return };
                if is_tile {
                    if slot.tile_inflight != Some(key) {
                        return;
                    }
                    slot.tile_inflight = None;
                    if let Ok(page) = result {
                        slot.tile.set_paintable(Some(&texture(page)));
                        slot.tile.set_margin_start((key.x as f64 / scale).round() as i32);
                        slot.tile.set_margin_top((key.y as f64 / scale).round() as i32);
                        slot.tile.set_size_request((key.w as f64 / scale).round() as i32, (key.h as f64 / scale).round() as i32);
                        slot.tile.set_visible(true);
                        slot.tile_key = Some(key);
                    }
                } else {
                    if slot.base_inflight != Some(key) {
                        return;
                    }
                    slot.base_inflight = None;
                    if let Ok(page) = result {
                        slot.picture.set_paintable(Some(&texture(page)));
                        slot.base_key = Some(key);
                        if key.generation != slot.tile_key.map_or(key.generation, |t| t.generation) {
                            slot.tile.set_visible(false);
                        }
                    }
                }
            });
        }
    }

    /// Re-render after edits that do not change page sizes.
    pub fn invalidate(&self) {
        self.doc.bump();
        for s in self.slots.borrow().iter() {
            s.layer.queue_draw();
        }
        self.queue_update();
    }

    fn redraw_overlays(&self) {
        for s in self.slots.borrow().iter() {
            s.layer.queue_draw();
        }
    }

    // ------------------------------------------------------------ tools

    pub fn set_tool(self: &Rc<Self>, tool: Tool) {
        self.commit_placement_now();
        self.tool.set(tool);
        let cursor = match tool {
            Tool::Select => None,
            Tool::Highlight | Tool::Underline | Tool::StrikeOut => Some("text"),
            Tool::Ink => Some("crosshair"),
            Tool::Note | Tool::Text => Some("cell"),
        };
        for s in self.slots.borrow().iter() {
            s.layer.set_cursor_from_name(cursor);
        }
    }

    /// Arms one signature placement: the next click on a page drops it.
    pub fn arm_signature(self: &Rc<Self>, sig: Rc<Signature>) {
        self.commit_placement_now();
        *self.armed.borrow_mut() = Some(sig);
        self.message("Click on a page to place the signature");
    }

    pub fn has_placement(&self) -> bool {
        self.placement.borrow().is_some()
    }

    /// Writes a pending signature into the PDF.
    pub async fn commit_placement(&self) {
        let Some(p) = self.placement.borrow_mut().take() else { return };
        self.redraw_overlays();
        let Some(g) = self.doc.geom(p.page) else { return };
        let rect = g.frac_to_rect(&p.rect);
        let s = &p.signature;
        match self.doc.engine.add_image(p.page, s.bgra_straight.clone(), s.width, s.height, rect).await {
            Ok(()) => self.edited(),
            Err(e) => self.message(&format!("Could not place the signature: {e}")),
        }
    }

    fn commit_placement_now(self: &Rc<Self>) {
        if self.has_placement() {
            let v = self.clone();
            glib::spawn_future_local(async move { v.commit_placement().await });
        }
    }

    pub fn discard_placement(&self) {
        if self.placement.borrow_mut().take().is_some() {
            self.redraw_overlays();
        }
    }

    // ------------------------------------------------------------ search

    pub fn set_hits(&self, hits: Vec<SearchHit>) {
        let pages = self.doc.pages.borrow();
        let mapped = hits
            .into_iter()
            .map(|h| {
                let rects = pages.get(h.page).map_or_else(Vec::new, |g| h.rects.iter().map(|r| g.rect_to_frac(r)).collect());
                (h, rects)
            })
            .collect();
        drop(pages);
        *self.hits.borrow_mut() = mapped;
        self.current_hit.set(None);
        self.redraw_overlays();
    }

    pub fn hit_count(&self) -> usize {
        self.hits.borrow().len()
    }

    /// Selects hit `i` (wraps) and scrolls to it; returns the selected index.
    pub fn select_hit(&self, i: isize) -> Option<usize> {
        let n = self.hits.borrow().len() as isize;
        if n == 0 {
            return None;
        }
        let i = i.rem_euclid(n) as usize;
        self.current_hit.set(Some(i));
        let (page, y) = {
            let hits = self.hits.borrow();
            let (h, rects) = &hits[i];
            (h.page, rects.first().map_or(0.0, |r| r.y))
        };
        self.pending_scroll.set(Some((page, (y - 0.15).max(-0.02))));
        self.apply_pending_scroll();
        self.redraw_overlays();
        Some(i)
    }

    pub fn hit_page(&self, i: usize) -> Option<usize> {
        self.hits.borrow().get(i).map(|(h, _)| h.page)
    }

    pub fn current_hit(&self) -> Option<usize> {
        self.current_hit.get()
    }

    // ------------------------------------------------------------ overlays

    fn draw_overlay(&self, page: usize, cr: &gtk::cairo::Context, w: f64, h: f64) {
        let rect = |cr: &gtk::cairo::Context, r: &FRect| cr.rectangle(r.x * w, r.y * h, r.w * w, r.h * h);
        let current = self.current_hit.get();
        for (k, (hit, rects)) in self.hits.borrow().iter().enumerate() {
            if hit.page != page {
                continue;
            }
            if Some(k) == current {
                cr.set_source_rgba(1.0, 0.55, 0.0, 0.45);
            } else {
                cr.set_source_rgba(1.0, 0.85, 0.0, 0.35);
            }
            for r in rects {
                rect(cr, r);
            }
            let _ = cr.fill();
        }
        match &*self.drag.borrow() {
            Drag::Markup { page: p, preview, .. } if *p == page => {
                cr.set_source_rgba(0.2, 0.45, 0.95, 0.3);
                for r in preview {
                    rect(cr, r);
                }
                let _ = cr.fill();
            }
            Drag::Ink { page: p, points } if *p == page && points.len() > 1 => {
                cr.set_source_rgb(20.0 / 255.0, 60.0 / 255.0, 200.0 / 255.0);
                cr.set_line_width(2.0 * self.zoom.get() * PX_PER_PT);
                cr.set_line_cap(gtk::cairo::LineCap::Round);
                cr.move_to(points[0].0 * w, points[0].1 * h);
                for (x, y) in &points[1..] {
                    cr.line_to(x * w, y * h);
                }
                let _ = cr.stroke();
            }
            _ => {}
        }
        if let Some(p) = &*self.placement.borrow()
            && p.page == page
        {
            let r = &p.rect;
            let s = &p.signature;
            cr.save().ok();
            cr.translate(r.x * w, r.y * h);
            cr.scale(r.w * w / s.width as f64, r.h * h / s.height as f64);
            let _ = cr.set_source_surface(&s.surface, 0.0, 0.0);
            let _ = cr.paint();
            cr.restore().ok();
            cr.set_source_rgba(0.21, 0.52, 0.89, 0.9);
            cr.set_line_width(1.5);
            cr.set_dash(&[5.0, 3.0], 0.0);
            rect(cr, r);
            let _ = cr.stroke();
            cr.set_dash(&[], 0.0);
            let (hx, hy) = ((r.x + r.w) * w, (r.y + r.h) * h);
            cr.rectangle(hx - 6.0, hy - 6.0, 12.0, 12.0);
            let _ = cr.fill();
        }
    }

    // ------------------------------------------------------------ input

    fn frac(&self, page: usize, x: f64, y: f64) -> (f64, f64) {
        let (w, h) = self.page_px(page);
        (x / w as f64, y / h as f64)
    }

    fn page_point(&self, page: usize, f: (f64, f64)) -> Option<Point> {
        self.doc.geom(page).map(|g| g.to_page(f.0, f.1))
    }

    fn connect_page_input(self: &Rc<Self>, page: usize, layer: &gtk::DrawingArea) {
        let weak = Rc::downgrade(self);
        let drag = gtk::GestureDrag::new();
        drag.set_button(gdk::BUTTON_PRIMARY);
        {
            let weak = weak.clone();
            drag.connect_drag_begin(move |g, x, y| {
                if let Some(v) = weak.upgrade() {
                    if let Some(w) = g.widget() {
                        w.grab_focus();
                    }
                    v.press(page, x, y);
                }
            });
        }
        {
            let weak = weak.clone();
            drag.connect_drag_update(move |g, dx, dy| {
                if let (Some(v), Some((x, y))) = (weak.upgrade(), g.start_point()) {
                    v.motion(page, x + dx, y + dy);
                }
            });
        }
        {
            let weak = weak.clone();
            drag.connect_drag_end(move |g, dx, dy| {
                if let (Some(v), Some((x, y))) = (weak.upgrade(), g.start_point()) {
                    v.release(page, x + dx, y + dy);
                }
            });
        }
        layer.add_controller(drag);

        let menu = gtk::GestureClick::new();
        menu.set_button(gdk::BUTTON_SECONDARY);
        {
            let weak = weak.clone();
            let layer = layer.clone();
            menu.connect_pressed(move |_, _, x, y| {
                if let Some(v) = weak.upgrade() {
                    v.context_menu(page, &layer, x, y);
                }
            });
        }
        layer.add_controller(menu);
    }

    fn press(self: &Rc<Self>, page: usize, x: f64, y: f64) {
        let f = self.frac(page, x, y);
        // A pending signature: move / resize it, or commit it on a click outside.
        let placement_hit = self.placement.borrow().as_ref().map(|p| {
            let (w, h) = self.page_px(p.page);
            let corner = (p.rect.x + p.rect.w, p.rect.y + p.rect.h);
            let near_corner = p.page == page && ((f.0 - corner.0) * w as f64).abs() < 12.0 && ((f.1 - corner.1) * h as f64).abs() < 12.0;
            (near_corner, p.page == page && p.rect.contains(f.0, f.1), p.rect)
        });
        if let Some((corner, inside, rect)) = placement_hit {
            *self.drag.borrow_mut() = if corner {
                Drag::ResizePlacement { start: rect, at: f }
            } else if inside {
                Drag::MovePlacement { start: rect, at: f }
            } else {
                self.commit_placement_now();
                Drag::None
            };
            return;
        }
        if let Some(sig) = self.armed.borrow_mut().take() {
            let (pw, ph) = self.page_px(page);
            let w = 0.3_f64.min(220.0 / pw as f64 * self.zoom.get() * PX_PER_PT / PX_PER_PT);
            let h = w * sig.aspect() * pw as f64 / ph as f64;
            let rect = FRect { x: (f.0 - w / 2.0).clamp(0.0, 1.0 - w), y: (f.1 - h / 2.0).clamp(0.0, (1.0 - h).max(0.0)), w, h };
            *self.placement.borrow_mut() = Some(Placement { page, signature: sig, rect });
            self.redraw_overlays();
            self.message("Drag to move, drag the corner to resize. Enter places it, Esc removes it.");
            return;
        }
        let tool = self.tool.get();
        *self.drag.borrow_mut() = match tool {
            Tool::Select => {
                if let Some(p) = self.page_point(page, f) {
                    self.doc.engine.form_mouse(MouseKind::Move, page, p).detach();
                    self.doc.engine.form_mouse(MouseKind::Down, page, p).detach();
                }
                Drag::Form { page }
            }
            Tool::Highlight | Tool::Underline | Tool::StrikeOut => Drag::Markup { page, start: f, end: f, preview: Vec::new() },
            Tool::Ink => Drag::Ink { page, points: vec![f] },
            Tool::Note | Tool::Text => Drag::Click { page, at: f },
        };
    }

    fn motion(self: &Rc<Self>, page: usize, x: f64, y: f64) {
        let f = self.frac(page, x, y);
        let mut drag = self.drag.borrow_mut();
        match &mut *drag {
            Drag::Ink { points, .. } => points.push(f),
            Drag::Markup { end, .. } => {
                *end = f;
                drop(drag);
                self.update_markup_preview();
                return;
            }
            Drag::MovePlacement { start, at } => {
                if let Some(p) = self.placement.borrow_mut().as_mut() {
                    p.rect.x = (start.x + f.0 - at.0).clamp(0.0, 1.0 - start.w);
                    p.rect.y = (start.y + f.1 - at.1).clamp(0.0, (1.0 - start.h).max(0.0));
                }
            }
            Drag::ResizePlacement { start, at } => {
                if let Some(p) = self.placement.borrow_mut().as_mut() {
                    let (pw, ph) = self.page_px(p.page);
                    let w = (start.w + f.0 - at.0).clamp(0.02, 1.0 - start.x);
                    p.rect.w = w;
                    p.rect.h = w * p.signature.aspect() * pw as f64 / ph as f64;
                }
            }
            _ => return,
        }
        drop(drag);
        if let Some(s) = self.slots.borrow().get(page) {
            s.layer.queue_draw();
        }
    }

    /// Live preview of the text a markup drag covers.
    fn update_markup_preview(self: &Rc<Self>) {
        let Drag::Markup { page, start, end, .. } = *self.drag.borrow() else { return };
        let (Some(a), Some(b)) = (self.page_point(page, start), self.page_point(page, end)) else { return };
        let engine = &self.doc.engine;
        let (ra, rb) = (engine.char_index_within(page, a, SNAP_PT), engine.char_index_within(page, b, SNAP_PT));
        let weak = Rc::downgrade(self);
        glib::spawn_future_local(async move {
            let (Some(i), Some(j)) = (ra.await, rb.await) else { return };
            let Some(v) = weak.upgrade() else { return };
            let (s, e) = (i.min(j), i.max(j));
            let rects = v.doc.engine.text_rects(page, s, e - s + 1).await;
            let Some(g) = v.doc.geom(page) else { return };
            if let Drag::Markup { page: p, preview, .. } = &mut *v.drag.borrow_mut()
                && *p == page
            {
                *preview = rects.iter().map(|r| g.rect_to_frac(r)).collect();
            }
            if let Some(s) = v.slots.borrow().get(page) {
                s.layer.queue_draw();
            }
        });
    }

    fn release(self: &Rc<Self>, page: usize, x: f64, y: f64) {
        let f = self.frac(page, x, y);
        let drag = std::mem::take(&mut *self.drag.borrow_mut());
        match drag {
            Drag::Form { page: p } => {
                if let Some(pt) = self.page_point(p, f) {
                    let engine = &self.doc.engine;
                    let up = engine.form_mouse(MouseKind::Up, p, pt);
                    let field = engine.field_at(p, pt);
                    let focused = engine.focused_page();
                    let weak = Rc::downgrade(self);
                    glib::spawn_future_local(async move {
                        let _ = up.await;
                        let field = field.await;
                        let focused = focused.await;
                        let Some(v) = weak.upgrade() else { return };
                        v.set_form_focus(focused);
                        if field.is_some_and(|t| !matches!(t, FieldType::PushButton | FieldType::Signature | FieldType::Text)) {
                            // check boxes, radios, choices change on click
                            v.edited();
                        } else {
                            v.invalidate();
                        }
                    });
                }
            }
            Drag::Markup { page: p, start, end, .. } => {
                let tool = self.tool.get();
                let (Some(a), Some(b), Some(kind)) = (self.page_point(p, start), self.page_point(p, end), tool.markup()) else { return };
                let (ra, rb) = (self.doc.engine.char_index_within(p, a, SNAP_PT), self.doc.engine.char_index_within(p, b, SNAP_PT));
                let v = self.clone();
                glib::spawn_future_local(async move {
                    let (Some(i), Some(j)) = (ra.await, rb.await) else {
                        v.message("Drag across text to mark it");
                        v.redraw_overlays();
                        return;
                    };
                    let (s, e) = (i.min(j), i.max(j));
                    let rects = v.doc.engine.text_rects(p, s, e - s + 1).await;
                    if !rects.is_empty() && v.doc.engine.add_markup(kind, p, &rects, None).await.is_ok() {
                        v.edited();
                    }
                    v.redraw_overlays();
                });
            }
            Drag::Ink { page: p, points } => {
                let Some(g) = self.doc.geom(p) else { return };
                let stroke: Vec<Point> = points.iter().map(|&(fx, fy)| g.to_page(fx, fy)).collect();
                let v = self.clone();
                glib::spawn_future_local(async move {
                    if v.doc.engine.add_ink(p, vec![stroke], None, 2.0).await.is_ok() {
                        v.edited();
                    }
                    v.redraw_overlays();
                });
            }
            Drag::Click { page: p, at } => {
                if let Some(pt) = self.page_point(p, at)
                    && let Some(f) = &self.callbacks.borrow().ask_text
                {
                    f((self.tool.get(), p, pt));
                }
            }
            Drag::MovePlacement { .. } | Drag::ResizePlacement { .. } | Drag::None => {}
        }
        let _ = page;
    }

    /// Development hook (READERDECK_SCRIPT): a click at page fractions.
    pub fn dev_click(self: &Rc<Self>, page: usize, fx: f64, fy: f64) {
        let (w, h) = self.page_px(page);
        let (x, y) = (fx * w as f64, fy * h as f64);
        self.press(page, x, y);
        self.release(page, x, y);
    }

    /// Development hook: a drag between page fractions.
    pub fn dev_drag(self: &Rc<Self>, page: usize, from: (f64, f64), to: (f64, f64)) {
        let (w, h) = self.page_px(page);
        self.press(page, from.0 * w as f64, from.1 * h as f64);
        for k in 1..=8 {
            let t = k as f64 / 8.0;
            self.motion(page, (from.0 + (to.0 - from.0) * t) * w as f64, (from.1 + (to.1 - from.1) * t) * h as f64);
        }
        self.release(page, to.0 * w as f64, to.1 * h as f64);
    }

    /// Development hook: text typed into the focused form field.
    pub fn dev_type(self: &Rc<Self>, text: &str) {
        if let Some(page) = self.form_focus.get() {
            let r = self.doc.engine.form_type_text(text, page);
            self.after_form_input(r);
        }
    }

    /// Development hook: a key press (as from the keyboard).
    pub fn dev_key(self: &Rc<Self>, key: gdk::Key) {
        let _ = self.key_pressed(&self.key, key, gdk::ModifierType::empty());
    }

    pub fn dev_arm_first_signature(self: &Rc<Self>) {
        if let Some(s) = crate::signatures::load_all().into_iter().next() {
            *self.armed.borrow_mut() = Some(s);
        }
    }

    fn set_form_focus(&self, page: Option<usize>) {
        self.form_focus.set(page);
        if page.is_some() {
            self.key.set_im_context(Some(&self.im));
            self.im.focus_in();
        } else {
            self.im.focus_out();
            self.key.set_im_context(None::<&gtk::IMContext>);
        }
    }

    fn after_form_input(self: &Rc<Self>, reply: readerdeck_engine::Reply<bool>) {
        let weak = Rc::downgrade(self);
        glib::spawn_future_local(async move {
            if reply.await
                && let Some(v) = weak.upgrade()
            {
                v.edited();
            }
        });
    }

    fn key_pressed(self: &Rc<Self>, c: &gtk::EventControllerKey, key: gdk::Key, state: gdk::ModifierType) -> glib::Propagation {
        let _ = c;
        if self.has_placement() {
            match key {
                gdk::Key::Return | gdk::Key::KP_Enter => {
                    self.commit_placement_now();
                    return glib::Propagation::Stop;
                }
                gdk::Key::Escape | gdk::Key::Delete | gdk::Key::BackSpace => {
                    self.discard_placement();
                    return glib::Propagation::Stop;
                }
                _ => {}
            }
        }
        if key == gdk::Key::Escape && self.armed.borrow_mut().take().is_some() {
            return glib::Propagation::Stop;
        }
        let Some(page) = self.form_focus.get() else { return glib::Propagation::Proceed };
        if state.intersects(gdk::ModifierType::CONTROL_MASK | gdk::ModifierType::ALT_MASK) {
            return glib::Propagation::Proceed;
        }
        let form_key = match key {
            gdk::Key::BackSpace => Some(FormKey::Backspace),
            gdk::Key::Tab | gdk::Key::ISO_Left_Tab => Some(FormKey::Tab),
            gdk::Key::Return | gdk::Key::KP_Enter => Some(FormKey::Enter),
            gdk::Key::Delete | gdk::Key::KP_Delete => Some(FormKey::Delete),
            gdk::Key::Left | gdk::Key::KP_Left => Some(FormKey::Left),
            gdk::Key::Right | gdk::Key::KP_Right => Some(FormKey::Right),
            gdk::Key::Up | gdk::Key::KP_Up => Some(FormKey::Up),
            gdk::Key::Down | gdk::Key::KP_Down => Some(FormKey::Down),
            gdk::Key::Home | gdk::Key::KP_Home => Some(FormKey::Home),
            gdk::Key::End | gdk::Key::KP_End => Some(FormKey::End),
            gdk::Key::Escape => {
                self.doc.engine.kill_form_focus().detach();
                self.set_form_focus(None);
                self.invalidate();
                return glib::Propagation::Stop;
            }
            _ => None,
        };
        let Some(k) = form_key else { return glib::Propagation::Proceed };
        let r = self.doc.engine.form_key(k, page);
        let focused = self.doc.engine.focused_page();
        let weak = Rc::downgrade(self);
        glib::spawn_future_local(async move {
            let changed = r.await;
            let focused = focused.await;
            if let Some(v) = weak.upgrade() {
                v.set_form_focus(focused);
                if changed && matches!(k, FormKey::Backspace | FormKey::Delete | FormKey::Enter) {
                    v.edited();
                } else {
                    v.invalidate();
                }
            }
        });
        glib::Propagation::Stop
    }

    fn context_menu(self: &Rc<Self>, page: usize, layer: &gtk::DrawingArea, x: f64, y: f64) {
        let Some(pt) = self.page_point(page, self.frac(page, x, y)) else { return };
        let annots = self.doc.engine.annotations(page);
        let v = self.clone();
        let layer = layer.clone();
        glib::spawn_future_local(async move {
            let Ok(annots) = annots.await else { return };
            // Topmost markup annotation under the pointer.
            let Some(a) = annots.iter().rev().find(|a| a.is_markup() && a.rect.left <= pt.x && pt.x <= a.rect.right && a.rect.bottom <= pt.y && pt.y <= a.rect.top) else {
                return;
            };
            let index = a.index;
            let button = gtk::Button::builder().label("Delete Annotation").css_classes(["flat", "destructive-action"]).build();
            let popover = gtk::Popover::builder().child(&button).has_arrow(true).build();
            popover.set_parent(&layer);
            popover.set_pointing_to(Some(&gdk::Rectangle::new(x as i32, y as i32, 1, 1)));
            {
                let (v, popover) = (v.clone(), popover.clone());
                button.connect_clicked(move |_| {
                    popover.popdown();
                    let v = v.clone();
                    glib::spawn_future_local(async move {
                        if v.doc.engine.remove_annotation(page, index).await.is_ok() {
                            v.edited();
                        }
                    });
                });
            }
            popover.connect_closed(|p| {
                let p = p.clone();
                glib::idle_add_local_once(move || p.unparent());
            });
            popover.popup();
        });
    }
}
