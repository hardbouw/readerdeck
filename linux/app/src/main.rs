//! ReaderDeck for Linux: GTK 4 + libadwaita viewer on the shared PDFium
//! engine. Documents open as tabs (drag one out, or right-click it, for a
//! window of its own), never two for the same file; `readerdeck file.pdf …`
//! opens each file (in the running ReaderDeck, if any); `readerdeck
//! --version` prints the version without opening a window.

mod document;
mod print;
mod sidebar;
mod signatures;
mod state;
mod tab;
mod view;
mod window;

use std::path::PathBuf;
use std::rc::Rc;

use adw::prelude::*;
use gtk::{gdk, gio, glib};

use tab::DocTab;
use window::TabWindow;

pub const APP_ID: &str = "local.readerdeck.ReaderDeck";

/// Opens files as tabs: the first in `prefer` (or an empty tab of its
/// window), the rest in new tabs of that window, else of the window last in
/// front, else of a new window. A file that is already open is not opened
/// again; its tab comes to the front instead.
pub fn open_paths(app: &adw::Application, paths: Vec<PathBuf>, prefer: Option<Rc<DocTab>>) {
    let mut host = prefer.as_ref().and_then(|t| t.host()).or_else(|| window::active(app));
    let mut target = prefer.filter(|t| !t.has_document()).or_else(|| host.as_ref().and_then(|h| h.empty_tab()));
    for p in paths {
        if let Some(t) = tab::showing(&p) {
            t.present();
            continue;
        }
        let t = match target.take() {
            Some(t) => t,
            None => host.get_or_insert_with(|| TabWindow::new(app)).add_tab(),
        };
        t.present();
        t.open_path(p);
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
        new_window.connect_activate(move |_, _| {
            TabWindow::open_new(&a);
        });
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
            ("win.new-tab", &["<Control>t"]),
            ("app.new-window", &["<Control>n"]),
        ] {
            app.set_accels_for_action(action, keys);
        }
    });
    // Launched without files (first or a later launch): an empty tab.
    app.connect_activate(|app| {
        if let Some(t) = tab::empty_tab() {
            t.present();
        } else if let Some(h) = window::active(app) {
            h.add_tab().present();
        } else {
            TabWindow::open_new(app);
        }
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
