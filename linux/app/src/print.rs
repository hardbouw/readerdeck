//! Printing through the GTK print dialog (and the print portal under
//! Flatpak). Each page is rendered by PDFium at 300 dpi with FPDF_PRINTING,
//! like the macOS app, and fitted to the paper.

use std::rc::Rc;

use adw::prelude::*;
use gtk::cairo;

use crate::document::Document;

const DPI: f64 = 300.0;

pub fn print(doc: Rc<Document>, parent: &impl IsA<gtk::Window>) -> Result<(), String> {
    let op = operation(doc);
    op.run(gtk::PrintOperationAction::PrintDialog, Some(parent)).map(|_| ()).map_err(|e| e.to_string())
}

/// Same output as printing, written to a PDF file without a dialog (checks).
pub fn export_pdf(doc: Rc<Document>, parent: &impl IsA<gtk::Window>, path: &std::path::Path) -> Result<(), String> {
    let op = operation(doc);
    op.set_export_filename(path);
    op.run(gtk::PrintOperationAction::Export, Some(parent)).map(|_| ()).map_err(|e| e.to_string())
}

fn operation(doc: Rc<Document>) -> gtk::PrintOperation {
    let op = gtk::PrintOperation::new();
    op.set_n_pages(doc.page_count() as i32);
    op.set_job_name(&doc.title());
    op.set_unit(gtk::Unit::Points);
    op.set_embed_page_setup(true);
    let d = doc.clone();
    op.connect_draw_page(move |_, ctx, page| {
        let page = page as usize;
        let Some(g) = d.geom(page) else { return };
        let (pw, ph) = (ctx.width(), ctx.height());
        // Landscape pages on portrait paper (and vice versa) are turned.
        let rotate = (g.width > g.height) != (pw > ph);
        let (w, h) = if rotate { (g.height, g.width) } else { (g.width, g.height) };
        let scale = (pw / w).min(ph / h);
        let (px_w, px_h) = ((g.width / 72.0 * DPI).round() as usize, (g.height / 72.0 * DPI).round() as usize);
        // Printing runs on the main thread; one page at a time is fine.
        let Ok(r) = d.engine.render_tile(page, px_w, px_h, 0, 0, px_w, px_h, true).wait() else { return };
        let Ok(surface) = cairo::ImageSurface::create_for_data(r.bgra, cairo::Format::ARgb32, r.width as i32, r.height as i32, r.stride as i32) else { return };
        let cr = ctx.cairo_context();
        cr.save().ok();
        cr.translate((pw - w * scale) / 2.0, (ph - h * scale) / 2.0);
        cr.scale(scale, scale);
        if rotate {
            cr.translate(w, 0.0);
            cr.rotate(std::f64::consts::FRAC_PI_2);
        }
        cr.scale(72.0 / DPI, 72.0 / DPI);
        let _ = cr.set_source_surface(&surface, 0.0, 0.0);
        let _ = cr.paint();
        cr.restore().ok();
    });
    op
}
