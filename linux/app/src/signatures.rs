//! Saved signatures: draw, type, or upload an image. Stored as transparent
//! PNGs in ~/.local/share/readerdeck/signatures. Counterpart of Signatures.swift.

use std::cell::RefCell;
use std::f64::consts::PI;
use std::path::{Path, PathBuf};
use std::rc::Rc;

use adw::prelude::*;
use gtk::{cairo, gdk, gio, glib};

use crate::state;

/// A signature ready to draw (cairo) and to stamp into a PDF (straight BGRA).
pub struct Signature {
    pub path: PathBuf,
    pub texture: gdk::Texture,
    pub surface: cairo::ImageSurface,
    pub bgra_straight: Vec<u8>,
    pub width: usize,
    pub height: usize,
}

impl Signature {
    pub fn load(path: &Path) -> Option<Rc<Signature>> {
        let texture = gdk::Texture::from_filename(path).ok()?;
        let (w, h) = (texture.width() as usize, texture.height() as usize);
        // download() gives premultiplied BGRA (cairo ARGB32 on little endian).
        let mut premul = vec![0u8; w * h * 4];
        texture.download(&mut premul, w * 4);
        let mut straight = premul.clone();
        for px in straight.as_chunks_mut::<4>().0 {
            let a = px[3] as u32;
            if a > 0 && a < 255 {
                for c in &mut px[..3] {
                    *c = ((*c as u32 * 255 + a / 2) / a).min(255) as u8;
                }
            }
        }
        let surface = cairo::ImageSurface::create_for_data(premul, cairo::Format::ARgb32, w as i32, h as i32, (w * 4) as i32).ok()?;
        Some(Rc::new(Signature { path: path.to_owned(), texture, surface, bgra_straight: straight, width: w, height: h }))
    }

    pub fn aspect(&self) -> f64 {
        self.height as f64 / self.width.max(1) as f64
    }
}

pub fn load_all() -> Vec<Rc<Signature>> {
    let mut paths: Vec<PathBuf> = std::fs::read_dir(state::signatures_dir())
        .map(|rd| rd.filter_map(|e| e.ok().map(|e| e.path())).filter(|p| p.extension().is_some_and(|x| x == "png")).collect())
        .unwrap_or_default();
    paths.sort();
    paths.iter().filter_map(|p| Signature::load(p)).collect()
}

fn new_path() -> PathBuf {
    state::signatures_dir().join(format!("signature-{}.png", glib::real_time()))
}

/// Saves a premultiplied ARGB32 cairo surface as PNG, cropped to its ink.
fn save_surface(surface: &mut cairo::ImageSurface) -> Option<PathBuf> {
    surface.flush();
    let (w, h, stride) = (surface.width() as usize, surface.height() as usize, surface.stride() as usize);
    let data = surface.data().ok()?.to_vec();
    let (mut x0, mut y0, mut x1, mut y1) = (w, h, 0, 0);
    for y in 0..h {
        for x in 0..w {
            if data[y * stride + x * 4 + 3] > 8 {
                x0 = x0.min(x);
                y0 = y0.min(y);
                x1 = x1.max(x + 1);
                y1 = y1.max(y + 1);
            }
        }
    }
    if x1 <= x0 || y1 <= y0 {
        return None;
    }
    let pad = 6;
    let (x0, y0, x1, y1) = (x0.saturating_sub(pad), y0.saturating_sub(pad), (x1 + pad).min(w), (y1 + pad).min(h));
    let (cw, ch) = (x1 - x0, y1 - y0);
    let mut out = Vec::with_capacity(cw * ch * 4);
    for y in y0..y1 {
        out.extend_from_slice(&data[y * stride + x0 * 4..y * stride + x1 * 4]);
    }
    let tex = gdk::MemoryTexture::new(cw as i32, ch as i32, gdk::MemoryFormat::B8g8r8a8Premultiplied, &glib::Bytes::from_owned(out), cw * 4);
    let path = new_path();
    tex.save_to_png(&path).ok()?;
    Some(path)
}

const INK: (f64, f64, f64) = (0.05, 0.1, 0.45);

/// Drawn strokes in widget coordinates.
type Strokes = Vec<Vec<(f64, f64)>>;

fn render_strokes(strokes: &[Vec<(f64, f64)>], w: i32, h: i32, scale: f64) -> Option<cairo::ImageSurface> {
    let surface = cairo::ImageSurface::create(cairo::Format::ARgb32, (w as f64 * scale) as i32, (h as f64 * scale) as i32).ok()?;
    let cr = cairo::Context::new(&surface).ok()?;
    cr.scale(scale, scale);
    draw_strokes(&cr, strokes);
    drop(cr);
    Some(surface)
}

fn draw_strokes(cr: &cairo::Context, strokes: &[Vec<(f64, f64)>]) {
    cr.set_source_rgb(INK.0, INK.1, INK.2);
    cr.set_line_width(3.0);
    cr.set_line_cap(cairo::LineCap::Round);
    cr.set_line_join(cairo::LineJoin::Round);
    for s in strokes {
        if let Some(&(x, y)) = s.first() {
            cr.move_to(x, y);
            if s.len() == 1 {
                cr.arc(x, y, 1.5, 0.0, 2.0 * PI);
            }
            for &(x, y) in &s[1..] {
                cr.line_to(x, y);
            }
            let _ = cr.stroke();
        }
    }
}

fn render_typed(text: &str) -> Option<cairo::ImageSurface> {
    let size = 96.0;
    let surface = cairo::ImageSurface::create(cairo::Format::ARgb32, (text.chars().count() as f64 * size * 0.7 + 80.0) as i32, (size * 1.6) as i32).ok()?;
    let cr = cairo::Context::new(&surface).ok()?;
    cr.select_font_face("serif", cairo::FontSlant::Italic, cairo::FontWeight::Normal);
    cr.set_font_size(size);
    cr.set_source_rgb(INK.0, INK.1, INK.2);
    cr.move_to(20.0, size * 1.1);
    let _ = cr.show_text(text);
    drop(cr);
    Some(surface)
}

/// Draw / Type / Image dialog. `done` gets the new signature's path.
pub fn create_dialog(parent: &impl IsA<gtk::Widget>, done: impl Fn(PathBuf) + 'static) {
    let dialog = adw::Dialog::builder().title("New Signature").content_width(560).content_height(380).build();
    let stack = adw::ViewStack::new();

    // Draw
    let strokes: Rc<RefCell<Strokes>> = Rc::default();
    let area = gtk::DrawingArea::builder().hexpand(true).vexpand(true).css_classes(["card"]).build();
    {
        let strokes = strokes.clone();
        area.set_draw_func(move |_, cr, w, h| {
            cr.set_source_rgb(1.0, 1.0, 1.0);
            cr.rectangle(0.0, 0.0, w as f64, h as f64);
            let _ = cr.fill();
            cr.set_source_rgba(0.0, 0.0, 0.0, 0.25);
            cr.set_line_width(1.0);
            cr.move_to(24.0, h as f64 * 0.72);
            cr.line_to(w as f64 - 24.0, h as f64 * 0.72);
            let _ = cr.stroke();
            draw_strokes(cr, &strokes.borrow());
        });
    }
    let drag = gtk::GestureDrag::new();
    {
        let (strokes, area2) = (strokes.clone(), area.clone());
        drag.connect_drag_begin(move |_, x, y| {
            strokes.borrow_mut().push(vec![(x, y)]);
            area2.queue_draw();
        });
    }
    {
        let (strokes, area2) = (strokes.clone(), area.clone());
        drag.connect_drag_update(move |g, dx, dy| {
            if let Some((x, y)) = g.start_point()
                && let Some(s) = strokes.borrow_mut().last_mut()
            {
                s.push((x + dx, y + dy));
            }
            area2.queue_draw();
        });
    }
    area.add_controller(drag);
    let clear = gtk::Button::with_label("Clear");
    {
        let (strokes, area2) = (strokes.clone(), area.clone());
        clear.connect_clicked(move |_| {
            strokes.borrow_mut().clear();
            area2.queue_draw();
        });
    }
    let draw_page = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(8).margin_start(12).margin_end(12).margin_bottom(12).build();
    draw_page.append(&area);
    clear.set_halign(gtk::Align::Start);
    draw_page.append(&clear);
    stack.add_titled_with_icon(&draw_page, Some("draw"), "Draw", "document-edit-symbolic");

    // Type
    let entry = gtk::Entry::builder().placeholder_text("Your name").build();
    let preview = gtk::DrawingArea::builder().hexpand(true).vexpand(true).css_classes(["card"]).build();
    {
        let entry = entry.clone();
        preview.set_draw_func(move |_, cr, w, h| {
            cr.set_source_rgb(1.0, 1.0, 1.0);
            cr.rectangle(0.0, 0.0, w as f64, h as f64);
            let _ = cr.fill();
            cr.select_font_face("serif", cairo::FontSlant::Italic, cairo::FontWeight::Normal);
            cr.set_font_size(48.0);
            cr.set_source_rgb(INK.0, INK.1, INK.2);
            cr.move_to(24.0, h as f64 * 0.62);
            let _ = cr.show_text(&entry.text());
        });
    }
    {
        let preview = preview.clone();
        entry.connect_changed(move |_| preview.queue_draw());
    }
    let type_page = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(8).margin_start(12).margin_end(12).margin_bottom(12).build();
    type_page.append(&entry);
    type_page.append(&preview);
    stack.add_titled_with_icon(&type_page, Some("type"), "Type", "format-text-italic-symbolic");

    // Image
    let image_path: Rc<RefCell<Option<PathBuf>>> = Rc::default();
    let picture = gtk::Picture::builder().hexpand(true).vexpand(true).css_classes(["card"]).build();
    let choose = gtk::Button::with_label("Choose Image…");
    {
        let (image_path, picture, dialog) = (image_path.clone(), picture.clone(), dialog.clone());
        choose.connect_clicked(move |_| {
            let (image_path, picture, dialog) = (image_path.clone(), picture.clone(), dialog.clone());
            glib::spawn_future_local(async move {
                let filter = gtk::FileFilter::new();
                filter.set_name(Some("Images"));
                filter.add_pixbuf_formats();
                let filters = gio::ListStore::new::<gtk::FileFilter>();
                filters.append(&filter);
                let fd = gtk::FileDialog::builder().title("Signature Image").filters(&filters).build();
                let window = dialog.root().and_downcast::<gtk::Window>();
                if let Ok(file) = fd.open_future(window.as_ref()).await
                    && let Some(p) = file.path()
                {
                    picture.set_filename(Some(&p));
                    *image_path.borrow_mut() = Some(p);
                }
            });
        });
    }
    let image_page = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(8).margin_start(12).margin_end(12).margin_bottom(12).build();
    image_page.append(&picture);
    choose.set_halign(gtk::Align::Start);
    image_page.append(&choose);
    stack.add_titled_with_icon(&image_page, Some("image"), "Image", "image-x-generic-symbolic");

    let header = adw::HeaderBar::new();
    let save = gtk::Button::builder().label("Save").css_classes(["suggested-action"]).build();
    header.pack_end(&save);
    let switcher = adw::ViewSwitcher::builder().stack(&stack).policy(adw::ViewSwitcherPolicy::Wide).build();
    header.set_title_widget(Some(&switcher));
    let view = adw::ToolbarView::new();
    view.add_top_bar(&header);
    view.set_content(Some(&stack));
    dialog.set_child(Some(&view));

    let done = Rc::new(done);
    {
        let (dialog2, stack) = (dialog.clone(), stack.clone());
        save.connect_clicked(move |_| {
            let path = match stack.visible_child_name().as_deref() {
                Some("draw") => render_strokes(&strokes.borrow(), area.width(), area.height(), 2.0).and_then(|mut s| save_surface(&mut s)),
                Some("type") => render_typed(entry.text().trim()).and_then(|mut s| save_surface(&mut s)),
                _ => image_path.borrow().as_ref().and_then(|p| {
                    // Scale large photos down; keep transparency.
                    let pb = gtk::gdk_pixbuf::Pixbuf::from_file_at_scale(p, 1200, 600, true).ok()?;
                    #[allow(deprecated)]
                    let tex = gdk::Texture::for_pixbuf(&pb);
                    let out = new_path();
                    tex.save_to_png(&out).ok().map(|_| out)
                }),
            };
            if let Some(p) = path {
                done(p);
                dialog2.close();
            }
        });
    }
    dialog.present(Some(parent));
}
