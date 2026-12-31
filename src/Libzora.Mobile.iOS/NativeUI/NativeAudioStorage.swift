import SwiftUI

private struct AudioStorage: Decodable {
    struct Voice: Decodable, Identifiable {
        let id: String
        let name: String
        let bytes: Int64
        let fragmentBytes: Int64
        var label: String { name.isEmpty ? L("未识别的音色") : name }
    }
    struct Book: Decodable, Identifiable {
        let id: String
        let title: String
        let voices: [Voice]
        var bytes: Int64 { voices.reduce(0) { $0 + $1.bytes } }
        var fragments: Int64 { voices.reduce(0) { $0 + $1.fragmentBytes } }
        var label: String { title.isEmpty ? L("未识别的书籍 · {0}", String(id.prefix(6))) : title }
    }
    let revision: String
    let books: [Book]
    var bytes: Int64 { books.reduce(0) { $0 + $1.bytes } }
    var fragments: Int64 { books.reduce(0) { $0 + $1.fragments } }
}

/// A reader sheet is scoped by the managed reader session. Settings can manage the whole device cache.
@MainActor
struct NativeAudioStorage: View {
    let store: NativeStore
    let configuration: String?
    @Environment(\.dismiss) private var dismiss
    @State private var snapshot: AudioStorage?
    @State private var selected: String?
    @State private var pending: Removal?
    @State private var busy = false
    @State private var error: String?

    private struct Removal {
        let title: String
        let revision: String
        let scope: String
        let book: String
        let voice: String
        let bytes: Int64
    }

    private var current: AudioStorage.Book? {
        if configuration != nil { return snapshot?.books.first }
        return snapshot?.books.first { $0.id == selected }
    }

    var body: some View {
        NavigationView {
            List {
                if let error {
                    Section {
                        Text(error).foregroundStyle(NativeTheme.warning)
                        Button(L("重试")) { Task { await load() } }
                    }
                } else if let snapshot {
                    if let current {
                        bookDetails(current, snapshot)
                    } else if snapshot.books.isEmpty {
                        Text(L("暂无可清理的听书音频")).foregroundStyle(.secondary)
                    } else {
                        overview(snapshot)
                    }
                }
            }
            .disabled(busy)
            .overlay { if busy { ProgressView() } }
            .navigationTitle(current == nil ? L("听书缓存") : L("本书听书缓存"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    if selected != nil {
                        Button { selected = nil } label: { Label(L("返回"), systemImage: "chevron.left") }
                            .disabled(busy)
                    }
                }
                ToolbarItem(placement: .confirmationAction) { Button(L("完成")) { dismiss() }.disabled(busy) }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .task { await load() }
        .alert(pending?.title ?? "", isPresented: Binding(get: { pending != nil }, set: { if !$0 { pending = nil } }),
               presenting: pending) { request in
            Button(L("清理"), role: .destructive) { Task { await load(request) } }
            Button(L("取消"), role: .cancel) {}
        } message: { request in
            Text(L("将从本机删除 {0} 音频。书籍和阅读进度会保留。重新生成在线语音可能产生费用。", size(request.bytes)))
        }
    }

    @ViewBuilder private func overview(_ data: AudioStorage) -> some View {
        Section {
            ForEach(data.books) { book in
                Button { selected = book.id } label: {
                    HStack {
                        Text(verbatim: book.label).foregroundStyle(.primary).lineLimit(2)
                        Spacer()
                        Text(size(book.bytes)).foregroundStyle(.secondary).monospacedDigit()
                        Image(systemName: "chevron.right").font(.caption).foregroundStyle(.secondary)
                    }
                }
            }
        } header: { Text(L("全部书籍 · {0}", size(data.bytes))) }
        cleanup(data, book: nil)
    }

    @ViewBuilder private func bookDetails(_ book: AudioStorage.Book, _ data: AudioStorage) -> some View {
        Section {
            ForEach(book.voices) { voice in
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(verbatim: voice.label)
                        Text(size(voice.bytes)).font(.subheadline).foregroundStyle(.secondary).monospacedDigit()
                        if voice.fragmentBytes > 0 {
                            Text(L("其中零散片段 {0}", size(voice.fragmentBytes))).font(.footnote).foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    Button(role: .destructive) {
                        pending = Removal(title: L("清理本书「{0}」的音频？", voice.label), revision: data.revision,
                                          scope: "voice", book: book.id, voice: voice.id, bytes: voice.bytes)
                    } label: { Image(systemName: "trash").frame(width: 44, height: 44) }
                    .buttonStyle(.borderless)
                    .accessibilityLabel(L("清理本书「{0}」的音频？", voice.label))
                }
            }
        } header: {
            Text(verbatim: (configuration != nil ? (store.readerBook?.title ?? store.session.state.title) : book.label)
                 + " · " + size(book.bytes)).textCase(nil)
        }
        cleanup(data, book: book)
    }

    @ViewBuilder private func cleanup(_ data: AudioStorage, book: AudioStorage.Book?) -> some View {
        let fragments = book?.fragments ?? data.fragments
        if fragments > 0 {
            Section {
                Button(L("清理零散片段 · {0}", size(fragments)), role: .destructive) {
                    pending = Removal(title: book == nil ? L("清理所有书籍的零散片段？") : L("清理本书的零散片段？"),
                                      revision: data.revision, scope: book == nil ? "allFragments" : "fragments",
                                      book: book?.id ?? "", voice: "", bytes: fragments)
                }.accessibilityIdentifier("storage.audio.fragments")
            } footer: {
                Text(L("零散片段来自日常听书或未完成的缓存。清理时会保留完整离线章节用到的音频。"))
            }
        }
        Section {
            Button(book == nil ? L("清空全部听书缓存") : L("清空本书所有音色缓存"), role: .destructive) {
                pending = Removal(title: book == nil ? L("清空全部书籍的听书缓存？") : L("清空本书所有音色缓存？"),
                                  revision: data.revision, scope: book == nil ? "all" : "book", book: book?.id ?? "",
                                  voice: "", bytes: book?.bytes ?? data.bytes)
            }.accessibilityIdentifier("storage.audio.clear")
        } footer: { Text(L("这里只统计音频文件，不含听书索引和播放记录。")) }
    }

    private func size(_ bytes: Int64) -> String { ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file) }

    private func load(_ removal: Removal? = nil) async {
        guard !busy else { return }
        busy = true
        defer { busy = false }
        var args: [String: Any] = [:]
        if let configuration { args["expectedConfigurationId"] = configuration }
        if let removal {
            args["confirmed"] = true
            args["revision"] = removal.revision
            args["scope"] = removal.scope
            args["bookId"] = removal.book
            args["voiceId"] = removal.voice
        }
        let command = configuration == nil
            ? (removal == nil ? "settings.storage.audio" : "settings.storage.removeAudio")
            : (removal == nil ? "reader.audioStorage" : "reader.removeAudio")
        do {
            let result: AudioStorage = try await store.request(command, args, timeoutNanoseconds: 90_000_000_000)
            snapshot = result
            if !result.books.contains(where: { $0.id == selected }) { selected = nil }
            error = nil
        } catch { self.error = error.localizedDescription }
    }
}
