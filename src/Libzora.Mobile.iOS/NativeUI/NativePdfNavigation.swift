import SwiftUI
import UIKit

struct NativePdfNavigation<Outline: View>: View {
    @ObservedObject var store: NativeStore
    @ObservedObject var session: NativeReaderSession
    let close: () -> Void
    @ViewBuilder let outline: () -> Outline
    @State private var tab = 0
    @State private var input = ""
    @State private var useLabel = false
    @State private var calibrating = false
    @State private var printed = ""
    @State private var notes: [PdfNote]?
    @State private var revision = 0
    @State private var busy = false
    @State private var error: String?

    private struct PdfNote: Decodable, Identifiable {
        let id: String
        let page: Int
        let label: String
        let quote: String
        let note: String
        let color: String
    }

    private var page: Int { session.state.pdfPage ?? 1 }
    private var count: Int { session.state.pdfPageCount ?? 0 }
    private var sessionID: String { session.appearanceSessionId }
    private var target: String { input.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var valid: Bool { useLabel ? !target.isEmpty : (1...max(1, count)).contains(Int(target) ?? 0) }

    var body: some View {
        VStack(spacing: 0) {
            Picker(L("阅读导航"), selection: $tab) {
                Text(L("目录")).tag(0)
                Text(L("缩略图")).tag(1)
                Text(L("批注")).tag(2)
            }
            .pickerStyle(.segmented).padding(.horizontal, 18).padding(.vertical, 8)
            .accessibilityIdentifier("reader.pdf.tabs")
            navigationBar
            if let error {
                Text(error).font(.footnote).foregroundStyle(.secondary).padding(.horizontal, 20)
            }
            switch tab {
            case 1: thumbnails
            case 2: annotations
            default: outline().id(revision)
            }
        }
        .disabled(busy)
        .alert(L("校正页码"), isPresented: $calibrating) {
            TextField(L("当前页的书页号"), text: $printed).keyboardType(.numberPad)
            Button(L("应用")) {
                if let number = Int(printed) { calibrate(["page": number]) }
            }.disabled(!(1...1_000_000).contains(Int(printed) ?? 0))
            Button(L("恢复原页码")) { calibrate(["reset": true]) }
            Button(L("取消"), role: .cancel) { }
        } message: {
            Text(L("输入文件第 {0} 页对应的印刷页码。", page))
        }
    }

    private var navigationBar: some View {
        HStack(spacing: 8) {
            Button { useLabel.toggle(); input = "" } label: {
                Label(useLabel ? L("书页") : L("文件页"), systemImage: "arrow.left.arrow.right")
                    .font(.footnote).fixedSize()
            }
            TextField(L("输入页码跳转"), text: $input)
                .keyboardType(useLabel ? .default : .numberPad)
                .textInputAutocapitalization(.never).autocorrectionDisabled()
                .submitLabel(.go).onSubmit { jump() }
                .padding(.horizontal, 12).frame(height: 36)
                .background(NativeTheme.sunk, in: Capsule())
                .accessibilityIdentifier("reader.toc.pdfJumpInput")
            Button(L("跳转")) { jump() }.disabled(!valid).fixedSize()
                .accessibilityIdentifier("reader.toc.pdfJumpGo")
            Button { printed = ""; calibrating = true } label: {
                Image(systemName: "number").frame(width: 36, height: 44).contentShape(Rectangle())
            }.accessibilityLabel(L("校正页码")).accessibilityIdentifier("reader.pdf.calibrate")
        }
        .font(NativeTheme.font(14)).buttonStyle(.plain).padding(.horizontal, 18).padding(.bottom, 6)
    }

    private var thumbnails: some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 96, maximum: 156), spacing: 14)], spacing: 18) {
                    ForEach(0..<count, id: \.self) { index in
                        Button { navigate("reader.pdfJumpPage", ["page": index + 1]) } label: {
                            PdfThumbnail(store: store, sessionID: sessionID, page: index + 1, current: page == index + 1)
                        }
                        .buttonStyle(.plain).id(index + 1)
                        .accessibilityIdentifier("reader.pdf.page.\(index + 1)")
                    }
                }.padding(18)
            }
            .onAppear { proxy.scrollTo(page, anchor: .center) }
        }.id(revision)
    }

    private var annotations: some View {
        VStack(spacing: 0) {
            Button { navigate("reader.pdf.place", ["enabled": true]) } label: {
                Label(L("添加页面批注"), systemImage: "plus.circle").frame(maxWidth: .infinity, minHeight: 44)
            }.accessibilityIdentifier("reader.pdf.addNote")
            if let notes {
                if notes.isEmpty {
                    Text(L("本书暂无批注")).foregroundStyle(.secondary).frame(maxHeight: .infinity)
                } else {
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            ForEach(notes) { item in
                                Button { navigate("reader.pdf.noteJump", ["id": item.id]) } label: {
                                    HStack(alignment: .top, spacing: 12) {
                                        RoundedRectangle(cornerRadius: 2)
                                            .fill(NativeHighlightPalette.color(for: item.color) ?? .primary)
                                            .frame(width: 3)
                                        VStack(alignment: .leading, spacing: 6) {
                                            Text(item.label == String(item.page) ? L("第 {0} 页", item.page) : "\(item.label) · \(item.page)")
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
        .task(id: revision) {
            do {
                let values: [PdfNote] = try await store.request("reader.pdf.notes", ["sessionId": sessionID])
                if !Task.isCancelled { notes = values }
            } catch { if !Task.isCancelled { self.error = error.localizedDescription } }
        }
    }

    private func jump() {
        guard valid else { return }
        if useLabel { navigate("reader.pdf.label", ["label": target]) }
        else if let number = Int(target) { navigate("reader.pdfJumpPage", ["page": number]) }
    }

    private func calibrate(_ args: [String: Any]) {
        navigate("reader.pdf.calibrate", args, dismiss: false)
    }

    private func navigate(_ command: String, _ args: [String: Any], dismiss: Bool = true) {
        guard !busy else { return }
        busy = true
        error = nil
        let id = sessionID
        Task {
            defer { busy = false }
            do {
                try await store.command(command, args.merging(["sessionId": id]) { _, new in new })
                guard id == sessionID else { return }
                if dismiss { close() }
                else { revision += 1; notes = nil; useLabel = true; input = "" }
            } catch { self.error = error.localizedDescription }
        }
    }
}

private struct PdfThumbnail: View {
    struct Preview: Decodable { let image: String?; let label: String }
    let store: NativeStore
    let sessionID: String
    let page: Int
    let current: Bool
    @State private var image: UIImage?
    @State private var label = ""
    @State private var failed = false

    var body: some View {
        VStack(spacing: 6) {
            Rectangle().fill(NativeTheme.sunk).aspectRatio(0.74, contentMode: .fit)
                .overlay {
                    if let image { Image(uiImage: image).resizable().scaledToFit() }
                    else if failed { Image(systemName: "doc") }
                    else { ProgressView() }
                }
                .overlay { Rectangle().stroke(current ? Color.accentColor : NativeTheme.divider, lineWidth: current ? 2 : 0.5) }
            Text(label.isEmpty || label == String(page) ? "\(page)" : "\(label) · \(page)")
                .font(.caption.monospacedDigit()).lineLimit(1)
        }
        .task(id: page) {
            do {
                // Skip cells passed during a fling. No document bytes are stored on disk.
                try await Task.sleep(nanoseconds: 90_000_000)
                let result: Preview = try await store.request("reader.pdf.thumbnail", ["sessionId": sessionID, "page": page])
                try Task.checkCancellation()
                label = result.label
                if let text = result.image, let data = Data(base64Encoded: text) { image = UIImage(data: data) }
                failed = image == nil
            } catch { if !Task.isCancelled { failed = true } }
        }
        .onDisappear { image = nil }
    }
}
