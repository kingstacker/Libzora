import SwiftUI

struct NativePageTab: Identifiable, Codable, Equatable {
    let id: String
    let title: String
    let color: String
    let quote: String
    let x: Double
    let y: Double
    let left: Bool
}

/// Changes to tab coordinates during a drag must not invalidate the reader or its toolbars.
@MainActor
final class NativePageTabStream: ObservableObject {
    @Published var visible: [NativePageTab] = []
    @Published var reveal: UUID?

    func reset() {
        visible = []
        reveal = nil
    }
}

struct NativePageTabRequest: Identifiable {
    let id = UUID()
    let quote: String
    var tab: NativePageTab?
    var annotationId: String?
}

struct NativeReaderPageTabs: View {
    @ObservedObject var stream: NativePageTabStream
    let mode: Int
    let chrome: Bool
    let margin: CGFloat
    let top: CGFloat
    let bottom: CGFloat
    let onOpen: (NativePageTab) -> Void

    var body: some View {
        if mode != 3, !stream.visible.isEmpty {
            NativePageTabOverlay(
                tabs: stream.visible,
                expanded: mode == 1 || (mode == 0 && chrome) || stream.reveal != nil,
                margin: margin, top: top, bottom: bottom,
                onExpand: { stream.reveal = UUID() }, onOpen: onOpen
            )
            .task(id: stream.reveal) {
                guard let token = stream.reveal else { return }
                try? await Task.sleep(nanoseconds: 4_000_000_000)
                if !Task.isCancelled, stream.reveal == token { stream.reveal = nil }
            }
            .onDisappear { stream.reveal = nil }
            .onChange(of: chrome) { _ in stream.reveal = nil }
        }
    }
}

struct NativeReaderPageTabSheet: View {
    let store: NativeStore
    let session: NativeReaderSession
    let sessionId: String
    let request: NativePageTabRequest

    var body: some View {
        NativePageTabEditor(quote: request.quote, title: request.tab?.title, color: request.tab?.color,
                            onSave: save, onDelete: request.tab == nil ? nil : remove)
    }

    private func save(_ title: String, _ color: String) async throws {
        var args: [String: Any] = ["sessionId": sessionId, "title": title, "color": color]
        if let tab = request.tab { args["id"] = tab.id }
        if let annotation = request.annotationId { args["annotationId"] = annotation }
        try await store.command("reader.pageTabSave", args)
        guard session.appearanceSessionId == sessionId else { return }
        if store.preferences.readerPageTabMode == 3 {
            store.showToast(L("页边贴已保存，可在阅读设置中显示。"), success: true)
        } else {
            session.pageTabs.reveal = UUID()
        }
    }

    private func remove() async throws {
        guard let tab = request.tab else { return }
        try await store.command("reader.pageTabDelete", ["sessionId": sessionId, "id": tab.id])
    }
}
