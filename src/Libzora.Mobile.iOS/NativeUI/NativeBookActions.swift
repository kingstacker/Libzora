import SwiftUI

struct NativeBookFilePicker: View {
    enum Action {
        case export
        case read((_ bookId: String, _ fileId: String) -> Void)
    }

    let action: Action
    private var reading: Bool {
        if case .read = action { return true }
        return false
    }

    @ObservedObject var store: NativeStore
    @Environment(\.dismiss) private var dismiss
    let bookId: String
    @State private var snapshot: NativeBookFilesSnapshot?
    @State private var loading = true
    @State private var busy = false
    @State private var error: String?
    private struct ExportResult: Decodable { let shared: Bool }

    var body: some View {
        NavigationView {
            NativeForm {
                if loading { ProgressView() }
                if let snapshot {
                    if reading && !snapshot.files.contains(where: \.canReadLocally) {
                        Text(snapshot.readingFiles.isEmpty
                             ? L("所选书籍文件已不存在或不支持阅读。")
                             : L("书籍文件不在本机，请重新导入，或在“我的”里开启同步后重试。"))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                    ForEach(reading ? snapshot.readingFiles : snapshot.files) { file in
                        Button {
                            choose(file)
                        } label: {
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 5) {
                                    Text(file.name).font(NativeTheme.font(15)).lineLimit(2)
                                    Text("\(file.format) · \(file.size)").font(NativeTheme.font(12))
                                        .foregroundStyle(NativeTheme.secondary)
                                    if reading && file.id == snapshot.preferredFileId {
                                        Text(L("最近在读")).font(NativeTheme.font(12))
                                    }
                                    if !file.local { Text(L("未下载")).font(NativeTheme.font(12)).foregroundStyle(NativeTheme.muted) }
                                }
                                Spacer()
                                Image(systemName: reading ? (file.local ? "book" : "icloud") : "square.and.arrow.up")
                                    .accessibilityHidden(true)
                            }.padding(.vertical, 4).frame(minHeight: 44).contentShape(Rectangle())
                        }
                        .disabled(reading && !file.canReadLocally)
                        .accessibilityIdentifier(reading ? "book.readFile.\(file.id)" : "book.file.\(file.id)")
                    }
                }
                if busy && !reading { ProgressView(L("正在导出…")) }
                if let error {
                    Text(error).foregroundStyle(NativeTheme.secondary)
                    if snapshot == nil { Button(L("重试")) { Task { await load() } } }
                }
            }
            .disabled(busy || loading)
            .navigationTitle(reading ? L("选择阅读格式") : L("导出原书")).navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .cancellationAction) { Button(L("取消")) { dismiss() }.disabled(busy) } }
        }.navigationViewStyle(.stack).interactiveDismissDisabled(busy)
            .task { await load() }
    }
    private func load() async {
        loading = true; error = nil
        defer { loading = false }
        do { snapshot = try await store.request("book.files", ["bookId": bookId]) }
        catch { if !Task.isCancelled { self.error = error.localizedDescription } }
    }
    private func choose(_ file: NativeBookFileRecord) {
        guard !busy else { return }
        if case .read(let select) = action {
            guard file.canReadLocally else { return }
            busy = true
            select(bookId, file.id)
            dismiss()
            return
        }
        busy = true; error = nil
        Task {
            defer { busy = false }
            do {
                let result: ExportResult = try await store.request("book.export", ["bookId": bookId, "bookFileId": file.id])
                if result.shared { store.showToast(L("原书已导出。"), success: true); dismiss() }
            } catch { self.error = error.localizedDescription }
        }
    }
}

struct NativeBookReadingStatusPicker: View {
    @ObservedObject var store: NativeStore
    @Environment(\.dismiss) private var dismiss
    let bookId: String
    @State private var busy = false
    @State private var error: String?
    private let names = [L("待读"), L("在读"), L("读完")]
    private var status: Int { store.library.first(where: { $0.id == bookId }).map(NativeBookReadingStatus.value) ?? 0 }
    var body: some View {
        NavigationView {
            NativeForm {
                ForEach(0..<3) { value in
                    Button {
                        busy = true
                        Task {
                            defer { busy = false }
                            do {
                                try await store.command("book.readingStatus", ["bookId": bookId, "status": value])
                                try await store.refreshLibrary()
                                dismiss()
                            } catch { self.error = error.localizedDescription }
                        }
                    } label: {
                        HStack { Text(names[value]); Spacer(); if value == status { Image(systemName: "checkmark") } }
                            .font(NativeTheme.font()).contentShape(Rectangle())
                    }.accessibilityIdentifier("book.status.\(value)")
                }
                if let error { Text(error).foregroundStyle(NativeTheme.secondary) }
            }.disabled(busy).navigationTitle(L("阅读状态")).navigationBarTitleDisplayMode(.inline)
                .toolbar { ToolbarItem(placement: .cancellationAction) { Button(L("取消")) { dismiss() }.disabled(busy) } }
        }.navigationViewStyle(.stack).interactiveDismissDisabled(busy)
    }
}
