import SwiftUI

struct NativePageNotes: View {
    @ObservedObject var store: NativeStore
    @ObservedObject var session: NativeReaderSession
    let isManga: Bool
    let close: () -> Void
    @State private var notes: [PageNote]?
    @State private var busy = false
    @State private var error: String?
    private var sessionID: String { session.appearanceSessionId }

    private struct PageNote: Decodable, Identifiable {
        let id: String
        let page: Int
        let label: String
        let quote: String
        let note: String
        let color: String
    }

    var body: some View {
        VStack(spacing: 0) {
            Button { navigate("reader.pageNote.place", ["enabled": true]) } label: {
                Label(L("添加页面批注"), systemImage: "plus.circle").frame(maxWidth: .infinity, minHeight: 44)
            }.accessibilityIdentifier(isManga ? "reader.manga.addNote" : "reader.pdf.addNote")
            if let error { Text(error).font(.footnote).foregroundStyle(.secondary) }
            if let notes {
                if notes.isEmpty {
                    Text(L("本书暂无批注")).foregroundStyle(.secondary).frame(maxHeight: .infinity)
                } else {
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            ForEach(notes) { item in
                                Button { navigate("reader.pageNote.jump", ["id": item.id]) } label: {
                                    HStack(alignment: .top, spacing: 12) {
                                        RoundedRectangle(cornerRadius: 2)
                                            .fill(NativeHighlightPalette.color(for: item.color) ?? .primary)
                                            .frame(width: 3)
                                        VStack(alignment: .leading, spacing: 6) {
                                            Text(isManga ? item.label : (item.label == String(item.page) ? L("第 {0} 页", item.page) : "\(item.label) · \(item.page)"))
                                                .font(.caption).foregroundStyle(.secondary)
                                            if !item.quote.isEmpty { Text(item.quote).font(.callout).lineLimit(3) }
                                            if !item.note.isEmpty { Text(item.note).font(.body).lineLimit(4) }
                                        }.frame(maxWidth: .infinity, alignment: .leading)
                                        Image(systemName: "chevron.right").font(.caption).foregroundStyle(.secondary)
                                    }.padding(.vertical, 14).contentShape(Rectangle())
                                }.buttonStyle(.plain)
                                Divider()
                            }
                        }.padding(.horizontal, 20)
                    }
                }
            } else if error == nil { ProgressView().frame(maxHeight: .infinity) }
        }
        .disabled(busy)
        .task(id: sessionID) {
            do {
                let values: [PageNote] = try await store.request("reader.pageNote.list", ["sessionId": sessionID])
                if !Task.isCancelled { notes = values }
            } catch { if !Task.isCancelled { self.error = error.localizedDescription } }
        }
    }

    private func navigate(_ command: String, _ args: [String: Any]) {
        guard !busy else { return }
        busy = true
        error = nil
        let id = sessionID
        Task {
            defer { busy = false }
            do {
                try await store.command(command, args.merging(["sessionId": id]) { _, new in new })
                if id == sessionID { close() }
            } catch { self.error = error.localizedDescription }
        }
    }
}
