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
        NavigationSplitView {
            Sidebar(model: model, tab: $sidebar)
                .navigationSplitViewColumnWidth(min: 170, ideal: 210, max: 320)
        } detail: {
            VStack(spacing: 0) {
                banners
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
                Button("Fit width") { model.fitWidth() }
                Button("Actual size") { model.actualSize() }
                ForEach([50, 75, 100, 125, 150, 200, 300, 400], id: \.self) { z in Button("\(z)%") { model.zoom = Double(z) / 100 } }
            }
            .frame(width: 70)
            Button { model.zoomIn() } label: { Image(systemName: "plus.magnifyingglass") }.help("Zoom in")
        }
        ToolbarItemGroup {
            Picker("Tool", selection: Bindable(model).tool) {
                ForEach(Tool.allCases) { t in Label(t.label, systemImage: t.symbol).tag(t) }
            }
            .pickerStyle(.segmented)
            .labelStyle(.iconOnly)
            .help("Tools: select/fill, highlight, underline, strike out, draw, note, add text, signature")
            Menu {
                ForEach(signatures.signatures) { sig in
                    Button {
                        signatures.selectedID = sig.id
                        model.tool = .signature
                    } label: {
                        if let img = sig.image { Image(nsImage: img.resized(height: 24)) }
                        Text(signatures.selectedID == sig.id ? "✓ Signature \(sig.id.suffix(4))" : "Signature \(sig.id.suffix(4))")
                    }
                }
                Divider()
                Button("Manage signatures…") { showSignatures = true }
            } label: { Image(systemName: "signature") }
            .help("Saved signatures")
        }
        ToolbarItemGroup {
            Button { Printing.printDocument(model, window: window) } label: { Image(systemName: "printer") }.help("Print")
            Button { Task { await save() } } label: { Image(systemName: "square.and.arrow.down") }.help("Save")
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
                        Button { openWindow(value: u) } label: {
                            Label(u.lastPathComponent, systemImage: "doc.richtext").frame(maxWidth: 320, alignment: .leading)
                        }.buttonStyle(.link)
                    }
                }
            }
        }
        .frame(minWidth: 500, maxWidth: .infinity, minHeight: 400, maxHeight: .infinity)
        .dropDestination(for: URL.self) { urls, _ in
            for u in urls where u.pathExtension.lowercased() == "pdf" { openWindow(value: u) }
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
    }

    static var registry: [ObjectIdentifier: CloseGuard] = [:]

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
