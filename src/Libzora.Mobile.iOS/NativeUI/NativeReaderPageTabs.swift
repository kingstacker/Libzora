import SwiftUI

/// Only the rail observes the current book's list, not the reader or its toolbars.
@MainActor
final class NativePageTabStream: ObservableObject {
    @Published private(set) var tabs: [NativePageTab] = []
    @Published var currentIDs: Set<String> = []
    @Published var scrollTarget: String?
    // A timer cancellation (toolbar, drag, layout change) must never open the rail.
    @Published var smartCollapsed = false
    @Published private(set) var activityRevision = 0

    func recordActivity() { activityRevision &+= 1 }

    func update(_ items: [NativePageTab]) {
        guard tabs != items else { return }
        scrollTarget = NativePageTab.insertedID(from: tabs, to: items)
        tabs = items
        recordActivity()
    }

    func reset() {
        tabs = []
        currentIDs = []
        scrollTarget = nil
        smartCollapsed = false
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
    let onJump: (NativePageTab) -> Void
    let onEdit: (NativePageTab) -> Void
    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver
    @Environment(\.accessibilitySwitchControlEnabled) private var switchControl
    @State private var touching = false
    @State private var scrolling = false

    var body: some View {
        let countdown = stream.smartCollapsed ? nil : NativePageTabAutoCollapse(mode: mode, chrome: chrome, touching: touching,
            scrolling: scrolling, assisted: voiceOver || switchControl, revision: stream.activityRevision, margin: margin)
        GeometryReader { geometry in
            if let layout = NativePageTabLayout(count: stream.tabs.count, in: geometry.size,
                    mode: mode, collapsed: stream.smartCollapsed,
                    margin: margin, top: top, bottom: bottom) {
                NativePageTabOverlay(tabs: stream.tabs, currentIDs: stream.currentIDs, layout: layout, scrollTarget: $stream.scrollTarget,
                    onInteraction: { active in
                        touching = active
                        // A fast tap can begin and end within a single render pass.
                        if !active { stream.recordActivity() }
                    }, onJump: { tab in
                        if layout.tapExpands {
                            stream.smartCollapsed = false
                        } else {
                            onJump(tab)
                        }
                    }, onEdit: onEdit)
                    .modifier(PageTabScrollObserver(scrolling: $scrolling))
                    .position(x: layout.frame.maxX - layout.hitWidth / 2, y: layout.frame.midY)
                    .task(id: countdown) {
                        guard let countdown else { return }
                        do { try await Task.sleep(nanoseconds: countdown.delayNanoseconds) }
                        catch { return }
                        guard !Task.isCancelled else { return }
                        stream.smartCollapsed = true
                    }
                    .onDisappear {
                        touching = false
                        scrolling = false
                    }
            }
        }
    }
}

private struct PageTabScrollObserver: ViewModifier {
    @Binding var scrolling: Bool

    func body(content: Content) -> some View {
        if #available(iOS 18.0, *) {
            // Include deceleration after the finger leaves the rail.
            content.onScrollPhaseChange { _, phase in scrolling = phase != .idle }
        } else {
            content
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
            .onDisappear {
                guard session.appearanceSessionId == sessionId else { return }
                session.pageTabs.recordActivity()
            }
    }

    private func save(_ title: String, _ color: String) async throws {
        var args: [String: Any] = ["sessionId": sessionId, "title": title, "color": color]
        if let tab = request.tab { args["id"] = tab.id }
        if let annotation = request.annotationId { args["annotationId"] = annotation }
        try await store.command("reader.pageTabSave", args)
        guard session.appearanceSessionId == sessionId else { return }
        if store.preferences.readerPageTabMode == 3 {
            store.showToast(L("页边贴已保存，可在阅读设置中显示。"), success: true)
        }
    }

    private func remove() async throws {
        guard let tab = request.tab else { return }
        try await store.command("reader.pageTabDelete", ["sessionId": sessionId, "id": tab.id])
    }
}
