//! ReaderDeck for Linux: GTK 4 + libadwaita viewer on the shared PDFium
//! engine. One window per document; `readerdeck file.pdf …` opens each file.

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

/// Opens files: the first in `prefer` (or an empty window), the rest in new windows.
pub fn open_paths(app: &adw::Application, paths: Vec<PathBuf>, prefer: Option<Rc<DocWindow>>) {
    let mut prefer = prefer.filter(|w| !w.has_document()).or_else(window::empty_window);
    for p in paths {
        let w = prefer.take().unwrap_or_else(|| DocWindow::new(app));
        w.present();
        w.open_path(p);
    }
}

fn main() -> glib::ExitCode {
    gio::resources_register_include!("readerdeck.gresource").expect("resources");
    let app = adw::Application::builder().application_id(APP_ID).flags(gio::ApplicationFlags::HANDLES_OPEN | gio::ApplicationFlags::NON_UNIQUE).build();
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
                .comments(format!("Minimal PDF reader on PDFium ({} build). Personal use.", readerdeck_engine::BUILD_VARIANT))
                .build();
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
    app.connect_activate(|app| {
        if app.active_window().is_none() {
            DocWindow::new(app).present();
        }
    });
    app.connect_open(|app, files, _| {
        let paths = files.iter().filter_map(|f| f.path()).collect();
        open_paths(app, paths, None);
    });
    app.run()
}
