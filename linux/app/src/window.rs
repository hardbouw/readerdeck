//! A ReaderDeck window: header bar, tab bar and one tab per document
//! (tab.rs). A tab can be dragged to another window or out of its window
//! (which makes a new one), or moved to a new window from its right-click
//! menu. Shortcuts and header-bar buttons act on the selected tab.

use std::cell::RefCell;
use std::rc::Rc;

use adw::prelude::*;
use gtk::{gio, glib};

use crate::tab::{self, DocTab};

pub struct TabWindow {
    pub window: adw::ApplicationWindow,
    pub tab_view: adw::TabView,
    /// The selected tab's header-bar controls (each tab adds its own).
    start: gtk::Stack,
    title: gtk::Stack,
    end: gtk::Stack,
    /// "tab.*": the right-click menu of a tab.
    tab_actions: gio::SimpleActionGroup,
    /// The tab whose right-click menu is open.
    menu_page: RefCell<Option<adw::TabPage>>,
}

thread_local! {
    static HOSTS: RefCell<Vec<Rc<TabWindow>>> = const { RefCell::new(Vec::new()) };
}

/// The ReaderDeck window that was last in front, if any.
pub fn active(app: &adw::Application) -> Option<Rc<TabWindow>> {
    let w = app.active_window()?;
    HOSTS.with_borrow(|all| all.iter().find(|h| h.window.upcast_ref::<gtk::Window>() == &w).cloned())
}

impl TabWindow {
    /// A window without tabs: callers add one or move one in.
    pub fn new(app: &adw::Application) -> Rc<TabWindow> {
        let window = adw::ApplicationWindow::builder().application(app).default_width(1100).default_height(860).width_request(640).height_request(480).title("ReaderDeck").build();
        let stack = || gtk::Stack::builder().hhomogeneous(false).vhomogeneous(false).build();
        let h = Rc::new(TabWindow {
            window,
            tab_view: adw::TabView::new(),
            start: stack(),
            title: stack(),
            end: stack(),
            tab_actions: gio::SimpleActionGroup::new(),
            menu_page: RefCell::new(None),
        });
        h.build_ui();
        h.add_actions();
        h.connect_tab_view();
        let weak = Rc::downgrade(&h);
        h.window.connect_close_request(move |_| weak.upgrade().map_or(glib::Propagation::Proceed, |h| h.close_request()));
        let weak = Rc::downgrade(&h);
        h.window.connect_destroy(move |_| {
            if let Some(h) = weak.upgrade() {
                HOSTS.with_borrow_mut(|all| all.retain(|x| !Rc::ptr_eq(x, &h)));
            }
        });
        HOSTS.with_borrow_mut(|all| all.push(h.clone()));
        h
    }

    /// A new window with one empty tab, shown.
    pub fn open_new(app: &adw::Application) -> Rc<DocTab> {
        let h = Self::new(app);
        let t = h.add_tab();
        h.window.present();
        t
    }

    /// A new tab with the start page, selected.
    pub fn add_tab(self: &Rc<Self>) -> Rc<DocTab> {
        let t = DocTab::new();
        let page = self.tab_view.append(&t.root);
        self.tab_view.set_selected_page(&page);
        t
    }

    /// A tab of this window without a document, if any.
    pub fn empty_tab(&self) -> Option<Rc<DocTab>> {
        self.tabs().into_iter().find(|t| !t.has_document())
    }

    fn tabs(&self) -> Vec<Rc<DocTab>> {
        (0..self.tab_view.n_pages()).filter_map(|i| tab::of_page(&self.tab_view.nth_page(i))).collect()
    }

    fn selected(&self) -> Option<Rc<DocTab>> {
        self.tab_view.selected_page().and_then(|p| tab::of_page(&p))
    }

    fn app(&self) -> Option<adw::Application> {
        self.window.application().and_downcast()
    }

    // ------------------------------------------------------------ UI

    fn build_ui(self: &Rc<Self>) {
        let header = adw::HeaderBar::new();
        header.pack_start(&gtk::Button::builder().icon_name("document-open-symbolic").tooltip_text("Open (Ctrl+O)").action_name("win.open").build());
        header.pack_start(&self.start);
        header.set_title_widget(Some(&self.title));
        let menu = gio::Menu::new();
        let file = gio::Menu::new();
        file.append(Some("Save As…"), Some("win.save-as"));
        file.append(Some("Print…"), Some("win.print"));
        file.append(Some("Properties"), Some("win.properties"));
        menu.append_section(None, &file);
        let windows = gio::Menu::new();
        windows.append(Some("New Tab"), Some("win.new-tab"));
        windows.append(Some("New Window"), Some("app.new-window"));
        menu.append_section(None, &windows);
        let app = gio::Menu::new();
        app.append(Some("About ReaderDeck"), Some("app.about"));
        menu.append_section(None, &app);
        header.pack_end(&gtk::MenuButton::builder().icon_name("open-menu-symbolic").menu_model(&menu).tooltip_text("Main Menu").primary(true).build());
        header.pack_end(&self.end);

        // Hidden while there is one tab, like the Mac's tab bar.
        let bar = adw::TabBar::builder().view(&self.tab_view).autohide(true).build();
        bar.set_end_action_widget(Some(&gtk::Button::builder().icon_name("tab-new-symbolic").tooltip_text("New Tab (Ctrl+T)").action_name("win.new-tab").css_classes(["flat"]).build()));

        let tv = adw::ToolbarView::new();
        tv.add_top_bar(&header);
        tv.add_top_bar(&bar);
        tv.set_content(Some(&self.tab_view));
        self.window.set_content(Some(&tv));

        let menu = gio::Menu::new();
        menu.append(Some("Move to New Window"), Some("tab.move-to-new-window"));
        let close = gio::Menu::new();
        close.append(Some("Close Other Tabs"), Some("tab.close-others"));
        close.append(Some("Close"), Some("tab.close"));
        menu.append_section(None, &close);
        self.tab_view.set_menu_model(Some(&menu));
    }

    fn add_actions(self: &Rc<Self>) {
        let new_tab = gio::SimpleAction::new("new-tab", None);
        let weak = Rc::downgrade(self);
        new_tab.connect_activate(move |_, _| {
            if let Some(h) = weak.upgrade() {
                h.add_tab();
            }
        });
        self.window.add_action(&new_tab);

        let tab_action = |name: &str, f: fn(&Rc<TabWindow>, &adw::TabPage)| {
            let a = gio::SimpleAction::new(name, None);
            let weak = Rc::downgrade(self);
            a.connect_activate(move |_, _| {
                // the right-clicked tab (the menu resets it after the action), else the selected one
                if let Some(h) = weak.upgrade()
                    && let Some(page) = h.menu_page.borrow().clone().or_else(|| h.tab_view.selected_page())
                {
                    f(&h, &page);
                }
            });
            self.tab_actions.add_action(&a);
        };
        tab_action("move-to-new-window", |h, page| h.move_to_new_window(page));
        tab_action("close-others", |h, page| h.tab_view.close_other_pages(page));
        tab_action("close", |h, page| h.tab_view.close_page(page));
        self.window.insert_action_group("tab", Some(&self.tab_actions));
    }

    fn move_to_new_window(&self, page: &adw::TabPage) {
        if self.tab_view.n_pages() < 2 {
            return;
        }
        let Some(app) = self.app() else { return };
        let other = TabWindow::new(&app);
        self.tab_view.transfer_page(page, &other.tab_view, 0);
        other.window.present();
    }

    /// Window-level "win.*" actions (shortcuts, header bar) that run the
    /// selected tab's action of the same name.
    fn forward_actions(self: &Rc<Self>, t: &DocTab) {
        for name in t.actions.list_actions() {
            if self.window.lookup_action(&name).is_some() {
                continue;
            }
            let a = gio::SimpleAction::new(&name, t.actions.action_parameter_type(&name).as_deref());
            let weak = Rc::downgrade(self);
            let n = name.to_string();
            a.connect_activate(move |_, v| {
                if let Some(t) = weak.upgrade().and_then(|h| h.selected()) {
                    t.actions.activate_action(&n, v);
                }
            });
            self.window.add_action(&a);
        }
    }

    fn connect_tab_view(self: &Rc<Self>) {
        let weak = Rc::downgrade(self);
        self.tab_view.connect_page_attached(move |_, page, _| {
            if let (Some(h), Some(t)) = (weak.upgrade(), tab::of_page(page)) {
                h.start.add_named(&t.header_start, Some(&t.id));
                h.title.add_named(&t.title, Some(&t.id));
                h.end.add_named(&t.header_end, Some(&t.id));
                h.forward_actions(&t);
                t.attached(&h, page);
            }
        });
        let weak = Rc::downgrade(self);
        self.tab_view.connect_page_detached(move |view, page, _| {
            let Some(h) = weak.upgrade() else { return };
            if let Some(t) = tab::of_page(page) {
                h.start.remove(&t.header_start);
                h.title.remove(&t.title);
                h.end.remove(&t.header_end);
            }
            if view.n_pages() == 0 {
                // its last tab closed or went to another window
                let w = h.window.clone();
                glib::idle_add_local_once(move || w.close());
            }
        });
        let weak = Rc::downgrade(self);
        self.tab_view.connect_selected_page_notify(move |_| {
            if let Some(h) = weak.upgrade()
                && let Some(t) = h.selected()
            {
                h.start.set_visible_child_name(&t.id);
                h.title.set_visible_child_name(&t.id);
                h.end.set_visible_child_name(&t.id);
                t.update_title();
            }
        });
        self.tab_view.connect_close_page(|view, page| {
            match tab::of_page(page) {
                Some(t) => t.close_page(view, page),
                None => view.close_page_finish(page, true),
            }
            glib::Propagation::Stop
        });
        // a tab dropped outside every ReaderDeck window
        let weak = Rc::downgrade(self);
        self.tab_view.connect_create_window(move |_| {
            let app = weak.upgrade()?.app()?;
            let other = TabWindow::new(&app);
            other.window.present();
            Some(other.tab_view.clone())
        });
        let weak = Rc::downgrade(self);
        self.tab_view.connect_setup_menu(move |view, page| {
            let Some(h) = weak.upgrade() else { return };
            *h.menu_page.borrow_mut() = page.cloned();
            let several = view.n_pages() > 1;
            for name in ["move-to-new-window", "close-others"] {
                if let Some(a) = h.tab_actions.lookup_action(name).and_downcast::<gio::SimpleAction>() {
                    a.set_enabled(several);
                }
            }
        });
    }

    /// Closes the tabs one by one (each asks about unsaved changes); the
    /// window closes with its last tab.
    fn close_request(&self) -> glib::Propagation {
        let pages: Vec<adw::TabPage> = (0..self.tab_view.n_pages()).map(|i| self.tab_view.nth_page(i)).collect();
        if pages.is_empty() {
            return glib::Propagation::Proceed;
        }
        for p in pages.iter().rev() {
            self.tab_view.close_page(p);
        }
        glib::Propagation::Stop
    }
}
