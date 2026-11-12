import AppKit
import ReaderDeckEngine
import SwiftUI
import UniformTypeIdentifiers

struct Sidebar: View {
    let model: DocumentModel
    @Binding var tab: SidebarTab

    var body: some View {
        VStack(spacing: 0) {
            Picker("", selection: $tab) {
                ForEach(SidebarTab.allCases, id: \.self) { Text($0.rawValue).tag($0) }
            }
            .pickerStyle(.segmented).labelsHidden().padding(8)
            switch tab {
            case .thumbnails: Thumbnails(model: model)
            case .outline: OutlineList(model: model)
            case .search: SearchResults(model: model)
            }
        }
    }
}

struct Thumbnails: View {
    let model: DocumentModel
    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(spacing: 10) {
                    ForEach(0..<model.pageCount, id: \.self) { i in
                        ThumbnailCell(model: model, page: i, generation: model.layoutGeneration &+ model.generation)
                            .id(i)
                            .onTapGesture { model.go(to: i) }
                            .contextMenu { PageMenu(model: model, page: i) }
                    }
                }
                .padding(10)
            }
            .onChange(of: model.currentPage) { _, p in withAnimation { proxy.scrollTo(p, anchor: .center) } }
        }
    }
}

struct ThumbnailCell: View {
    let model: DocumentModel
    let page: Int
    let generation: Int
    @State private var image: CGImage?

    var body: some View {
        VStack(spacing: 4) {
            Group {
                if let image {
                    Image(decorative: image, scale: 2).resizable().scaledToFit()
                } else {
                    Rectangle().fill(.white).aspectRatio(aspect, contentMode: .fit)
                }
            }
            .frame(maxWidth: 150)
            .shadow(radius: 1)
            .overlay(RoundedRectangle(cornerRadius: 2).stroke(model.currentPage == page ? Color.accentColor : .clear, lineWidth: 3))
            Text("\(page + 1)").font(.caption).foregroundStyle(.secondary)
        }
        .task(id: generation) { image = await model.thumbnail(page) }
    }

    private var aspect: CGFloat {
        let s = model.pageSizes[safe: page] ?? CGSize(width: 1, height: 1.4)
        return s.width / max(s.height, 1)
    }
}

/// Page tools (context menu on a thumbnail).
struct PageMenu: View {
    let model: DocumentModel
    let page: Int
    var body: some View {
        Button("Rotate left") { model.rotate(page, by: -1) }
        Button("Rotate right") { model.rotate(page, by: 1) }
        Divider()
        Button("Move up") { model.movePage(page, by: -1) }.disabled(page == 0)
        Button("Move down") { model.movePage(page, by: 1) }.disabled(page >= model.pageCount - 1)
        Divider()
        Button("Insert blank page after") { model.insertBlankPage(after: page) }
        Button("Insert pages from file after…") {
            let panel = NSOpenPanel()
            panel.allowedContentTypes = [.pdf]
            if panel.runModal() == .OK, let u = panel.url { model.insertPages(from: u, after: page) }
        }
        Button("Extract page…") {
            let panel = NSSavePanel()
            panel.allowedContentTypes = [.pdf]
            panel.nameFieldStringValue = "Page \(page + 1).pdf"
            if panel.runModal() == .OK, let u = panel.url { model.extractPages([page], to: u) }
        }
        Divider()
        Button("Delete page", role: .destructive) { model.deletePage(page) }.disabled(model.pageCount <= 1)
    }
}

struct OutlineList: View {
    let model: DocumentModel
    var body: some View {
        if model.outline.isEmpty {
            ContentUnavailableView("No bookmarks", systemImage: "bookmark")
        } else {
            List(model.outline, children: \.children) { item in
                Button {
                    if let p = item.pageIndex { model.go(to: p) }
                } label: {
                    HStack {
                        Text(item.title).lineLimit(2)
                        Spacer()
                        if let p = item.pageIndex { Text("\(p + 1)").foregroundStyle(.secondary).font(.caption) }
                    }
                }
                .buttonStyle(.plain)
            }
            .listStyle(.sidebar)
        }
    }
}

struct SearchResults: View {
    let model: DocumentModel
    var body: some View {
        VStack(spacing: 0) {
            HStack {
                if model.isSearching { ProgressView().controlSize(.small) }
                Text(model.searchHits.isEmpty ? (model.searchQuery.isEmpty ? "Type in the search field" : "No results")
                     : "\(model.searchHits.count) results").font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button { model.showHit((model.currentHit ?? 0) - 1) } label: { Image(systemName: "chevron.up") }
                    .disabled(model.searchHits.isEmpty)
                Button { model.showHit((model.currentHit ?? -1) + 1) } label: { Image(systemName: "chevron.down") }
                    .disabled(model.searchHits.isEmpty)
            }
            .buttonStyle(.borderless)
            .padding(.horizontal, 10).padding(.bottom, 6)
            List(Array(model.searchHits.enumerated()), id: \.offset) { i, hit in
                VStack(alignment: .leading, spacing: 2) {
                    Text("Page \(hit.page + 1)").font(.caption.bold())
                    Text(hit.context).font(.caption).lineLimit(2)
                }
                .padding(4)
                .background(model.currentHit == i ? Color.accentColor.opacity(0.2) : .clear)
                .contentShape(Rectangle())
                .onTapGesture { model.showHit(i) }
            }
            .listStyle(.sidebar)
        }
    }
}
