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
        // Help › About ReaderDeck: the shared About page (AboutKit, synced into linux/aboutkit;
        // ReaderDeck's changelog and licences are in about-page.json at the repo root).
        let about = gio::SimpleAction::new("about", None);
        let a = app.clone();
        about.connect_activate(move |_, _| {
            aboutkit::show_window(a.active_window().as_ref(), env!("CARGO_PKG_VERSION"));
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

