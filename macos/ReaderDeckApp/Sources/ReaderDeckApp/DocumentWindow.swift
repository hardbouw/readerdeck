import AppKit
import ReaderDeckEngine
import SwiftUI
import UniformTypeIdentifiers

enum SidebarTab: String, CaseIterable { case thumbnails = "Pages", outline = "Bookmarks", search = "Search" }

struct DocumentWindow: View {
    let url: URL?
    @Environment(SignatureStore.self) private var signatures
    @Environment(AppState.self) private var app
    @State private var model = DocumentModel()
    @State private var sidebar: SidebarTab = .thumbnails
    @State private var showSignatures = false
    @State private var password = ""
    @State private var window: NSWindow?
    @State private var closeGuard = CloseGuard()

    var body: some View {
        content
            .navigationTitle(model.title)
            .navigationSubtitle(subtitle)
            .focusedSceneValue(\.document, model)
            .background(WindowAccessor(window: $window))
            .task(id: url) {
                if let url { await model.open(url) }
                app.register(model)
            }
            .sheet(isPresented: $showSignatures) { SignatureManager(store: signatures) }
            .onChange(of: model.isDirty) { _, dirty in window?.isDocumentEdited = dirty }
            .onChange(of: model.currentPage) { _, _ in model.rememberPosition() }
            .onChange(of: window) { _, w in if let w { closeGuard.install(on: w, model: model) } }
            .onReceive(NotificationCenter.default.publisher(for: .showSignatures)) { _ in
                if window?.isKeyWindow ?? false { showSignatures = true }
            }
    }

    private var subtitle: String {
        var parts: [String] = []
        if model.pageCount > 0 { parts.append("Page \(model.currentPage + 1) of \(model.pageCount)") }
        if !model.securityDescription.isEmpty { parts.append("🔒 \(model.securityDescription)") }
        if model.isSigned { parts.append("Signed") }
        if model.isDirty { parts.append("Edited") }
        return parts.joined(separator: " · ")
    }

    @ViewBuilder private var content: some View {
        switch model.state {
        case .empty:
            WelcomeView()
        case .loading:
            ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
        case .needsPassword(let wrong):
            passwordView(wrong: wrong)
        case .unsupportedSecurity(let filter):
            unsupportedView(filter)
        case .failed(let msg):
            ContentUnavailableView("Cannot open document", systemImage: "exclamationmark.triangle", description: Text(msg))
        case .ready:
            readyView
        }
    }

    private var readyView: some View {
        HStack(spacing: 0) {
            ToolRail(model: model, signatures: signatures, showSignatures: $showSignatures,
                     print: { printDocument() }, save: { Task { await save() } })
            Divider()
            splitView
        }
    }

    private func printDocument() {
        Task {
            await model.finishPendingEdits()
            Printing.printDocument(model, window: window)
        }
    }

    private var splitView: some View {
        NavigationSplitView {
            Sidebar(model: model, tab: $sidebar)
                .navigationSplitViewColumnWidth(min: 170, ideal: 210, max: 320)
        } detail: {
            VStack(spacing: 0) {
                banners
                placementHint
                DocumentCanvas(model: model, signatures: signatures, zoom: model.zoom, generation: model.generation,
                               layoutGeneration: model.layoutGeneration, scrollRequestID: model.scrollRequestID,
                               fitWidthRequested: model.fitWidthRequested, tool: model.tool)
                if let msg = model.statusMessage {
                    HStack {
                        Text(msg).font(.callout)
                        Spacer()
                        Button { model.statusMessage = nil } label: { Image(systemName: "xmark") }.buttonStyle(.borderless)
                    }
                    .padding(.horizontal, 10).padding(.vertical, 5)
                    .background(.bar)
                }
            }
            .toolbar { toolbar }
        }
        .searchable(text: Bindable(model).searchQuery, placement: .toolbar, prompt: "Search")
        .onSubmit(of: .search) { sidebar = .search; model.runSearch() }
    }

    /// Instructions while a signature is armed or being positioned.
    @ViewBuilder private var placementHint: some View {
        if model.pendingSignature != nil {
            hint("Drag the signature to move it, drag its corner to resize. Return or click outside to place it; Delete removes it.")
        } else if model.armedSignature != nil {
            hint("Click on the page where the signature should go. Esc cancels.")
        }
    }

    private func hint(_ text: String) -> some View {
        HStack {
            Image(systemName: "signature")
            Text(text).font(.callout)
            Spacer()
        }
        .padding(8)
        .background(Color.accentColor.opacity(0.18))
    }

    @ViewBuilder private var banners: some View {
        if model.formType == .xfaFull || model.formType == .xfaForeground {
            banner("This is an XFA form. ReaderDeck shows \(PDFiumVariant.current == .v8 ? "its XFA rendering" : "the static fallback"); for full XFA behaviour open it in Adobe Reader.",
                   adobe: true)
        } else if model.isSigned {
            banner("This document is signed. Edits are saved incrementally so existing signatures stay valid; page changes (rotate, delete, move) will invalidate them.", adobe: false)
        }
    }

    private func banner(_ text: String, adobe: Bool) -> some View {
        HStack {
            Image(systemName: "info.circle")
            Text(text).font(.callout)
            Spacer()
            if adobe, model.adobeReaderURL != nil { Button("Open in Adobe Reader") { model.openInAdobe() } }
        }
        .padding(8)
        .background(Color.accentColor.opacity(0.12))
    }

    @ToolbarContentBuilder private var toolbar: some ToolbarContent {
        ToolbarItemGroup(placement: .navigation) {
            Button { model.go(to: model.currentPage - 1) } label: { Image(systemName: "chevron.up") }.help("Previous page")
            Button { model.go(to: model.currentPage + 1) } label: { Image(systemName: "chevron.down") }.help("Next page")
            PageField(model: model)
        }
        ToolbarItemGroup {
            Button { model.zoomOut() } label: { Image(systemName: "minus.magnifyingglass") }.help("Zoom out")
            Menu("\(Int((model.zoom * 100).rounded()))%") {
                Button("Automatic") { model.automaticZoom() }
                Button("Fit width") { model.fitWidth() }
                Button("Actual size") { model.actualSize() }
                ForEach([50, 75, 100, 125, 150, 200, 300, 400], id: \.self) { z in Button("\(z)%") { model.setZoom(Double(z) / 100) } }
            }
            .frame(width: 70)
            Button { model.zoomIn() } label: { Image(systemName: "plus.magnifyingglass") }.help("Zoom in")
        }
    }

    private func save() async { _ = await model.save() }

    private func passwordView(wrong: Bool) -> some View {
        VStack(spacing: 14) {
            Image(systemName: "lock.doc").font(.system(size: 48)).foregroundStyle(.secondary)
            Text("“\(url?.lastPathComponent ?? "")” is password protected").font(.title3)
            SecureField("Password", text: $password).frame(width: 260)
                .onSubmit { Task { await model.retry(password: password) } }
            if wrong { Text("Wrong password. Try again.").foregroundStyle(.red) }
            Button("Open") { Task { await model.retry(password: password) } }.keyboardShortcut(.defaultAction)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func unsupportedView(_ filter: String) -> some View {
        VStack(spacing: 14) {
            Image(systemName: "lock.shield").font(.system(size: 48)).foregroundStyle(.secondary)
            Text("This document uses \(filterDescription(filter)) security").font(.title3)
            Text("ReaderDeck (PDFium) cannot open it.").foregroundStyle(.secondary)
            if model.adobeReaderURL != nil {
                Button("Open in Adobe Reader") { model.openInAdobe() }.keyboardShortcut(.defaultAction)
            } else {
                Text("Adobe Reader is not installed. Install it to open rights-managed or certificate-encrypted PDFs.")
                    .foregroundStyle(.secondary).multilineTextAlignment(.center).frame(width: 380)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func filterDescription(_ f: String) -> String {
        switch f {
        case "Adobe.APS": "Adobe rights management (Adobe.APS)"
        case "Adobe.PubSec": "certificate (Adobe.PubSec)"
        default: "“\(f)”"
        }
    }
}

struct PageField: View {
    let model: DocumentModel
    @State private var text = ""
    var body: some View {
        HStack(spacing: 4) {
            TextField("", text: $text).frame(width: 44).multilineTextAlignment(.trailing)
                .onSubmit { if let n = Int(text) { model.go(to: n - 1) } }
            Text("/ \(model.pageCount)").foregroundStyle(.secondary).monospacedDigit()
        }
        .onChange(of: model.currentPage, initial: true) { _, p in text = "\(p + 1)" }
    }
}

struct WelcomeView: View {
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        VStack(spacing: 16) {
            Image(systemName: "doc.richtext").font(.system(size: 56)).foregroundStyle(.secondary)
            Text("ReaderDeck").font(.largeTitle.bold())
            Text("Open a PDF to start, or drop one here.").foregroundStyle(.secondary)
            Button("Open…") { AppState.openPanel(openWindow) }.keyboardShortcut("o")
            let recents = NSDocumentController.shared.recentDocumentURLs.prefix(8)
            if !recents.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    Text("Recent").font(.headline).padding(.top, 12)
                    ForEach(Array(recents), id: \.self) { u in
                        Button { AppState.shared.open(u, with: openWindow) } label: {
                            Label(u.lastPathComponent, systemImage: "doc.richtext").frame(maxWidth: 320, alignment: .leading)
                        }.buttonStyle(.link)
                    }
                }
            }
        }
        .frame(minWidth: 500, maxWidth: .infinity, minHeight: 400, maxHeight: .infinity)
        .dropDestination(for: URL.self) { urls, _ in
            for u in urls where u.pathExtension.lowercased() == "pdf" { AppState.shared.open(u, with: openWindow) }
            return true
        }
    }
}

/// Reports the hosting NSWindow as soon as the view is attached to one.
struct WindowAccessor: NSViewRepresentable {
    @Binding var window: NSWindow?
    func makeNSView(context: Context) -> Probe {
        let v = Probe()
        v.onWindow = { w in if window !== w { window = w } }
        return v
    }
    func updateNSView(_ v: Probe, context: Context) {}

    final class Probe: NSView {
        var onWindow: ((NSWindow?) -> Void)?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            let w = window
            // Documents open as tabs of one window, whatever the system's "Prefer
            // tabs" setting. A tab can be dragged out, or moved to a new window
            // from its context menu or the Window menu (AppKit provides both).
            if let w, w.tabbingMode != .preferred {
                w.tabbingIdentifier = "ReaderDeck"
                w.tabbingMode = .preferred
            }
            DispatchQueue.main.async { [weak self] in self?.onWindow?(w) }
        }
    }
}

extension NSImage {
    func resized(height: CGFloat) -> NSImage {
        let w = size.width * height / max(size.height, 1)
        let img = NSImage(size: CGSize(width: w, height: height))
        img.lockFocus()
        draw(in: CGRect(x: 0, y: 0, width: w, height: height))
        img.unlockFocus()
        return img
    }
}

/// Asks Save / Don't Save / Cancel before closing a window with unsaved
/// edits. Rewires the window's close button and is also used by File > Close.
@MainActor
final class CloseGuard: NSObject {
    weak var window: NSWindow?
    weak var model: DocumentModel?

    func install(on w: NSWindow, model m: DocumentModel) {
        window = w
        model = m
        w.standardWindowButton(.closeButton)?.target = self
        w.standardWindowButton(.closeButton)?.action = #selector(closeClicked)
        CloseGuard.registry[ObjectIdentifier(w)] = self
        // Forget the window however it closes (a tab's own close button
        // skips ours), so AppState never brings a closed window back.
        let id = ObjectIdentifier(w)
        if let o = closeObserver { NotificationCenter.default.removeObserver(o) }
        closeObserver = NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: w, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.forget(id) }
        }
    }

    /// Open windows (document and welcome), for close prompts and for
    /// AppState's "is this file already open" check.
    static var registry: [ObjectIdentifier: CloseGuard] = [:]
    private var closeObserver: NSObjectProtocol?

    private func forget(_ id: ObjectIdentifier) {
        CloseGuard.registry[id] = nil
        if let o = closeObserver { NotificationCenter.default.removeObserver(o) }
        closeObserver = nil
    }

    @objc func closeClicked() { requestClose() }

    func requestClose() {
        guard let w = window else { return }
        guard let m = model, m.isDirty else { finish(w); return }
        let alert = NSAlert()
        alert.messageText = "Save changes to “\(m.url?.lastPathComponent ?? "document")”?"
        alert.informativeText = m.isSigned ? "The document is signed; it will be saved incrementally." : "Your changes will be lost if you don’t save them."
        alert.addButton(withTitle: "Save")
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Don’t Save")
        alert.beginSheetModal(for: w) { response in
            Task { @MainActor in
                switch response {
                case .alertFirstButtonReturn: if await m.save() { self.finish(w) }
                case .alertThirdButtonReturn: self.finish(w)
                default: break
                }
            }
        }
    }

    private func finish(_ w: NSWindow) {
        model?.rememberPosition()
        CloseGuard.registry[ObjectIdentifier(w)] = nil
        if let m = model { Task { await m.close() } }
        w.close()
    }

    /// File > Close (Cmd+W) for the key window.
    static func closeKeyWindow() {
        guard let w = NSApp.keyWindow else { return }
        if let g = registry[ObjectIdentifier(w)] { g.requestClose() } else { w.performClose(nil) }
    }
}

/// Left rail with the common functions: tools, saved signatures (click one
/// to place it once), page and file actions.
struct ToolRail: View {
    let model: DocumentModel
    let signatures: SignatureStore
    @Binding var showSignatures: Bool
    let print: () -> Void
    let save: () -> Void

    var body: some View {
        ScrollView {
            VStack(spacing: 2) {
                section("Tools")
                ForEach(Tool.allCases.filter { $0 != .signature }) { t in
                    railButton(t.shortLabel, t.symbol, selected: model.tool == t && model.armedSignature == nil) { model.setTool(t) }
                        .help(t.label)
                }
                section("Sign")
                ForEach(signatures.signatures) { sig in
                    Button { model.arm(sig) } label: {
                        Group {
                            if let img = sig.image {
                                Image(nsImage: img).resizable().scaledToFit()
                            } else {
                                Image(systemName: "signature")
                            }
                        }
                        .frame(width: 58, height: 26)
                        .padding(4)
                        .background(RoundedRectangle(cornerRadius: 6).fill(Color.white))
                        .overlay(RoundedRectangle(cornerRadius: 6)
                            .stroke(model.armedSignature?.id == sig.id ? Color.accentColor : Color.secondary.opacity(0.3),
                                    lineWidth: model.armedSignature?.id == sig.id ? 2 : 1))
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Place signature")
                    .help("Place this signature (click it again to place another)")
                }
                railButton(signatures.signatures.isEmpty ? "New signature" : "Manage", "plus.circle", selected: false) { showSignatures = true }
                section("Page")
                railButton("Rotate", "rotate.right", selected: false) { model.rotate(model.currentPage, by: 1) }
                railButton("Fit width", "arrow.left.and.right", selected: false) { model.fitWidth() }
                section("File")
                railButton("Print", "printer", selected: false, action: print)
                railButton("Save", "square.and.arrow.down", selected: false, action: save)
            }
            .padding(.vertical, 8)
        }
        .frame(width: 78)
        .background(.bar)
    }

    private func section(_ title: String) -> some View {
        Text(title.uppercased())
            .font(.system(size: 9, weight: .semibold))
            .foregroundStyle(.secondary)
            .frame(maxWidth: .infinity)
            .padding(.top, 10).padding(.bottom, 2)
    }

    private func railButton(_ title: String, _ symbol: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            VStack(spacing: 3) {
                Image(systemName: symbol).font(.system(size: 16))
                Text(title).font(.system(size: 10)).lineLimit(1).minimumScaleFactor(0.8)
            }
            .frame(width: 66, height: 44)
            .background(RoundedRectangle(cornerRadius: 7).fill(selected ? Color.accentColor.opacity(0.22) : .clear))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(title)
    }
}
