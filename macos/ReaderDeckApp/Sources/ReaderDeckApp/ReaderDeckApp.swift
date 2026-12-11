import AboutKit
import AppKit
import ReaderDeckEngine
import SwiftUI
import UniformTypeIdentifiers

@main
struct ReaderDeckApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @State private var signatures = SignatureStore()
    private var app: AppState { AppState.shared }

    var body: some Scene {
        WindowGroup("ReaderDeck", for: URL.self) { $url in
            DocumentWindow(url: url)
                .frame(minWidth: 700, minHeight: 500)
                .modifier(OpenerRegistration(isWelcome: url == nil))
                .environment(signatures)
                .environment(app)
        }
        .commands { AppCommands() }
        // Don't resurrect old (possibly empty) windows on relaunch; files
        // reopen at their remembered page instead.
        .restorationBehavior(.disabled)

        // ReaderDeck › About ReaderDeck: the shared About page (AboutKit, synced into
        // ReaderDeckApp/Sources/AboutKit; ReaderDeck's changelog and licences are in
        // about-page.json at the repo root).
        Window("About ReaderDeck", id: AboutWindow.id) {
            AboutView(version: AboutWindow.version)
                .frame(minWidth: 380, idealWidth: 460, minHeight: 480, idealHeight: 820)
        }
        .windowResizability(.contentMinSize)
        .defaultSize(width: 460, height: 820)
        .restorationBehavior(.disabled)
    }
}

enum AboutWindow {
    static let id = "about"
    static var version: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "dev"
    }
}

/// Hands SwiftUI's openWindow to AppState and reports which windows are
/// empty welcome windows vs document windows.
struct OpenerRegistration: ViewModifier {
    let isWelcome: Bool
    @Environment(\.openWindow) private var openWindow
    @State private var window: NSWindow?

    func body(content: Content) -> some View {
        content
            .background(WindowAccessor(window: $window))
            .onAppear { AppState.shared.registerOpener(openWindow) }
            .onChange(of: window) { _, w in
                guard let w else { return }
                if isWelcome { AppState.shared.welcomeAppeared(w) } else { AppState.shared.documentAppeared() }
            }
    }
}

@MainActor
@Observable
final class AppState {
    static let shared = AppState()
    private var openWindowAction: OpenWindowAction?
    private var pending: [URL] = []
    private var models: [WeakModel] = []
    private var welcomeWindows: [WeakWindow] = []
    private var lastDocumentShown: Date?

    /// Files from Finder / `open` / the Dock. Opened as soon as some window
    /// has registered SwiftUI's openWindow action.
    func open(_ urls: [URL]) {
        guard let action = openWindowAction else { pending += urls; return }
        for u in urls { open(u, with: action) }
    }

    /// Every open request goes through here: a file that is already open in
    /// a window (or tab) is not opened again; that window comes to the front.
    /// SwiftUI only merges identical URLs, so this compares the file itself
    /// (a hard link, symlink or other spelling of an open file counts too).
    func open(_ url: URL, with action: OpenWindowAction) {
        guard let w = window(showing: url) else { action(value: url); return }
        if w.isMiniaturized { w.deminiaturize(nil) }
        w.tabGroup?.selectedWindow = w
        w.makeKeyAndOrderFront(nil)
        NSApp.activate()
        // The empty window SwiftUI makes for a Finder "open" event would stay.
        documentAppeared()
    }

    private func window(showing url: URL) -> NSWindow? {
        CloseGuard.registry.values.first { g in
            guard g.window != nil, let open = g.model?.url else { return false }
            return Self.sameFile(open, url)
        }?.window
    }

    nonisolated static func sameFile(_ a: URL, _ b: URL) -> Bool {
        if a.standardizedFileURL.resolvingSymlinksInPath().path == b.standardizedFileURL.resolvingSymlinksInPath().path { return true }
        func fileID(_ u: URL) -> (NSCopying & NSSecureCoding & NSObjectProtocol)? {
            var u = u
            u.removeAllCachedResourceValues()  // a save replaces the file
            return (try? u.resourceValues(forKeys: [.fileResourceIdentifierKey]))?.fileResourceIdentifier
        }
        guard let ia = fileID(a), let ib = fileID(b) else { return false }
        return ia.isEqual(ib)
    }

    func registerOpener(_ action: OpenWindowAction) {
        openWindowAction = action
        let p = pending
        pending = []
        if !p.isEmpty { open(p) }
    }

    /// SwiftUI creates an empty window at launch and another one for each
    /// "open file" event; once a document window is up they are clutter.
    func welcomeAppeared(_ w: NSWindow) {
        if let t = lastDocumentShown, Date().timeIntervalSince(t) < 3 { closeLater(w) }
        else { welcomeWindows.append(WeakWindow(window: w)) }
    }

    func documentAppeared() {
        lastDocumentShown = Date()
        for w in welcomeWindows.compactMap(\.window) { closeLater(w) }
        welcomeWindows = []
    }

    private func closeLater(_ w: NSWindow) {
        Task { @MainActor in
            try? await Task.sleep(for: .milliseconds(100))
            w.performClose(nil)
        }
    }

    struct WeakWindow { weak var window: NSWindow? }

    func register(_ m: DocumentModel) {
        models.removeAll { $0.model == nil }
        if !models.contains(where: { $0.model === m }) { models.append(WeakModel(model: m)) }
    }
    var dirtyModels: [DocumentModel] { models.compactMap(\.model).filter(\.isDirty) }

    static func openPanel(_ openWindow: OpenWindowAction) {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.pdf]
        panel.allowsMultipleSelection = true
        if panel.runModal() == .OK { for u in panel.urls { shared.open(u, with: openWindow) } }
    }

    struct WeakModel { weak var model: DocumentModel? }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    func application(_ application: NSApplication, open urls: [URL]) {
        MainActor.assumeIsolated { AppState.shared.open(urls) }
    }


    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        MainActor.assumeIsolated {
            let dirty = AppState.shared.dirtyModels
            guard !dirty.isEmpty else { return .terminateNow }
            let alert = NSAlert()
            alert.messageText = "You have unsaved changes in \(dirty.count) document\(dirty.count == 1 ? "" : "s")."
            alert.informativeText = dirty.map(\.title).joined(separator: "\n")
            alert.addButton(withTitle: "Cancel")
            alert.addButton(withTitle: "Quit without saving")
            return alert.runModal() == .alertSecondButtonReturn ? .terminateNow : .terminateCancel
        }
    }
}

extension Notification.Name {
    static let showSignatures = Notification.Name("ReaderDeck.showSignatures")
}

struct DocumentKey: FocusedValueKey { typealias Value = DocumentModel }
extension FocusedValues {
    var document: DocumentModel? {
        get { self[DocumentKey.self] }
        set { self[DocumentKey.self] = newValue }
    }
}

struct AppCommands: Commands {
    @FocusedValue(\.document) private var doc
    @Environment(\.openWindow) private var openWindow

    var body: some Commands {
        CommandGroup(replacing: .appInfo) {
            Button("About ReaderDeck") { openWindow(id: AboutWindow.id) }
        }
        CommandGroup(replacing: .newItem) {
            Button("Open…") { AppState.openPanel(openWindow) }.keyboardShortcut("o")
            Menu("Open Recent") {
                ForEach(NSDocumentController.shared.recentDocumentURLs, id: \.self) { u in
                    Button(u.lastPathComponent) { AppState.shared.open(u, with: openWindow) }
                }
                Divider()
                Button("Clear Menu") { NSDocumentController.shared.clearRecentDocuments(nil) }
            }
        }
        CommandGroup(replacing: .saveItem) {
            Button("Close") { CloseGuard.closeKeyWindow() }.keyboardShortcut("w")
            Button("Save") { if let doc { Task { _ = await doc.save() } } }
                .keyboardShortcut("s").disabled(doc?.state != .ready)
            Button("Save As…") {
                guard let doc else { return }
                let panel = NSSavePanel()
                panel.allowedContentTypes = [.pdf]
                panel.nameFieldStringValue = doc.url?.lastPathComponent ?? "Document.pdf"
                if panel.runModal() == .OK, let u = panel.url { Task { _ = await doc.save(to: u) } }
            }
            .keyboardShortcut("s", modifiers: [.command, .shift]).disabled(doc?.state != .ready)
        }
        CommandGroup(replacing: .printItem) {
            Button("Print…") {
                if let doc {
                    let w = NSApp.keyWindow
                    Task { await doc.finishPendingEdits(); Printing.printDocument(doc, window: w) }
                }
            }
                .keyboardShortcut("p").disabled(doc?.state != .ready)
        }
        CommandMenu("View") {
            Button("Zoom In") { doc?.zoomIn() }.keyboardShortcut("+")
            Button("Zoom Out") { doc?.zoomOut() }.keyboardShortcut("-")
            Button("Actual Size") { doc?.actualSize() }.keyboardShortcut("0")
            Button("Fit Width") { doc?.fitWidth() }.keyboardShortcut("9")
            Divider()
            Button("Next Page") { if let d = doc { d.go(to: d.currentPage + 1) } }.keyboardShortcut(.downArrow, modifiers: [.command, .option])
            Button("Previous Page") { if let d = doc { d.go(to: d.currentPage - 1) } }.keyboardShortcut(.upArrow, modifiers: [.command, .option])
        }
        CommandMenu("Tools") {
            ForEach(Tool.allCases.filter { $0 != .signature }) { t in
                Button(t.label) { doc?.setTool(t) }
            }
            Divider()
            Button("Find Next") { if let d = doc { d.showHit((d.currentHit ?? -1) + 1) } }.keyboardShortcut("g")
            Button("Find Previous") { if let d = doc { d.showHit((d.currentHit ?? 0) - 1) } }.keyboardShortcut("g", modifiers: [.command, .shift])
            Divider()
            Button("Rotate Page Right") { if let d = doc { d.rotate(d.currentPage, by: 1) } }.keyboardShortcut("r")
            Button("Rotate Page Left") { if let d = doc { d.rotate(d.currentPage, by: -1) } }.keyboardShortcut("l")
            Divider()
            Button("Manage Signatures…") { NotificationCenter.default.post(name: .showSignatures, object: nil) }
        }
    }
}
