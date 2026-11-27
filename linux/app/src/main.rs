//! ReaderDeck for Linux: GTK 4 + libadwaita viewer on the shared PDFium
//! engine. One window per document, never two for the same file;
//! `readerdeck file.pdf …` opens each file (in the running ReaderDeck, if
//! any); `readerdeck --version` prints the version without opening a window.

mod document;
mod print;
mod sidebar;
mod signatures;
mod state;
mod view;
mod window;

use std::path::PathBuf;
use std::rc::Rc;

use adw::prelude::*;
use gtk::{gdk, gio, glib};

use window::DocWindow;

pub const APP_ID: &str = "local.readerdeck.ReaderDeck";

/// Opens files: the first in `prefer` (or an empty window), the rest in new
/// windows. A file that is already open is not opened again; its window
/// comes to the front instead.
pub fn open_paths(app: &adw::Application, paths: Vec<PathBuf>, prefer: Option<Rc<DocWindow>>) {
    let mut prefer = prefer.filter(|w| !w.has_document()).or_else(window::empty_window);
    for p in paths {
        if let Some(w) = window::showing(&p) {
            w.present();
            continue;
        }
        let w = prefer.take().unwrap_or_else(|| DocWindow::new(app));
        w.present();
        w.open_path(p);
    }
}

fn main() -> glib::ExitCode {
    if std::env::args().nth(1).as_deref() == Some("--version") {
        println!("readerdeck {}", env!("CARGO_PKG_VERSION"));
        return glib::ExitCode::SUCCESS;
    }
    gio::resources_register_include!("readerdeck.gresource").expect("resources");
    // One ReaderDeck per user session: a second launch hands its files to the
    // running one over D-Bus, which can then see that a file is already open.
    // Dev snapshot runs (README) stay separate processes.
    let mut flags = gio::ApplicationFlags::HANDLES_OPEN;
    if std::env::var_os("READERDECK_SNAPSHOT").is_some() || std::env::var_os("READERDECK_SNAPSHOT_EARLY").is_some() {
        flags |= gio::ApplicationFlags::NON_UNIQUE;
    }
    let app = adw::Application::builder().application_id(APP_ID).flags(flags).build();
    app.connect_startup(|app| {
        if let Some(display) = gdk::Display::default() {
            gtk::IconTheme::for_display(&display).add_resource_path("/local/readerdeck/ReaderDeck/icons");
            let css = gtk::CssProvider::new();
            css.load_from_resource("/local/readerdeck/ReaderDeck/style.css");
            gtk::style_context_add_provider_for_display(&display, &css, gtk::STYLE_PROVIDER_PRIORITY_APPLICATION);
        }
        gtk::Window::set_default_icon_name(APP_ID);
        let new_window = gio::SimpleAction::new("new-window", None);
        let a = app.clone();
        new_window.connect_activate(move |_, _| DocWindow::new(&a).present());
        app.add_action(&new_window);
        let about = gio::SimpleAction::new("about", None);
        let a = app.clone();
        about.connect_activate(move |_, _| {
            let d = adw::AboutDialog::builder()
                .application_name("ReaderDeck")
                .application_icon(APP_ID)
                .version(env!("CARGO_PKG_VERSION"))
                .developer_name("Hardus Bouwer")
                .copyright("© 2026 Hardus Bouwer")
                .comments(about_text())
                .build();
            d.add_legal_section("PDFium", Some("Copyright 2014 The PDFium Authors"), gtk::License::Bsd3, None);
            d.present(a.active_window().as_ref());
        });
        app.add_action(&about);
        for (action, keys) in [
            ("win.open", &["<Control>o"][..]),
            ("win.save", &["<Control>s"]),
            ("win.save-as", &["<Control><Shift>s"]),
            ("win.print", &["<Control>p"]),
            ("win.find", &["<Control>f"]),
            ("win.find-next", &["<Control>g"]),
            ("win.find-prev", &["<Control><Shift>g"]),
            ("win.zoom-in", &["<Control>plus", "<Control>equal", "<Control>KP_Add"]),
            ("win.zoom-out", &["<Control>minus", "<Control>KP_Subtract"]),
            ("win.zoom-reset", &["<Control>0"]),
            ("win.fit-width", &["<Control>1"]),
            ("win.fit-page", &["<Control>2"]),
            ("win.toggle-sidebar", &["F9"]),
            ("win.rotate-page", &["<Control>r"]),
            ("win.properties", &["<Alt>Return"]),
            ("win.close", &["<Control>w"]),
            ("app.new-window", &["<Control>n"]),
        ] {
            app.set_accels_for_action(action, keys);
        }
    });
    // Launched without files (first or a later launch): an empty window.
    app.connect_activate(|app| match window::empty_window() {
        Some(w) => w.present(),
        None => DocWindow::new(app).present(),
    });
    app.connect_open(|app, files, _| {
        let paths = files.iter().filter_map(|f| f.path()).collect();
        open_paths(app, paths, None);
    });
    app.run()
}

/// Help › About text: the ReaderDeck story (same as the Windows About window)
/// and what this build is made of.
fn about_text() -> String {
    let pdfium = include_str!("../../PDFIUM_VERSION").trim();
    let engine = if readerdeck_engine::BUILD_VARIANT == "v8" { "V8 build: form JavaScript and XFA" } else { "plain build" };
    format!(
        "The story\n\n\
         ReaderDeck started with a simple wish: a fast, no-nonsense PDF reader to replace \
         Adobe Reader for everyday work. Open a file, fill in a form, sign it, print it, done. \
         No accounts, no cloud, no subscriptions and nothing reporting back home.\n\n\
         I built it by vibe coding with Claude Opus 5.5, Anthropic's AI model. I described what I \
         wanted in plain words; Claude wrote the code, tested it against a pile of tricky PDFs \
         (encrypted files, signed contracts, forms that calculate their own totals) and fixed \
         whatever broke along the way.\n\n\
         It all came together in two days. On 12 November 2026 the plan was written and the \
         macOS and Android apps came to life. On 13 November 2026 the Linux and Windows versions \
         followed: four platforms sharing one engine, PDFium (the PDF engine inside Google Chrome), \
         so a form filled in on one device looks the same on all the others.\n\n\
         The name says what it is: a deck of pages, with a bookmark to keep your place.\n\n\
         Hardus Bouwer, 13 November 2026\n\n\
         Under the hood\n\n\
         PDF engine: PDFium {pdfium} ({engine}).\n\
         App: GTK 4 and libadwaita, written in Rust.\n\
         Your settings and saved signatures stay on this computer in ~/.local/share/readerdeck \
         and ~/.local/state/readerdeck."
    )
}
