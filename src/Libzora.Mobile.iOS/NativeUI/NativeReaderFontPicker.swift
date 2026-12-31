import CoreText
import SwiftUI

struct NativeReaderFontPicker: View {
    @ObservedObject var store: NativeStore
    private static let actionWidth: CGFloat = 44
    @State private var options: [ReaderFontOption] = []
    @State private var loading = true
    @State private var loadError: String?
    @State private var catalogDownloads = false
    @State private var transfer: ReaderFontTransfer?
    @State private var removal: ReaderFontOption?
    @State private var removingKey: String?
    @State private var failure: (key: String, message: String)?

    var body: some View {
        List {
            if loading {
                HStack(spacing: 10) {
                    ProgressView()
                    Text(L("正在读取字体…")).font(NativeTheme.font(13)).foregroundStyle(NativeTheme.muted)
                }
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else {
                section(L("内置字体"), kind: "builtin")
                section(L("系统字体"), kind: "system")
                section(catalogDownloads ? L("可下载字体") : L("已下载字体"), kind: "download")
            }
            if let loadError {
                Text(loadError).font(NativeTheme.font(12)).foregroundStyle(NativeTheme.warning)
                Button(L("重试")) { Task { await load() } }
            }
        }
        .listStyle(.plain)
        .accessibilityIdentifier("fontPicker.list")
        .task(id: store.uiLanguage) { await load() }
        .task(id: transfer?.channel) {
            if let transfer, let option = options.first(where: { $0.key == transfer.key }) {
                await download(option, channel: transfer.channel)
            }
        }
        .onReceive(store.fontDownloadProgress) { event in
            transfer?.receive(channel: event.channel, progress: event.progress)
        }
        .alert(item: $removal) { option in
            Alert(title: Text(L("删除字体“{0}”？", option.name)),
                  message: Text(option.key == store.preferences.readerFontFamily
                      ? L("删除后将改用内置字体。")
                      : L("只会删除本机上的字体文件。")),
                  primaryButton: .destructive(Text(L("删除"))) { remove(option) },
                  secondaryButton: .cancel(Text(L("取消"))))
        }
    }

    @ViewBuilder private func section(_ title: String, kind: String) -> some View {
        let items = options.filter { $0.kind == kind }
        if !items.isEmpty {
            Section {
                Text(title)
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.muted)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .listRowInsets(EdgeInsets(top: 14, leading: 20, bottom: 4, trailing: 20))
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                ForEach(items) { option in row(option) }
                if kind == "download" {
                    Text(L("可下载字体均以 SIL OFL 1.1 授权，可免费商用。字体只保存在本机，许可文本随应用附带。"))
                        .font(NativeTheme.font(11, relativeTo: .caption2))
                        .foregroundStyle(NativeTheme.muted)
                        .listRowBackground(Color.clear)
                }
            }
        }
    }

    private func row(_ option: ReaderFontOption) -> some View {
        let selected = option.installed && option.key == store.preferences.readerFontFamily
        let active = transfer?.key == option.key
        let canDownload = catalogDownloads && transfer == nil
        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 10) {
                Button { choose(option) } label: {
                    HStack(spacing: 10) {
                        label(option)
                        Spacer(minLength: 0)
                        if selected {
                            Image(systemName: "checkmark").font(.system(size: 14, weight: .semibold)).foregroundStyle(.tint)
                        } else if !option.installed && !active {
                            Group {
                                if failure?.key == option.key {
                                    Text(L("重试")).font(NativeTheme.font(13)).minimumScaleFactor(0.8)
                                } else {
                                    Image(systemName: "arrow.down.circle").font(.system(size: 20))
                                        .accessibilityLabel(L("下载字体"))
                                }
                            }
                            .foregroundStyle(.tint)
                            .frame(width: Self.actionWidth, height: 44)
                        }
                    }
                    .frame(minHeight: 48).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(removingKey != nil || (!option.installed && !canDownload))
                .accessibilityIdentifier("fontPicker.option.\(option.key)")
                .accessibilityAddTraits(selected ? .isSelected : [])
                if let transfer, active {
                    Button(L("取消")) {
                        // Changing the task ID cancels NativeStore.request and its managed token.
                        self.transfer = nil
                    }
                    .buttonStyle(.borderless).font(NativeTheme.font(13)).frame(minHeight: 44)
                    .accessibilityIdentifier("fontPicker.cancel.\(transfer.key)")
                } else if option.installed && option.kind == "download" {
                    if removingKey == option.key { ProgressView().frame(width: Self.actionWidth, height: 44) }
                    else {
                        Button(role: .destructive) { removal = option } label: {
                            Image(systemName: "trash").frame(width: Self.actionWidth, height: 44)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(.borderless)
                        .accessibilityLabel(L("删除字体“{0}”？", option.name))
                        .accessibilityIdentifier("fontPicker.remove.\(option.key)")
                        .disabled(transfer != nil || removingKey != nil)
                    }
                }
            }
            if let transfer, active {
                HStack {
                    ProgressView(value: transfer.progress)
                    Text(transfer.progress, format: .percent.precision(.fractionLength(0)))
                        .font(.caption.monospacedDigit())
                }
                .accessibilityIdentifier("fontPicker.progress.\(option.key)")
            }
            if let failure, failure.key == option.key {
                Text(failure.message).font(NativeTheme.font(12)).foregroundStyle(NativeTheme.warning)
            }
        }
    }

    private func label(_ option: ReaderFontOption) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(option.name)
                .font(option.installed && !option.previewName.isEmpty
                      ? .custom(option.previewName, size: 17) : NativeTheme.font(17))
                .lineLimit(1)
            Text(option.detail).font(NativeTheme.font(11, relativeTo: .caption2))
                .foregroundStyle(NativeTheme.muted).lineLimit(2)
        }
    }

    private func load() async {
        do {
            let list: ReaderFontList = try await store.request("reader.fonts")
            guard !Task.isCancelled else { return }
            options = list.fonts
            for option in options where option.installed && option.kind == "download" {
                guard let path = option.path else { continue }
                CTFontManagerRegisterFontsForURL(URL(fileURLWithPath: path) as CFURL, .process, nil)
            }
            catalogDownloads = list.catalogDownloads
            loadError = nil
        } catch {
            guard !Task.isCancelled else { return }
            loadError = error.localizedDescription
        }
        loading = false
    }

    private func choose(_ option: ReaderFontOption) {
        if option.installed {
            transfer = nil
            apply(option.key)
        } else if option.catalogID != nil, transfer == nil, catalogDownloads {
            failure = nil
            transfer = ReaderFontTransfer(key: option.key)
        }
    }

    private func download(_ option: ReaderFontOption, channel: String) async {
        guard let id = option.catalogID else { return }
        do {
            let install: ReaderFontInstall = try await store.request("reader.fontDownload", ["id": id, "channel": channel])
            guard !Task.isCancelled, transfer?.channel == channel else { return }
            CTFontManagerRegisterFontsForURL(URL(fileURLWithPath: install.path) as CFURL, .process, nil)
            apply(install.key)
            store.showToast(L("已下载并应用 {0}", option.name), success: true)
            // Keep the list mounted and refresh the installed flag, detail and delete action in place.
            await load()
        } catch {
            guard !Task.isCancelled, transfer?.channel == channel else { return }
            failure = (option.key, error.localizedDescription)
        }
        transfer = nil
    }

    private func remove(_ option: ReaderFontOption) {
        guard let id = option.catalogID, let path = option.path else { return }
        removingKey = option.key
        failure = nil
        Task {
            defer { removingKey = nil }
            do {
                try await store.command("reader.fontRemove", ["id": id])
                CTFontManagerUnregisterFontsForURL(URL(fileURLWithPath: path) as CFURL, .process, nil)
                if store.preferences.readerFontFamily == option.key,
                   let builtin = options.first(where: { $0.kind == "builtin" }) {
                    apply(builtin.key)
                }
                await load()
            } catch {
                failure = (option.key, error.localizedDescription)
            }
        }
    }

    private func apply(_ key: String) {
        var value = store.preferences
        value.readerFontFamily = key
        store.setPreferences(value)
    }
}

private extension ReaderFontOption {
    var catalogID: String? {
        guard kind == "download", key.hasPrefix("catalog:") else { return nil }
        return String(key.dropFirst("catalog:".count))
    }
}
