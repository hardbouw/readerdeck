//! Sidebar: page thumbnails (with the page-tools menu), outline, search
//! results. Counterpart of Sidebar.swift.

use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::Rc;

use adw::prelude::*;
use gtk::{gdk, gio, glib};
use readerdeck_engine::*;

use crate::document::Document;

const THUMB_W: f64 = 120.0;

type Handler = RefCell<Option<Box<dyn Fn(usize)>>>;

pub struct Sidebar {
    pub widget: gtk::Box,
    stack: adw::ViewStack,
    doc: Rc<Document>,
    pages: gtk::StringList,
    selection: gtk::SingleSelection,
    thumb_view: gtk::ListView,
    outline: gio::ListStore,
    results: gio::ListStore,
    thumbs: RefCell<HashMap<usize, (u64, gdk::Texture)>>,
    /// Suppresses the selection callback while the view drives the selection.
    syncing: Cell<bool>,
    on_page: Handler,
    on_hit: Handler,
}

#[derive(Clone)]
struct OutlineRow {
    depth: usize,
    title: String,
    page: Option<usize>,
}

#[derive(Clone)]
struct ResultRow {
    index: usize,
    page: usize,
    context: String,
}

fn boxed<T: 'static>(v: T) -> glib::BoxedAnyObject {
    glib::BoxedAnyObject::new(v)
}

impl Sidebar {
    pub fn new(doc: Rc<Document>) -> Rc<Self> {
        let pages = gtk::StringList::new(&[]);
        let selection = gtk::SingleSelection::builder().model(&pages).autoselect(false).build();
        let thumb_view = gtk::ListView::builder().model(&selection).css_classes(["navigation-sidebar"]).build();
        let stack = adw::ViewStack::new();
        let outline = gio::ListStore::new::<glib::BoxedAnyObject>();
        let results = gio::ListStore::new::<glib::BoxedAnyObject>();
        let widget = gtk::Box::builder().orientation(gtk::Orientation::Vertical).width_request(190).build();
        let bar = adw::ViewSwitcherBar::builder().stack(&stack).reveal(true).build();
        let sb = Rc::new(Sidebar {
            widget,
            stack,
            doc,
            pages,
            selection,
            thumb_view,
            outline,
            results,
            thumbs: RefCell::default(),
            syncing: Cell::new(false),
            on_page: RefCell::default(),
            on_hit: RefCell::default(),
        });
        let thumbs = sb.thumbnail_list();
        sb.stack.add_titled_with_icon(&thumbs, Some("pages"), "Pages", "view-grid-symbolic");
        let outline = sb.outline_list();
        sb.stack.add_titled_with_icon(&outline, Some("outline"), "Outline", "view-list-bullet-symbolic");
        let results = sb.results_list();
        sb.stack.add_titled_with_icon(&results, Some("search"), "Results", "edit-find-symbolic");
        sb.stack.set_vexpand(true);
        sb.widget.append(&sb.stack);
        sb.widget.append(&bar);
        sb
    }

    pub fn on_page(&self, f: impl Fn(usize) + 'static) {
        *self.on_page.borrow_mut() = Some(Box::new(f));
    }

    pub fn on_hit(&self, f: impl Fn(usize) + 'static) {
        *self.on_hit.borrow_mut() = Some(Box::new(f));
    }

    fn thumbnail_list(self: &Rc<Self>) -> gtk::ScrolledWindow {
        let factory = gtk::SignalListItemFactory::new();
        let weak = Rc::downgrade(self);
        factory.connect_setup(move |_, item| {
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let picture = gtk::Picture::builder().width_request(THUMB_W as i32).height_request(160).content_fit(gtk::ContentFit::Contain).css_classes(["readerdeck-thumb"]).build();
            let label = gtk::Label::builder().css_classes(["caption", "dim-label"]).build();
            let b = gtk::Box::builder().orientation(gtk::Orientation::Vertical).spacing(4).margin_top(6).margin_bottom(6).halign(gtk::Align::Center).build();
            b.append(&picture);
            b.append(&label);
            item.set_child(Some(&b));
            // right-click: page tools
            let click = gtk::GestureClick::builder().button(gdk::BUTTON_SECONDARY).build();
            let li = item.downgrade();
            let bx = b.clone();
            click.connect_pressed(move |_, _, x, y| {
                if let Some(li) = li.upgrade() {
                    page_menu(&bx, li.position() as i32, x, y);
                }
            });
            b.add_controller(click);
        });
        factory.connect_bind(move |_, item| {
            let Some(sb) = weak.upgrade() else { return };
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let page = item.position() as usize;
            let b = item.child().and_downcast::<gtk::Box>().unwrap();
            let picture = b.first_child().and_downcast::<gtk::Picture>().unwrap();
            let label = b.last_child().and_downcast::<gtk::Label>().unwrap();
            label.set_label(&(page + 1).to_string());
            sb.load_thumb(page, &picture);
        });
        self.thumb_view.set_factory(Some(&factory));
        let weak = Rc::downgrade(self);
        self.selection.connect_selected_notify(move |s| {
            let Some(sb) = weak.upgrade() else { return };
            if sb.syncing.get() || s.selected() == gtk::INVALID_LIST_POSITION {
                return;
            }
            if let Some(f) = &*sb.on_page.borrow() {
                f(s.selected() as usize);
            }
        });
        gtk::ScrolledWindow::builder().child(&self.thumb_view).hscrollbar_policy(gtk::PolicyType::Never).vexpand(true).build()
    }

    fn load_thumb(self: &Rc<Self>, page: usize, picture: &gtk::Picture) {
        let generation = self.doc.generation.get();
        if let Some((g, t)) = self.thumbs.borrow().get(&page)
            && *g == generation
        {
            picture.set_paintable(Some(t));
            return;
        }
        let Some(geom) = self.doc.geom(page) else { return };
        let scale = picture.scale_factor() as f64;
        let w = (THUMB_W * scale) as usize;
        let h = ((THUMB_W * geom.height / geom.width) * scale).round().max(1.0) as usize;
        picture.set_height_request((THUMB_W * geom.height / geom.width).round() as i32);
        let reply = self.doc.engine.render_page(page, w, h);
        let weak = Rc::downgrade(self);
        let picture = picture.downgrade();
        glib::spawn_future_local(async move {
            let Ok(r) = reply.await else { return };
            let Some(sb) = weak.upgrade() else { return };
            let (w, h, stride) = (r.width as i32, r.height as i32, r.stride);
            let tex: gdk::Texture = gdk::MemoryTexture::new(w, h, gdk::MemoryFormat::B8g8r8a8Premultiplied, &glib::Bytes::from_owned(r.bgra), stride).upcast();
            sb.thumbs.borrow_mut().insert(page, (generation, tex.clone()));
            if let Some(p) = picture.upgrade() {
                p.set_paintable(Some(&tex));
            }
        });
    }

    fn outline_list(self: &Rc<Self>) -> gtk::Widget {
        let factory = gtk::SignalListItemFactory::new();
        factory.connect_setup(|_, item| {
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let title = gtk::Label::builder().xalign(0.0).hexpand(true).ellipsize(gtk::pango::EllipsizeMode::End).build();
            let page = gtk::Label::builder().css_classes(["dim-label", "caption", "numeric"]).build();
            let b = gtk::Box::builder().spacing(6).build();
            b.append(&title);
            b.append(&page);
            item.set_child(Some(&b));
        });
        factory.connect_bind(|_, item| {
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let row = item.item().and_downcast::<glib::BoxedAnyObject>().unwrap();
            let row = row.borrow::<OutlineRow>();
            let b = item.child().and_downcast::<gtk::Box>().unwrap();
            let title = b.first_child().and_downcast::<gtk::Label>().unwrap();
            let page = b.last_child().and_downcast::<gtk::Label>().unwrap();
            title.set_label(&row.title);
            title.set_margin_start(row.depth as i32 * 14);
            page.set_label(&row.page.map_or(String::new(), |p| (p + 1).to_string()));
        });
        let selection = gtk::NoSelection::new(Some(self.outline.clone()));
        let view = gtk::ListView::builder().model(&selection).factory(&factory).single_click_activate(true).css_classes(["navigation-sidebar"]).build();
        let weak = Rc::downgrade(self);
        view.connect_activate(move |_, pos| {
            let Some(sb) = weak.upgrade() else { return };
            let page = sb.outline.item(pos).and_downcast::<glib::BoxedAnyObject>().and_then(|o| o.borrow::<OutlineRow>().page);
            if let (Some(p), Some(f)) = (page, &*sb.on_page.borrow()) {
                f(p);
            }
        });
        let empty = adw::StatusPage::builder().title("No Outline").icon_name("view-list-bullet-symbolic").css_classes(["compact"]).build();
        let stack = gtk::Stack::new();
        stack.add_named(&gtk::ScrolledWindow::builder().child(&view).hscrollbar_policy(gtk::PolicyType::Never).build(), Some("list"));
        stack.add_named(&empty, Some("empty"));
        let s2 = stack.clone();
        self.outline.connect_items_changed(move |m, _, _, _| s2.set_visible_child_name(if m.n_items() == 0 { "empty" } else { "list" }));
        stack.set_visible_child_name("empty");
        stack.upcast()
    }

    fn results_list(self: &Rc<Self>) -> gtk::Widget {
        let factory = gtk::SignalListItemFactory::new();
        factory.connect_setup(|_, item| {
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let label = gtk::Label::builder().xalign(0.0).wrap(true).lines(2).ellipsize(gtk::pango::EllipsizeMode::End).build();
            item.set_child(Some(&label));
        });
        factory.connect_bind(|_, item| {
            let item = item.downcast_ref::<gtk::ListItem>().unwrap();
            let row = item.item().and_downcast::<glib::BoxedAnyObject>().unwrap();
            let row = row.borrow::<ResultRow>();
            let label = item.child().and_downcast::<gtk::Label>().unwrap();
            label.set_markup(&format!("<b>{}</b>  …{}", row.page + 1, glib::markup_escape_text(row.context.trim())));
        });
        let selection = gtk::NoSelection::new(Some(self.results.clone()));
        let view = gtk::ListView::builder().model(&selection).factory(&factory).single_click_activate(true).css_classes(["navigation-sidebar"]).build();
        let weak = Rc::downgrade(self);
        view.connect_activate(move |_, pos| {
            let Some(sb) = weak.upgrade() else { return };
            let index = sb.results.item(pos).and_downcast::<glib::BoxedAnyObject>().map(|o| o.borrow::<ResultRow>().index);
            if let (Some(i), Some(f)) = (index, &*sb.on_hit.borrow()) {
                f(i);
            }
        });
        let empty = adw::StatusPage::builder().title("No Results").icon_name("edit-find-symbolic").css_classes(["compact"]).build();
        let stack = gtk::Stack::new();
        stack.add_named(&gtk::ScrolledWindow::builder().child(&view).hscrollbar_policy(gtk::PolicyType::Never).build(), Some("list"));
        stack.add_named(&empty, Some("empty"));
        let s2 = stack.clone();
        self.results.connect_items_changed(move |m, _, _, _| s2.set_visible_child_name(if m.n_items() == 0 { "empty" } else { "list" }));
        stack.set_visible_child_name("empty");
        stack.upcast()
    }

    /// Rebuilds everything after open and page tools.
    pub fn reload(self: &Rc<Self>) {
        self.thumbs.borrow_mut().clear();
        let n = self.doc.page_count();
        let labels: Vec<String> = (1..=n).map(|i| i.to_string()).collect();
        let refs: Vec<&str> = labels.iter().map(String::as_str).collect();
        self.syncing.set(true);
        self.pages.splice(0, self.pages.n_items(), &refs);
        self.syncing.set(false);
        let reply = self.doc.engine.outline();
        let weak = Rc::downgrade(self);
        glib::spawn_future_local(async move {
            let items = reply.await;
            let Some(sb) = weak.upgrade() else { return };
            let mut rows = Vec::new();
            fn walk(items: &[OutlineItem], depth: usize, rows: &mut Vec<glib::BoxedAnyObject>) {
                for i in items {
                    rows.push(boxed(OutlineRow { depth, title: i.title.clone(), page: i.page_index }));
                    walk(&i.children, depth + 1, rows);
                }
            }
            walk(&items, 0, &mut rows);
            sb.outline.splice(0, sb.outline.n_items(), &rows);
        });
    }

    /// Re-render thumbnails after content edits (same pages).
    pub fn refresh_thumbnails(&self) {
        let n = self.pages.n_items();
        // items-changed with the same strings makes the list rebind
        let labels: Vec<String> = (1..=n).map(|i| i.to_string()).collect();
        let refs: Vec<&str> = labels.iter().map(String::as_str).collect();
        let sel = self.selection.selected();
        self.syncing.set(true);
        self.pages.splice(0, n, &refs);
        self.selection.set_selected(sel);
        self.syncing.set(false);
    }

    pub fn select_page(&self, page: usize) {
        self.syncing.set(true);
        self.selection.set_selected(page as u32);
        self.syncing.set(false);
        // keep the highlighted thumbnail in view (minimal scroll, no selection change)
        if (page as u32) < self.pages.n_items() {
            self.thumb_view.scroll_to(page as u32, gtk::ListScrollFlags::NONE, None);
        }
    }

    /// Shows a sidebar page: "pages", "outline" or "search".
    pub fn show(&self, name: &str) {
        self.stack.set_visible_child_name(name);
    }

    pub fn set_results(&self, hits: &[SearchHit]) {
        let rows: Vec<glib::BoxedAnyObject> = hits.iter().enumerate().map(|(index, h)| boxed(ResultRow { index, page: h.page, context: h.context.clone() })).collect();
        self.results.splice(0, self.results.n_items(), &rows);
        if !hits.is_empty() {
            self.stack.set_visible_child_name("search");
        }
    }
}

/// Page tools for one page; the actions live on the window (win.page-*).
fn page_menu(parent: &gtk::Box, page: i32, x: f64, y: f64) {
    let menu = gio::Menu::new();
    let item = |label: &str, action: &str| {
        let i = gio::MenuItem::new(Some(label), None);
        i.set_action_and_target_value(Some(action), Some(&page.to_variant()));
        i
    };
    let rotate = gio::Menu::new();
    rotate.append_item(&item("Rotate Left", "win.page-rotate-left"));
    rotate.append_item(&item("Rotate Right", "win.page-rotate-right"));
    menu.append_section(None, &rotate);
    let order = gio::Menu::new();
    order.append_item(&item("Move Up", "win.page-move-up"));
    order.append_item(&item("Move Down", "win.page-move-down"));
    menu.append_section(None, &order);
    let add = gio::Menu::new();
    add.append_item(&item("Insert Blank Page After", "win.page-insert-blank"));
    add.append_item(&item("Insert Pages from File…", "win.page-import"));
    add.append_item(&item("Extract Page…", "win.page-extract"));
    menu.append_section(None, &add);
    let del = gio::Menu::new();
    del.append_item(&item("Delete Page", "win.page-delete"));
    menu.append_section(None, &del);
    let popover = gtk::PopoverMenu::from_model(Some(&menu));
    popover.set_parent(parent);
    popover.set_has_arrow(false);
    popover.set_pointing_to(Some(&gdk::Rectangle::new(x as i32, y as i32, 1, 1)));
    popover.connect_closed(|p| {
        let p = p.clone();
        glib::idle_add_local_once(move || p.unparent());
    });
    popover.popup();
}
