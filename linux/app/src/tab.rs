//! One document in a tab. Counterpart of DocumentWindow.swift and the window
//! side of DocumentModel.swift: left tool rail, sidebar, search bar,
//! signed-file banner, its header-bar controls and every document action
//! ("win.*", on the tab). The window around the tabs is window.rs.

use std::cell::{Cell, RefCell};
use std::path::{Path, PathBuf};
use std::rc::{Rc, Weak};

use adw::prelude::*;
use gtk::{gdk, gio, glib};
use readerdeck_engine::*;

use crate::document::Document;
use crate::sidebar::Sidebar;
use crate::signatures::{self, Signature};
use crate::view::{Fit, PageView, Tool};
use crate::window::TabWindow;
use crate::{print, state};

const TOOLS: &[(Tool, &str, &str)] = &[
    (Tool::Select, "readerdeck-pointer-symbolic", "Select and fill forms"),
    (Tool::Highlight, "readerdeck-highlight-symbolic", "Highlight text"),
    (Tool::Underline, "format-text-underline-symbolic", "Underline text"),
    (Tool::StrikeOut, "format-text-strikethrough-symbolic", "Strike out text"),
    (Tool::Ink, "document-edit-symbolic", "Draw"),
    (Tool::Note, "readerdeck-note-symbolic", "Add a note"),
    (Tool::Text, "insert-text-symbolic", "Add text"),
];

pub struct DocTab {
    /// The tab page's widget. The document's actions ("win.*") are inserted on
    /// it, so its own buttons and menus reach them; the window forwards its
    /// shortcuts and header-bar buttons to the selected tab.
    pub root: adw::BreakpointBin,
    pub actions: gio::SimpleActionGroup,
    /// Header-bar controls, shown in the window's header bar while selected.
    pub header_start: gtk::Box,
    pub header_end: gtk::Box,
    pub title: adw::WindowTitle,
    /// Names this tab's header controls in the window's header-bar stacks.
    pub id: String,
    page: RefCell<Option<adw::TabPage>>,
    host: RefCell<Weak<TabWindow>>,
    doc: Rc<Document>,
    view: Rc<PageView>,
    sidebar: Rc<Sidebar>,
    toasts: adw::ToastOverlay,
    content: gtk::Stack,
    split: adw::OverlaySplitView,
    banner: adw::Banner,
    search_bar: gtk::SearchBar,
    search_entry: gtk::SearchEntry,
    search_case: gtk::ToggleButton,
    search_label: gtk::Label,
    page_entry: gtk::Entry,
    page_total: gtk::Label,
    zoom_label: gtk::Label,
    signature_box: gtk::Box,
    signatures: RefCell<Vec<Rc<Signature>>>,
    /// The file being opened (password prompt included) until it is open.
    opening: RefCell<Option<PathBuf>>,
}

thread_local! {
    /// Open tabs, in every window (widgets hold only weak references to their DocTab).
    static TABS: RefCell<Vec<Rc<DocTab>>> = const { RefCell::new(Vec::new()) };
    static NEXT_ID: Cell<u64> = const { Cell::new(1) };
}

/// An open tab without a document, if any (files open there first).
pub fn empty_tab() -> Option<Rc<DocTab>> {
    TABS.with_borrow(|t| t.iter().find(|d| !d.has_document()).cloned())
}

/// The tab that has `path` open (or is opening it), if any. Compared by
/// file, so a symlink, hard link or other spelling of an open file matches.
pub fn showing(path: &Path) -> Option<Rc<DocTab>> {
    TABS.with_borrow(|t| t.iter().find(|d| d.file().is_some_and(|f| same_file(&f, path))).cloned())
}

/// The tab shown by `page`.
pub fn of_page(page: &adw::TabPage) -> Option<Rc<DocTab>> {
    let child = page.child();
    TABS.with_borrow(|t| t.iter().find(|d| d.root.upcast_ref::<gtk::Widget>() == &child).cloned())
}

fn same_file(a: &Path, b: &Path) -> bool {
    use std::os::unix::fs::MetadataExt;
    match (std::fs::metadata(a), std::fs::metadata(b)) {
        (Ok(x), Ok(y)) => x.dev() == y.dev() && x.ino() == y.ino(),
        _ => a == b,
    }
}

impl DocTab {
    /// A tab with the start page; the window adds it to its tab view.
    pub fn new() -> Rc<DocTab> {
        let doc = Rc::new(Document::new());
        let view = PageView::new(doc.clone());
        let sidebar = Sidebar::new(doc.clone());
        let search_entry = gtk::SearchEntry::builder().placeholder_text("Search document").hexpand(true).build();
        let id = NEXT_ID.with(|n| n.replace(n.get() + 1));
        let w = Rc::new(DocTab {
            root: adw::BreakpointBin::builder().width_request(360).height_request(240).build(),
            actions: gio::SimpleActionGroup::new(),
            header_start: gtk::Box::builder().spacing(6).build(),
            header_end: gtk::Box::builder().spacing(6).build(),
            title: adw::WindowTitle::new("ReaderDeck", ""),
            id: format!("tab{id}"),
            page: RefCell::new(None),
            host: RefCell::new(Weak::new()),
            doc,
            view,
            sidebar,
            toasts: adw::ToastOverlay::new(),
            content: gtk::Stack::new(),
            split: adw::OverlaySplitView::builder().sidebar_width_fraction(0.18).min_sidebar_width(170.0).max_sidebar_width(260.0).build(),
            banner: adw::Banner::new("This document is signed. Changes are saved as an incremental update, which keeps the signature valid."),
            search_bar: gtk::SearchBar::new(),
            search_entry,
            search_case: gtk::ToggleButton::builder().label("Aa").tooltip_text("Match case").build(),
            search_label: gtk::Label::builder().css_classes(["dim-label", "numeric"]).build(),
            page_entry: gtk::Entry::builder().width_chars(4).max_width_chars(5).xalign(1.0).input_purpose(gtk::InputPurpose::Digits).build(),
            page_total: gtk::Label::builder().css_classes(["dim-label", "numeric"]).build(),
            zoom_label: gtk::Label::builder().label("100%").width_chars(5).css_classes(["numeric"]).build(),
            signature_box: gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(4).build(),
            signatures: RefCell::new(Vec::new()),
            opening: RefCell::new(None),
        });
        w.root.insert_action_group("win", Some(&w.actions));
        w.build_ui();
        w.add_actions();
        w.connect_view();
        w.reload_signatures();
        TABS.with_borrow_mut(|all| all.push(w.clone()));
        w
    }

    /// The window the tab is in.
    fn window(&self) -> Option<adw::ApplicationWindow> {
        self.root.root().and_downcast()
    }

    fn app(&self) -> Option<adw::Application> {
        self.window().and_then(|w| w.application()).and_downcast()
    }

    pub fn host(&self) -> Option<Rc<TabWindow>> {
        self.host.borrow().upgrade()
    }

    fn page(&self) -> Option<adw::TabPage> {
        self.page.borrow().clone()
    }

    /// Called by the window the tab joins (new, dragged in or moved there).
    pub fn attached(&self, host: &Rc<TabWindow>, page: &adw::TabPage) {
        *self.host.borrow_mut() = Rc::downgrade(host);
        *self.page.borrow_mut() = Some(page.clone());
        self.update_title();
    }

    /// Leaves the list of open tabs (after its page closed).
    pub fn forget(&self) {
        TABS.with_borrow_mut(|all| all.retain(|x| !std::ptr::eq(x.as_ref(), self)));
    }

    /// Selects the tab and brings its window to the front.
    pub fn present(&self) {
        if let (Some(h), Some(p)) = (self.host(), self.page()) {
            h.tab_view.set_selected_page(&p);
            h.window.present();
        }
    }

    /// Closes the tab (asking about unsaved changes first).
    pub fn close(&self) {
        if let (Some(h), Some(p)) = (self.host(), self.page()) {
            h.tab_view.close_page(&p);
        }
    }

    // ------------------------------------------------------------ UI

    fn build_ui(self: &Rc<Self>) {
        // header-bar controls (the window shows the selected tab's)
        let sidebar_toggle = gtk::ToggleButton::builder().icon_name("sidebar-show-symbolic").tooltip_text("Sidebar (F9)").active(true).build();
        self.split.bind_property("show-sidebar", &sidebar_toggle, "active").bidirectional().sync_create().build();
        self.header_start.append(&sidebar_toggle);
        let nav = gtk::Box::builder().spacing(4).build();
        nav.append(&self.page_entry);
        nav.append(&self.page_total);
        self.header_start.append(&nav);
        let search = gtk::ToggleButton::builder().icon_name("edit-find-symbolic").tooltip_text("Search (Ctrl+F)").build();
        self.search_bar.bind_property("search-mode-enabled", &search, "active").bidirectional().sync_create().build();
        let zoom_menu = gio::Menu::new();
        let fits = gio::Menu::new();
        fits.append(Some("Fit Width"), Some("win.fit-width"));
        fits.append(Some("Fit Page"), Some("win.fit-page"));
        zoom_menu.append_section(None, &fits);
        let levels = gio::Menu::new();
        for z in [50, 75, 100, 125, 150, 200, 300, 400] {
            let item = gio::MenuItem::new(Some(&format!("{z}%")), None);
            item.set_action_and_target_value(Some("win.zoom-to"), Some(&(z as f64 / 100.0).to_variant()));
            levels.append_item(&item);
        }
        zoom_menu.append_section(None, &levels);
        let zoom = gtk::Box::builder().css_classes(["linked"]).build();
        zoom.append(&gtk::Button::builder().icon_name("zoom-out-symbolic").action_name("win.zoom-out").tooltip_text("Zoom Out (Ctrl+−)").build());
        zoom.append(&gtk::MenuButton::builder().child(&self.zoom_label).menu_model(&zoom_menu).tooltip_text("Zoom").build());
        zoom.append(&gtk::Button::builder().icon_name("zoom-in-symbolic").action_name("win.zoom-in").tooltip_text("Zoom In (Ctrl++)").build());
        self.header_end.append(&zoom);
        self.header_end.append(&search);

        // search bar
        let sbox = gtk::Box::builder().spacing(6).build();
        sbox.append(&self.search_entry);
        sbox.append(&self.search_case);
        let nav = gtk::Box::builder().css_classes(["linked"]).build();
        nav.append(&gtk::Button::builder().icon_name("go-up-symbolic").action_name("win.find-prev").tooltip_text("Previous (Shift+Enter)").build());
        nav.append(&gtk::Button::builder().icon_name("go-down-symbolic").action_name("win.find-next").tooltip_text("Next (Enter)").build());
        sbox.append(&nav);
        sbox.append(&self.search_label);
        let clamp = adw::Clamp::builder().maximum_size(640).child(&sbox).build();
        self.search_bar.set_child(Some(&clamp));
        self.search_bar.connect_entry(&self.search_entry);
        self.search_bar.set_key_capture_widget(Some(&self.root));

        // tool rail
        let rail = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(4).css_classes(["readerdeck-rail"]).build();
        let mut first: Option<gtk::ToggleButton> = None;
        for (tool, icon, tip) in TOOLS {
            let b = gtk::ToggleButton::builder().icon_name(*icon).tooltip_text(*tip).css_classes(["flat"]).action_name("win.tool").action_target(&tool.id().to_variant()).build();
            if let Some(f) = &first {
                b.set_group(Some(f));
            } else {
                first = Some(b.clone());
            }
            rail.append(&b);
        }
        rail.append(&gtk::Separator::new(gtk::Orientation::Horizontal));
        let sig_icon = gtk::Image::builder().icon_name("readerdeck-signature-symbolic").tooltip_text("Saved signatures: click one, then click on a page").margin_top(4).build();
        rail.append(&sig_icon);
        rail.append(&self.signature_box);
        rail.append(&gtk::Button::builder().icon_name("list-add-symbolic").tooltip_text("New signature").css_classes(["flat"]).action_name("win.new-signature").build());
        rail.append(&gtk::Separator::new(gtk::Orientation::Horizontal));
        let spacer = gtk::Box::builder().vexpand(true).build();
        rail.append(&spacer);
        for (icon, tip, action) in [
            ("object-rotate-right-symbolic", "Rotate page", "win.rotate-page"),
            ("zoom-fit-best-symbolic", "Fit width", "win.fit-width"),
            ("document-print-symbolic", "Print (Ctrl+P)", "win.print"),
            ("document-save-symbolic", "Save (Ctrl+S)", "win.save"),
        ] {
            rail.append(&gtk::Button::builder().icon_name(icon).tooltip_text(tip).css_classes(["flat"]).action_name(action).build());
        }
        let rail_scroll = gtk::ScrolledWindow::builder().child(&rail).hscrollbar_policy(gtk::PolicyType::Never).build();

        self.split.set_sidebar(Some(&self.sidebar.widget));
        self.split.set_content(Some(&self.view.widget));
        let doc_box = gtk::Box::new(gtk::Orientation::Horizontal, 0);
        doc_box.append(&rail_scroll);
        doc_box.append(&self.split);

        // start page
        let start = adw::StatusPage::builder()
            .icon_name("local.readerdeck.ReaderDeck")
            .title("ReaderDeck")
            .description("Open a PDF, or drop one here")
            .build();
        let start_box = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(12).halign(gtk::Align::Center).build();
        start_box.append(&gtk::Button::builder().label("Open…").css_classes(["pill", "suggested-action"]).action_name("win.open").halign(gtk::Align::Center).build());
        let recent = gtk::ListBox::builder().css_classes(["boxed-list"]).selection_mode(gtk::SelectionMode::None).width_request(380).build();
        for info in gtk::RecentManager::default().items().into_iter().filter(|i| i.mime_type() == "application/pdf" && i.exists()).take(8) {
            let uri = info.uri();
            let row = adw::ActionRow::builder().title(glib::markup_escape_text(&info.display_name())).subtitle(glib::markup_escape_text(&uri.replace("file://", ""))).activatable(true).build();
            let weak = Rc::downgrade(self);
            row.connect_activated(move |_| {
                if let (Some(w), Some(p)) = (weak.upgrade(), gio::File::for_uri(&uri).path()) {
                    w.open_path(p);
                }
            });
            recent.append(&row);
        }
        if recent.first_child().is_some() {
            start_box.append(&gtk::Label::builder().label("Recent").css_classes(["heading"]).halign(gtk::Align::Start).margin_top(12).build());
            start_box.append(&recent);
        }
        start.set_child(Some(&start_box));
        self.content.add_named(&start, Some("start"));
        self.content.add_named(&doc_box, Some("doc"));
        self.content.set_visible_child_name("start");

        let tv = adw::ToolbarView::new();
        tv.add_top_bar(&self.search_bar);
        tv.add_top_bar(&self.banner);
        tv.set_content(Some(&self.content));
        self.toasts.set_child(Some(&tv));
        self.root.set_child(Some(&self.toasts));

        // narrow windows: sidebar overlays
        let bp = adw::Breakpoint::new(adw::BreakpointCondition::new_length(adw::BreakpointConditionLengthType::MaxWidth, 700.0, adw::LengthUnit::Sp));
        bp.add_setter(&self.split, "collapsed", Some(&true.to_value()));
        self.root.add_breakpoint(bp);

        // drag and drop: PDFs open here (first, if this tab is empty) and in new tabs (rest)
        let drop = gtk::DropTarget::new(gdk::FileList::static_type(), gdk::DragAction::COPY);
        let weak = Rc::downgrade(self);
        drop.connect_drop(move |_, value, _, _| {
            let (Some(w), Ok(list)) = (weak.upgrade(), value.get::<gdk::FileList>()) else { return false };
            let Some(app) = w.app() else { return false };
            let files: Vec<PathBuf> = list.files().iter().filter_map(|f| f.path()).collect();
            crate::open_paths(&app, files, Some(w));
            true
        });
        self.root.add_controller(drop);

        // page entry
        let weak = Rc::downgrade(self);
        self.page_entry.connect_activate(move |e| {
            if let Some(w) = weak.upgrade()
                && let Ok(n) = e.text().trim().parse::<usize>()
            {
                w.view.go_to_page(n.saturating_sub(1));
                w.view.widget.grab_focus();
            }
        });

        // search
        let weak = Rc::downgrade(self);
        self.search_entry.connect_activate(move |_| {
            if let Some(w) = weak.upgrade() {
                w.find(1);
            }
        });
        let weak = Rc::downgrade(self);
        self.search_entry.connect_search_changed(move |_| {
            // a new query: the old hits no longer apply
            if let Some(w) = weak.upgrade() {
                w.view.set_hits(Vec::new());
                w.sidebar.set_results(&[]);
                w.search_label.set_label("");
            }
        });
        let weak = Rc::downgrade(self);
        self.search_case.connect_toggled(move |_| {
            if let Some(w) = weak.upgrade() {
                w.view.set_hits(Vec::new());
                w.search_label.set_label("");
            }
        });
        let weak = Rc::downgrade(self);
        self.search_bar.connect_search_mode_enabled_notify(move |b| {
            if let Some(w) = weak.upgrade()
                && !b.is_search_mode()
            {
                w.view.set_hits(Vec::new());
                w.sidebar.set_results(&[]);
                w.search_label.set_label("");
            }
        });
    }

    fn connect_view(self: &Rc<Self>) {
        let weak = Rc::downgrade(self);
        self.view.on_page_changed(move |p| {
            if let Some(w) = weak.upgrade() {
                w.page_entry.set_text(&(p + 1).to_string());
                w.sidebar.select_page(p);
            }
        });
        let weak = Rc::downgrade(self);
        self.view.on_zoom_changed(move |z| {
            if let Some(w) = weak.upgrade() {
                w.zoom_label.set_label(&format!("{}%", (z * 100.0).round()));
            }
        });
        let weak = Rc::downgrade(self);
        self.view.on_edited(move || {
            if let Some(w) = weak.upgrade() {
                w.update_title();
                w.sidebar.refresh_thumbnails();
            }
        });
        let weak = Rc::downgrade(self);
        self.view.on_message(move |m| {
            if let Some(w) = weak.upgrade() {
                w.toast(m);
            }
        });
        let weak = Rc::downgrade(self);
        self.view.on_ask_text(move |tool, page, at| {
            if let Some(w) = weak.upgrade() {
                w.ask_text(tool, page, at);
            }
        });
        let weak = Rc::downgrade(self);
        self.sidebar.on_page(move |p| {
            if let Some(w) = weak.upgrade() {
                w.view.go_to_page(p);
                if w.split.is_collapsed() {
                    w.split.set_show_sidebar(false);
                }
            }
        });
        let weak = Rc::downgrade(self);
        self.sidebar.on_hit(move |i| {
            if let Some(w) = weak.upgrade() {
                w.show_hit(w.view.select_hit(i as isize));
            }
        });
    }

    pub fn toast(&self, text: &str) {
        let t = adw::Toast::new(text);
        t.set_timeout(3);
        self.toasts.add_toast(t);
    }

    /// Tab label, header-bar title and (when selected) the window title.
    pub fn update_title(&self) {
        let dirty = if self.doc.dirty.get() { "• " } else { "" };
        let file = self.file();
        let name = file.as_ref().and_then(|p| p.file_name()).map(|n| n.to_string_lossy().into_owned());
        self.title.set_title(&format!("{dirty}{}", name.as_deref().unwrap_or("ReaderDeck")));
        let sub = file.as_ref().and_then(|p| p.parent()).map(|p| p.display().to_string()).unwrap_or_default();
        self.title.set_subtitle(&sub);
        if let Some(page) = self.page() {
            page.set_title(&format!("{dirty}{}", name.as_deref().unwrap_or("New Tab")));
            page.set_tooltip(&glib::markup_escape_text(&file.as_ref().map(|p| p.display().to_string()).unwrap_or_default()));
            page.set_loading(self.opening.borrow().is_some() && !self.doc.is_open());
            if page.is_selected()
                && let Some(w) = self.window()
            {
                let title = name.map_or_else(|| "ReaderDeck".to_string(), |n| format!("{dirty}{n} – ReaderDeck"));
                w.set_title(Some(&title));
            }
        }
    }

    // ------------------------------------------------------------ actions

    fn action(self: &Rc<Self>, name: &str, f: impl Fn(&Rc<DocTab>) + 'static) {
        let a = gio::SimpleAction::new(name, None);
        let weak = Rc::downgrade(self);
        a.connect_activate(move |_, _| {
            if let Some(w) = weak.upgrade() {
                f(&w);
            }
        });
        self.actions.add_action(&a);
    }

    fn page_action(self: &Rc<Self>, name: &str, f: impl Fn(&Rc<DocTab>, usize) + 'static) {
        let a = gio::SimpleAction::new(name, Some(glib::VariantTy::INT32));
        let weak = Rc::downgrade(self);
        a.connect_activate(move |_, v| {
            if let (Some(w), Some(p)) = (weak.upgrade(), v.and_then(|v| v.get::<i32>())) {
                f(&w, p.max(0) as usize);
            }
        });
        self.actions.add_action(&a);
    }

    fn add_actions(self: &Rc<Self>) {
        self.action("open", |w| w.choose_file());
        self.action("save", |w| w.spawn(|w| async move { w.save(false).await }));
        self.action("save-as", |w| w.spawn(|w| async move { w.save(true).await }));
        self.action("print", |w| {
            if !w.doc.is_open() {
                return;
            }
            w.spawn(|w| async move {
                w.view.commit_placement().await;
                if let Some(win) = w.window()
                    && let Err(e) = print::print(w.doc.clone(), &win)
                {
                    w.toast(&format!("Print failed: {e}"));
                }
            });
        });
        self.action("properties", |w| w.properties());
        self.action("close", |w| w.close());
        self.action("find", |w| {
            if w.doc.is_open() {
                w.search_bar.set_search_mode(true);
                w.search_entry.grab_focus();
            }
        });
        self.action("find-next", |w| w.find(1));
        self.action("find-prev", |w| w.find(-1));
        self.action("zoom-in", |w| w.view.set_zoom(w.view.zoom() * 1.25));
        self.action("zoom-out", |w| w.view.set_zoom(w.view.zoom() / 1.25));
        self.action("zoom-reset", |w| w.view.set_zoom(1.0));
        self.action("fit-width", |w| w.view.set_fit(Fit::Width));
        self.action("fit-page", |w| w.view.set_fit(Fit::Page));
        self.action("toggle-sidebar", |w| w.split.set_show_sidebar(!w.split.shows_sidebar()));
        self.action("rotate-page", |w| {
            let p = w.view.current_page();
            w.page_tool(move |e| e.rotate_page(p, 1), true);
        });
        self.action("new-signature", |w| {
            let weak = Rc::downgrade(w);
            signatures::create_dialog(&w.root, move |path| {
                if let Some(w) = weak.upgrade() {
                    w.reload_signatures();
                    if let Some(sig) = Signature::load(&path) {
                        w.view.arm_signature(sig);
                    }
                }
            });
        });
        let zoom_to = gio::SimpleAction::new("zoom-to", Some(glib::VariantTy::DOUBLE));
        let weak = Rc::downgrade(self);
        zoom_to.connect_activate(move |_, v| {
            if let (Some(w), Some(z)) = (weak.upgrade(), v.and_then(|v| v.get::<f64>())) {
                w.view.set_zoom(z);
            }
        });
        self.actions.add_action(&zoom_to);
        let tool = gio::SimpleAction::new_stateful("tool", Some(glib::VariantTy::STRING), &"select".to_variant());
        let weak = Rc::downgrade(self);
        tool.connect_activate(move |a, v| {
            if let (Some(w), Some(id)) = (weak.upgrade(), v.and_then(|v| v.get::<String>())) {
                a.set_state(&id.to_variant());
                w.view.set_tool(Tool::from_id(&id));
            }
        });
        self.actions.add_action(&tool);

        // page tools (thumbnail menu)
        self.page_action("page-rotate-left", |w, p| w.page_tool(move |e| e.rotate_page(p, -1), true));
        self.page_action("page-rotate-right", |w, p| w.page_tool(move |e| e.rotate_page(p, 1), true));
        self.page_action("page-delete", |w, p| {
            if w.doc.page_count() <= 1 {
                w.toast("A document needs at least one page");
                return;
            }
            w.page_tool(move |e| e.delete_page(p), true);
        });
        self.page_action("page-move-up", |w, p| {
            if p > 0 {
                w.page_tool(move |e| e.move_pages(&[p], p - 1), true);
            }
        });
        self.page_action("page-move-down", |w, p| {
            if p + 1 < w.doc.page_count() {
                w.page_tool(move |e| e.move_pages(&[p], p + 1), true);
            }
        });
        self.page_action("page-insert-blank", |w, p| {
            let size = w.doc.geom(p).map(|g| (g.width, g.height));
            w.page_tool(move |e| e.insert_blank_page(p + 1, size), true);
        });
        self.page_action("page-import", |w, p| w.import_pages(p + 1));
        self.page_action("page-extract", |w, p| w.extract_page(p));
    }

    fn spawn<F, Fut>(self: &Rc<Self>, f: F)
    where
        F: FnOnce(Rc<DocTab>) -> Fut,
        Fut: std::future::Future<Output = ()> + 'static,
    {
        glib::spawn_future_local(f(self.clone()));
    }

    /// Runs a page tool, then reloads geometry, thumbnails and the view.
    fn page_tool(self: &Rc<Self>, f: impl FnOnce(&PdfEngine) -> Reply<Result<()>> + 'static, edits: bool) {
        if !self.doc.is_open() {
            return;
        }
        self.spawn(move |w| async move {
            w.view.commit_placement().await;
            match f(&w.doc.engine).await {
                Ok(()) => {
                    w.doc.load_geometry().await;
                    if edits {
                        w.doc.dirty.set(true);
                    }
                    w.reload_document_views();
                }
                Err(e) => w.toast(&format!("Page tool failed: {e}")),
            }
        });
    }

    fn reload_document_views(&self) {
        self.view.reload();
        self.sidebar.reload();
        self.sidebar.select_page(self.view.current_page());
        self.page_total.set_label(&format!("/ {}", self.doc.page_count()));
        self.update_title();
    }

    // ------------------------------------------------------------ open

    fn choose_file(self: &Rc<Self>) {
        self.spawn(|w| async move {
            let filter = gtk::FileFilter::new();
            filter.set_name(Some("PDF documents"));
            filter.add_mime_type("application/pdf");
            filter.add_suffix("pdf");
            let filters = gio::ListStore::new::<gtk::FileFilter>();
            filters.append(&filter);
            let fd = gtk::FileDialog::builder().title("Open PDF").filters(&filters).modal(true).build();
            if let Ok(file) = fd.open_future(w.window().as_ref()).await
                && let Some(path) = file.path()
                && let Some(app) = w.app()
            {
                crate::open_paths(&app, vec![path], Some(w));
            }
        });
    }

    pub fn has_document(&self) -> bool {
        self.file().is_some()
    }

    /// The file this window shows, or is opening.
    fn file(&self) -> Option<PathBuf> {
        self.doc.path.borrow().clone().or_else(|| self.opening.borrow().clone())
    }

    /// Opens `path` in this window (password prompt and errors included).
    pub fn open_path(self: &Rc<Self>, path: PathBuf) {
        *self.opening.borrow_mut() = Some(path.clone());
        self.update_title();
        if std::env::var_os("READERDECK_SNAPSHOT_EARLY").is_some() {
            // dev hook: capture dialogs shown while opening (password, errors)
            let weak = Rc::downgrade(self);
            glib::timeout_add_local_once(std::time::Duration::from_millis(2500), move || {
                if let Some(w) = weak.upgrade() {
                    w.take_snapshot();
                }
            });
        }
        self.spawn(move |w| async move { w.open_async(path).await });
    }

    async fn open_async(self: Rc<Self>, path: PathBuf) {
        let mut password: Option<String> = None;
        loop {
            match self.doc.open(&path, password.as_deref()).await {
                OpenResult::Ok => break,
                OpenResult::PasswordRequired | OpenResult::WrongPassword => {
                    let body = if password.is_some() { "Wrong password. Try again." } else { "This document is protected." };
                    match self.ask_password(&path, body).await {
                        Some(p) => password = Some(p),
                        None => return self.close_if_empty(),
                    }
                }
                OpenResult::UnsupportedSecurity { filter } => {
                    let f = filter.unwrap_or_else(|| "unknown".into());
                    self.alert(
                        "Unsupported Security",
                        &format!(
                            "{} uses {f} security (rights management or certificates), which PDFium cannot open. \
                             Adobe Acrobat on Windows or macOS can open it.",
                            path.file_name().unwrap_or_default().to_string_lossy()
                        ),
                    )
                    .await;
                    return self.close_if_empty();
                }
                OpenResult::Corrupt => {
                    self.alert("Cannot Open File", &format!("{} is not a PDF, or is damaged beyond repair.", path.display())).await;
                    return self.close_if_empty();
                }
                OpenResult::Other { code } => {
                    self.alert("Cannot Open File", &format!("{} could not be read (error {code}).", path.display())).await;
                    return self.close_if_empty();
                }
            }
        }
        self.opening.take();
        gtk::RecentManager::default().add_item(&gio::File::for_path(&path).uri());
        self.content.set_visible_child_name("doc");
        self.banner.set_revealed(self.doc.signed.get());
        match state::position(&path) {
            Some((page, zoom)) if zoom > 0.0 => {
                self.view.set_zoom(zoom);
                self.view.reload();
                self.view.go_to_page(page);
            }
            Some((page, _)) => {
                self.view.reload();
                self.view.set_fit(Fit::Width);
                self.view.go_to_page(page);
            }
            None => {
                self.view.reload();
                self.view.set_fit(Fit::Width);
            }
        }
        self.sidebar.reload();
        self.sidebar.select_page(self.view.current_page());
        self.page_total.set_label(&format!("/ {}", self.doc.page_count()));
        self.page_entry.set_text(&(self.view.current_page() + 1).to_string());
        self.update_title();
        match self.doc.form_type.get() {
            FormType::XfaFull => self.toast("Dynamic XFA form: shown as stored; filling needs Adobe Acrobat"),
            FormType::AcroForm | FormType::XfaForeground => self.toast("This document has fillable fields"),
            FormType::None => {}
        }
        self.view.widget.grab_focus();
        if std::env::var_os("READERDECK_SNAPSHOT").is_some() {
            self.run_dev_script().await;
        }
    }

    /// Development hook for headless visual checks (no effect unless
    /// READERDECK_SNAPSHOT is set): runs READERDECK_SCRIPT steps
    /// (`zoom=2;page=3;search=text;tool=highlight;action=win.properties;wait=500`),
    /// renders the window to the PNG named by READERDECK_SNAPSHOT and quits.
    async fn run_dev_script(self: &Rc<Self>) {
        let pause = |ms: u64| glib::timeout_future(std::time::Duration::from_millis(ms));
        pause(800).await;
        let script = std::env::var("READERDECK_SCRIPT").unwrap_or_default();
        for step in script.split(';').map(str::trim).filter(|s| !s.is_empty()) {
            let (k, v) = step.split_once('=').unwrap_or((step, ""));
            match k {
                "zoom" => self.view.set_zoom(v.parse().unwrap_or(1.0)),
                "page" => self.view.go_to_page(v.parse::<usize>().unwrap_or(1).saturating_sub(1)),
                "search" => {
                    self.search_bar.set_search_mode(true);
                    self.search_entry.set_text(v);
                    pause(400).await; // after the entry's search-changed delay
                    self.find(1);
                }
                "tool" => {
                    let _ = WidgetExt::activate_action(&self.root, "win.tool", Some(&v.to_variant()));
                }
                "action" => {
                    // action=win.name or action=win.name:<int page index>
                    let (name, arg) = v.split_once(':').map_or((v, None), |(n, a)| (n, a.parse::<i32>().ok()));
                    let _ = WidgetExt::activate_action(&self.root, name, arg.map(|a| a.to_variant()).as_ref());
                }
                "sidebar" => self.sidebar.show(v),
                "click" | "drag" => {
                    let n: Vec<f64> = v.split(',').filter_map(|x| x.trim().parse().ok()).collect();
                    match (k, n.as_slice()) {
                        ("click", [p, x, y]) => self.view.dev_click(*p as usize - 1, *x, *y),
                        ("drag", [p, x0, y0, x1, y1]) => self.view.dev_drag(*p as usize - 1, (*x0, *y0), (*x1, *y1)),
                        _ => eprintln!("READERDECK_SCRIPT: bad {step}"),
                    }
                }
                "type" => self.view.dev_type(v),
                "key" => {
                    if let Some(key) = gdk::Key::from_name(v) {
                        self.view.dev_key(key);
                    }
                }
                "arm" => self.view.dev_arm_first_signature(),
                "export" => {
                    if let Some(win) = self.window()
                        && let Err(e) = print::export_pdf(self.doc.clone(), &win, Path::new(v))
                    {
                        eprintln!("export failed: {e}");
                    }
                }
                "wait" => pause(v.parse().unwrap_or(500)).await,
                _ => eprintln!("READERDECK_SCRIPT: unknown step {step}"),
            }
            pause(400).await;
        }
        pause(1200).await;
        self.take_snapshot();
    }

    fn take_snapshot(&self) {
        let Some(window) = self.window() else { return };
        if let Some(d) = window.visible_dialog() {
            let body = d.downcast_ref::<adw::AlertDialog>().map(|a| format!("{} | {}", a.heading().unwrap_or_default(), a.body())).unwrap_or_else(|| d.title().to_string());
            eprintln!("dialog: {body}");
        }
        let out = std::env::var("READERDECK_SNAPSHOT").unwrap_or_default();
        let paintable = gtk::WidgetPaintable::new(Some(&window));
        let snap = gtk::Snapshot::new();
        paintable.snapshot(&snap, window.width() as f64, window.height() as f64);
        if let (Some(node), Some(renderer)) = (snap.to_node(), window.renderer()) {
            let tex = renderer.render_texture(node, None);
            match tex.save_to_png(&out) {
                Ok(()) => eprintln!("snapshot: {out}"),
                Err(e) => eprintln!("snapshot failed: {e}"),
            }
        } else {
            eprintln!("snapshot failed: nothing rendered ({}x{})", window.width(), window.height());
        }
        if let Some(app) = window.application() {
            app.quit();
        }
    }

    /// After a failed or cancelled open.
    fn close_if_empty(&self) {
        self.opening.take();
        self.update_title();
        if !self.doc.is_open() && TABS.with_borrow(|t| t.len()) > 1 {
            self.close();
        }
    }

    async fn ask_password(&self, path: &Path, body: &str) -> Option<String> {
        let d = adw::AlertDialog::new(Some(&format!("Password for {}", path.file_name().unwrap_or_default().to_string_lossy())), Some(body));
        let entry = gtk::PasswordEntry::builder().show_peek_icon(true).activates_default(true).build();
        d.set_extra_child(Some(&entry));
        d.add_response("cancel", "Cancel");
        d.add_response("open", "Open");
        d.set_response_appearance("open", adw::ResponseAppearance::Suggested);
        d.set_default_response(Some("open"));
        d.set_close_response("cancel");
        let e2 = entry.clone();
        glib::idle_add_local_once(move || {
            e2.grab_focus();
        });
        let r = d.choose_future(Some(&self.root)).await;
        (r == "open").then(|| entry.text().to_string())
    }

    async fn alert(&self, heading: &str, body: &str) {
        let d = adw::AlertDialog::new(Some(heading), Some(body));
        d.add_response("ok", "OK");
        d.choose_future(Some(&self.root)).await;
    }

    // ------------------------------------------------------------ save

    async fn save(self: Rc<Self>, choose: bool) {
        if !self.doc.is_open() {
            return;
        }
        self.view.commit_placement().await;
        let _ = self.doc.engine.kill_form_focus().await;
        let current = self.doc.path.borrow().clone();
        let target = if choose || current.is_none() {
            let fd = gtk::FileDialog::builder().title("Save PDF").initial_name(self.doc.title()).modal(true).build();
            if let Some(dir) = current.as_ref().and_then(|p| p.parent()) {
                fd.set_initial_folder(Some(&gio::File::for_path(dir)));
            }
            match fd.save_future(self.window().as_ref()).await {
                Ok(f) => f.path(),
                Err(_) => return,
            }
        } else {
            current
        };
        let Some(target) = target else { return };
        match self.doc.save_to(&target).await {
            Ok(()) => {
                self.update_title();
                self.view.invalidate();
                self.toast(if self.doc.signed.get() { "Saved (incremental update, signature kept)" } else { "Saved" });
            }
            Err(e) => {
                self.alert("Save Failed", &e.to_string()).await;
            }
        }
    }

    /// The tab view's close-page: remembers the page and zoom, asks about
    /// unsaved changes, then finishes (or cancels) closing the page.
    pub fn close_page(self: &Rc<Self>, view: &adw::TabView, page: &adw::TabPage) {
        if let Some(p) = self.doc.path.borrow().as_ref() {
            let z = if self.view.fit() == Fit::Width { 0.0 } else { self.view.zoom() };
            state::remember(p, self.view.current_page(), z);
        }
        if !(self.doc.dirty.get() || self.view.has_placement()) {
            view.close_page_finish(page, true);
            self.forget();
            return;
        }
        view.set_selected_page(page);
        let (view, page) = (view.clone(), page.clone());
        self.spawn(move |w| async move {
            let d = adw::AlertDialog::new(Some("Save Changes?"), Some(&format!("{} has unsaved changes.", w.doc.title())));
            d.add_response("cancel", "Cancel");
            d.add_response("discard", "Discard");
            d.add_response("save", "Save");
            d.set_response_appearance("discard", adw::ResponseAppearance::Destructive);
            d.set_response_appearance("save", adw::ResponseAppearance::Suggested);
            d.set_default_response(Some("save"));
            d.set_close_response("cancel");
            let close = match d.choose_future(Some(&w.root)).await.as_str() {
                "save" => {
                    w.clone().save(false).await;
                    !w.doc.dirty.get()
                }
                "discard" => true,
                _ => false,
            };
            view.close_page_finish(&page, close);
            if close {
                w.forget();
            }
        });
    }

    // ------------------------------------------------------------ search

    fn find(self: &Rc<Self>, step: isize) {
        let query = self.search_entry.text().to_string();
        if query.is_empty() || !self.doc.is_open() {
            return;
        }
        if self.view.hit_count() > 0 {
            let next = self.view.current_hit().map_or(0, |c| c as isize + step);
            let shown = self.view.select_hit(next);
            self.show_hit(shown);
            return;
        }
        let reply = self.doc.engine.search(&query, self.search_case.is_active(), false);
        self.spawn(move |w| async move {
            let hits = reply.await;
            w.sidebar.set_results(&hits);
            w.view.set_hits(hits);
            if w.view.hit_count() == 0 {
                w.search_label.set_label("No results");
                return;
            }
            // first hit at or after the page being read
            let here = w.view.current_page();
            let first = (0..w.view.hit_count()).find(|&i| w.view.hit_page(i).is_some_and(|p| p >= here)).unwrap_or(0);
            let shown = w.view.select_hit(first as isize);
            w.show_hit(shown);
        });
    }

    fn show_hit(&self, i: Option<usize>) {
        if let Some(i) = i {
            self.search_label.set_label(&format!("{} of {}", i + 1, self.view.hit_count()));
        }
    }

    // ------------------------------------------------------------ signatures

    fn reload_signatures(self: &Rc<Self>) {
        while let Some(c) = self.signature_box.first_child() {
            self.signature_box.remove(&c);
        }
        let sigs = signatures::load_all();
        for sig in &sigs {
            let pic = gtk::Picture::builder().paintable(&sig.texture).content_fit(gtk::ContentFit::Contain).can_shrink(true).width_request(40).height_request(26).css_classes(["readerdeck-signature"]).build();
            let b = gtk::Button::builder().child(&pic).css_classes(["flat"]).tooltip_text("Place this signature (right-click to delete)").build();
            let (weak, s) = (Rc::downgrade(self), sig.clone());
            b.connect_clicked(move |_| {
                if let Some(w) = weak.upgrade() {
                    if !w.doc.is_open() {
                        return;
                    }
                    w.view.arm_signature(s.clone());
                }
            });
            let click = gtk::GestureClick::builder().button(gdk::BUTTON_SECONDARY).build();
            let (weak, path) = (Rc::downgrade(self), sig.path.clone());
            click.connect_pressed(move |_, _, _, _| {
                if let Some(w) = weak.upgrade() {
                    w.delete_signature(path.clone());
                }
            });
            b.add_controller(click);
            self.signature_box.append(&b);
        }
        *self.signatures.borrow_mut() = sigs;
    }

    fn delete_signature(self: &Rc<Self>, path: PathBuf) {
        self.spawn(move |w| async move {
            let d = adw::AlertDialog::new(Some("Delete Signature?"), Some("The saved signature is removed from this computer. Documents already signed keep it."));
            d.add_response("cancel", "Cancel");
            d.add_response("delete", "Delete");
            d.set_response_appearance("delete", adw::ResponseAppearance::Destructive);
            d.set_close_response("cancel");
            if d.choose_future(Some(&w.root)).await == "delete" {
                let _ = std::fs::remove_file(&path);
                TABS.with_borrow(|all| all.iter().for_each(|x| x.reload_signatures()));
            }
        });
    }

    // ------------------------------------------------------------ notes, text

    fn ask_text(self: &Rc<Self>, tool: Tool, page: usize, at: Point) {
        self.spawn(move |w| async move {
            let (heading, placeholder) = if tool == Tool::Note { ("Add Note", "Note text") } else { ("Add Text", "Text to place on the page") };
            let d = adw::AlertDialog::new(Some(heading), None);
            let view = gtk::TextView::builder().wrap_mode(gtk::WrapMode::WordChar).accepts_tab(false).height_request(90).build();
            view.buffer().set_text("");
            let frame = gtk::ScrolledWindow::builder().child(&view).css_classes(["card"]).build();
            view.set_tooltip_text(Some(placeholder));
            d.set_extra_child(Some(&frame));
            d.add_response("cancel", "Cancel");
            d.add_response("add", "Add");
            d.set_response_appearance("add", adw::ResponseAppearance::Suggested);
            d.set_default_response(Some("add"));
            d.set_close_response("cancel");
            let v2 = view.clone();
            glib::idle_add_local_once(move || {
                v2.grab_focus();
            });
            if d.choose_future(Some(&w.root)).await != "add" {
                return;
            }
            let b = view.buffer();
            let text = b.text(&b.start_iter(), &b.end_iter(), false).to_string();
            if text.trim().is_empty() {
                return;
            }
            let r = if tool == Tool::Note {
                w.doc.engine.add_note(page, at, &text).await
            } else {
                w.doc.engine.add_text(page, &text, Point::new(at.x, at.y - 12.0), 12.0, Rgba::BLACK).await.map(|_| ())
            };
            match r {
                Ok(()) => {
                    w.doc.dirty.set(true);
                    w.view.invalidate();
                    w.update_title();
                    w.sidebar.refresh_thumbnails();
                }
                Err(e) => w.toast(&format!("Could not add: {e}")),
            }
        });
    }

    // ------------------------------------------------------------ page tools with files

    fn import_pages(self: &Rc<Self>, at: usize) {
        self.spawn(move |w| async move {
            let fd = gtk::FileDialog::builder().title("Insert Pages From").modal(true).build();
            let Ok(file) = fd.open_future(w.window().as_ref()).await else { return };
            let Some(path) = file.path() else { return };
            let Ok(data) = std::fs::read(&path) else { return w.toast("Cannot read that file") };
            let mut password = None;
            if PdfEngine::security_info_of(&data).is_some() {
                password = w.ask_password(&path, "The file to insert is protected.").await;
            }
            let reply = w.doc.engine.import_pages(data, password.as_deref(), None, at);
            match reply.await {
                Ok(n) => {
                    w.doc.load_geometry().await;
                    w.doc.dirty.set(true);
                    w.reload_document_views();
                    w.toast(&format!("Inserted {n} page(s)"));
                }
                Err(e) => w.toast(&format!("Insert failed: {e}")),
            }
        });
    }

    fn extract_page(self: &Rc<Self>, page: usize) {
        self.spawn(move |w| async move {
            let stem = w.doc.title().trim_end_matches(".pdf").to_string();
            let fd = gtk::FileDialog::builder().title("Extract Page").initial_name(format!("{stem}-page{}.pdf", page + 1)).modal(true).build();
            let Ok(file) = fd.save_future(w.window().as_ref()).await else { return };
            let Some(path) = file.path() else { return };
            match w.doc.engine.extract_pages(&[page]).await {
                Ok(data) => match std::fs::write(&path, data) {
                    Ok(()) => w.toast("Page extracted"),
                    Err(e) => w.toast(&format!("Write failed: {e}")),
                },
                Err(e) => w.toast(&format!("Extract failed: {e}")),
            }
        });
    }

    // ------------------------------------------------------------ properties

    fn properties(self: &Rc<Self>) {
        if !self.doc.is_open() {
            return;
        }
        self.spawn(|w| async move {
            let e = &w.doc.engine;
            let mut rows: Vec<(String, String)> = Vec::new();
            for (label, key) in [("Title", "Title"), ("Author", "Author"), ("Subject", "Subject"), ("Creator", "Creator"), ("Producer", "Producer")] {
                if let Some(v) = e.metadata(key).await {
                    rows.push((label.into(), v));
                }
            }
            rows.push(("Pages".into(), w.doc.page_count().to_string()));
            if let Some(g) = w.doc.geom(w.view.current_page()) {
                rows.push(("Page size".into(), format!("{:.0} × {:.0} pt ({:.0} × {:.0} mm)", g.width, g.height, g.width / 72.0 * 25.4, g.height / 72.0 * 25.4)));
            }
            let sec = e.security_info().await;
            rows.push(("Security".into(), if sec.filter == SecurityFilter::None { "None".into() } else { format!("{} {} (R{})", sec.filter.name(), sec.cipher_description(), sec.r.unwrap_or(0)) }));
            rows.push(("Forms".into(), format!("{:?}", w.doc.form_type.get())));
            rows.push(("Signed".into(), if w.doc.signed.get() { "Yes".into() } else { "No".into() }));
            rows.push(("PDFium".into(), PdfiumVariant::current().name().into()));
            if let Some(p) = w.doc.path.borrow().as_ref() {
                rows.push(("Location".into(), p.display().to_string()));
            }
            let group = adw::PreferencesGroup::new();
            for (k, v) in rows {
                let row = adw::ActionRow::builder().title(glib::markup_escape_text(&k)).subtitle(glib::markup_escape_text(&v)).subtitle_selectable(true).css_classes(["property"]).build();
                group.add(&row);
            }
            let page = adw::PreferencesPage::new();
            page.add(&group);
            let tv = adw::ToolbarView::new();
            tv.add_top_bar(&adw::HeaderBar::new());
            tv.set_content(Some(&page));
            let dialog = adw::Dialog::builder().title("Properties").content_width(460).content_height(520).child(&tv).build();
            dialog.present(Some(&w.root));
        });
    }
}
