import SwiftUI

struct NativeCloudVersions: Decodable {
    struct Entry: Decodable, Identifiable { let id: String; let timestamp: Double; let kind: String; let bytes: Int64 }
    let cursor: Int64
    let epoch: Int64
    let exclusiveBytes: Int64
    let needsLocalRestore: Bool
    let items: [Entry]
}
private struct NativeCloudVersionPreview: Decodable {
    struct Book: Decodable, Identifiable { let id: String; let title: String; let missing: Bool }
    let id: String
    let cursor: Int64
    let epoch: Int64
    let added: Int
    let removed: Int
    let changed: Int
    let annotations: Int
    let bookmarks: Int
    let books: [Book]
}

private struct NativeCloudRestoreOutcome: Decodable { let restored: Bool }

struct NativeCloudHistory: View {
    @ObservedObject var store: NativeStore
    @State private var versions: NativeCloudVersions?
    @State private var chosen: NativeCloudVersions.Entry?
    @State private var preview: NativeCloudVersionPreview?
    @State private var book = ""
    @State private var requestRevision = 0
    @State private var busy = false
    @State private var message = ""
    @State private var loadedScope: NativeAccountScope?

    var body: some View {
        NativeForm {
            if busy { Section { ProgressView() } }
            if !message.isEmpty { Section { Text(message).foregroundStyle(NativeTheme.secondary).textSelection(.enabled) } }
            if let current = versions {
                Section {
                    Text(String(format: L("历史快照独占空间：%.1f MB"), Double(current.exclusiveBytes) / 1_000_000))
                    if current.needsLocalRestore {
                        Button(L("应用云端版本")) { act("restore", mode: "AdoptLatest") }
                    } else {
                        Button(L("同步并保存快照")) { act("pin") }
                    }
                }
                if let chosen {
                    Section {
                        Button(L("返回")) { self.chosen = nil; preview = nil }
                        Text(Date(timeIntervalSince1970: chosen.timestamp / 1000).formatted(date: .abbreviated, time: .shortened))
                        if let preview {
                            Text(String(format: L("共 %lld 本书 · %lld 条标注 · %lld 个书签"), Int64(preview.books.count), Int64(preview.annotations), Int64(preview.bookmarks)))
                            Text(String(format: L("完整恢复：新增 %lld 本，移除 %lld 本，修改 %lld 本"), Int64(preview.added), Int64(preview.removed), Int64(preview.changed)))
                            Button(L("合并缺失内容")) { act("restore", mode: "Merge") }
                            Button(L("完整恢复"), role: .destructive) { act("restore", mode: "Replace") }
                        }
                        Button(L("删除快照"), role: .destructive) { act("delete") }
                    }
                    if let preview, !preview.books.isEmpty {
                        Section(header: Text(L("合并所选书籍"))) {
                            ForEach(preview.books) { item in
                                Button { book = item.id; act("restore", mode: "Selected") } label: {
                                    HStack { Text(item.title); Spacer(); Image(systemName: "arrow.uturn.backward") }
                                }
                            }
                        }
                    }
                } else {
                    Section(header: Text(L("历史快照"))) {
                        if current.items.isEmpty { Text(L("暂无历史快照")).foregroundStyle(NativeTheme.secondary) }
                        ForEach(current.items) { item in
                            Button { select(item) } label: {
                                HStack {
                                    VStack(alignment: .leading, spacing: 4) {
                                        Text(Date(timeIntervalSince1970: item.timestamp / 1000).formatted(date: .abbreviated, time: .shortened))
                                        Text(item.kind == "manual" ? L("手动快照") : item.kind == "protection" ? L("恢复前快照") : L("自动快照"))
                                            .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                                    }
                                    Spacer(); Image(systemName: "chevron.right").foregroundStyle(NativeTheme.muted)
                                }
                            }
                        }
                    }
                }
            }
            Section { Button(L("刷新")) { Task { await load() } } }
        }
        .disabled(busy)
        .nativePageBar(title: L("历史快照"))
        .task(id: store.account?.scope) {
            requestRevision += 1; busy = false
            clearHistory()
            await load()
        }
        .accessibilityIdentifier("sync.cloudHistory")
    }

    @MainActor private func clearHistory() {
        loadedScope = nil; versions = nil; chosen = nil; preview = nil; book = ""; message = ""
    }

    @MainActor private func load() async {
        guard !busy, let scope = store.account?.scope else { return }
        requestRevision += 1; let revision = requestRevision
        busy = true; defer { if revision == requestRevision { busy = false } }
        message = ""
        do {
            let result: NativeCloudVersions = try await store.request("settings.sync.history.list", scope.bridgeArguments)
            guard !Task.isCancelled, revision == requestRevision, scope == store.account?.scope else { return }
            loadedScope = scope; versions = result; chosen = nil; preview = nil
        } catch {
            guard !Task.isCancelled, revision == requestRevision, scope == store.account?.scope else { return }
            // A failed refresh confirms neither an empty history nor the previous action targets.
            clearHistory()
            message = error.localizedDescription
        }
    }
    private func select(_ item: NativeCloudVersions.Entry) {
        guard !busy, let scope = loadedScope, scope == store.account?.scope else { return }
        chosen = item; preview = nil
        guard versions?.needsLocalRestore == false else { return }
        requestRevision += 1; let revision = requestRevision
        busy = true
        Task { @MainActor in
            defer { if revision == requestRevision { busy = false } }
            do {
                let value: NativeCloudVersionPreview = try await store.request("settings.sync.history.preview", scope.bridgeArguments.merging(["id": item.id]) { _, b in b })
                guard revision == requestRevision, scope == store.account?.scope,
                      value.cursor == versions?.cursor, value.epoch == versions?.epoch else { return }
                preview = value; message = ""
            } catch { if revision == requestRevision, scope == store.account?.scope { message = error.localizedDescription } }
        }
    }
    private func act(_ command: String, mode: String? = nil) {
        guard !busy, let scope = loadedScope, scope == store.account?.scope, let current = versions else { return }
        var args = scope.bridgeArguments
        args["id"] = chosen?.id ?? "00000000000000000000000000000000"
        args["cursor"] = current.cursor; args["epoch"] = current.epoch
        if let mode { args["mode"] = mode }
        if mode == "Selected" { args["bookId"] = book }
        requestRevision += 1; let revision = requestRevision
        busy = true
        Task { @MainActor in
            defer { if revision == requestRevision { busy = false } }
            do {
                // Native bridge asks for centered destructive confirmation.
                var restored = false
                if command == "restore" {
                    let result: NativeCloudRestoreOutcome = try await store.request("settings.sync.history.restore", args)
                    restored = result.restored
                } else { try await store.command("settings.sync.history." + command, args) }
                guard revision == requestRevision, scope == store.account?.scope else { return }
                busy = false
                if command == "restore" && restored { message = L("恢复已完成，请完全关闭并重新打开应用。") }
                else { await load() }
            } catch { if revision == requestRevision, scope == store.account?.scope { message = error.localizedDescription } }
        }
    }
}
