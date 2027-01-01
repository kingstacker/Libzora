import SwiftUI

struct NativePageTabEditor: View {
    @EnvironmentObject private var store: NativeStore
    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var typeSize
    @FocusState private var focused: Bool
    @State private var title: String
    @State private var chosenHex: String?
    @State private var busy = false
    @State private var confirmingRemoval = false
    @State private var failure: String?

    private let quote: String
    private let onSave: (String, String) async throws -> Void
    private let onDelete: (() async throws -> Void)?
    private let titleLimit: Int

    init(quote: String, title: String?, color: String?,
         onSave: @escaping (String, String) async throws -> Void,
         onDelete: (() async throws -> Void)?) {
        self.quote = quote.trimmingCharacters(in: .whitespacesAndNewlines)
        self.onSave = onSave
        self.onDelete = onDelete
        titleLimit = max(16, title?.count ?? 0)
        _title = State(initialValue: title ?? "")
        _chosenHex = State(initialValue: color?.trimmingCharacters(in: .whitespacesAndNewlines).uppercased())
    }

    private let palette: [NativeHighlightColorOption] = [
        .init(hex: "#F8CDBD", title: L("蜜桃红")),
        .init(hex: "#FBE6A8", title: L("奶油黄")),
        .init(hex: "#CCE8C6", title: L("薄荷绿")),
        .init(hex: "#C9DFF3", title: L("雾蓝色")),
        .init(hex: "#DFD0F1", title: L("丁香紫")),
        .init(hex: "#F6D5AA", title: L("杏橙色")),
        .init(hex: "#F4CEDC", title: L("樱花粉")),
        .init(hex: "#DDDCD5", title: L("暖灰色"))
    ]

    private var editing: Bool { onDelete != nil }
    private var trimmedTitle: String { title.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var quickAdd: Bool { !editing && trimmedTitle.isEmpty }
    private var canSave: Bool { !trimmedTitle.isEmpty && trimmedTitle.count <= titleLimit }
    private var selection: NativeHighlightColorOption {
        palette.first { $0.hex == chosenHex } ?? palette[0]
    }

    @ViewBuilder var body: some View {
        if #available(iOS 16, *) {
            sheet
                .presentationDetents(typeSize.isAccessibilitySize ? [.large] : [.height(editing ? 520 : 454), .large])
                .presentationDragIndicator(.visible)
        } else {
            sheet
        }
    }

    @ViewBuilder private var sheet: some View {
        // On inset sheets a custom background view can receive the form's safe
        // area rather than the presentation bounds. A ShapeStyle fills the entire
        // system sheet, including the curved corners and home indicator region.
        if #available(iOS 16.4, *) {
            editor.modifier(PageTabSheetBackground(ambient: store.ambient, colorful: store.isColorfulModeActive))
        } else {
            editor
        }
    }

    private var editor: some View {
        NavigationView {
            GeometryReader { geometry in
                ScrollView {
                    VStack(alignment: .leading, spacing: 18) {
                        entry
                        colors(columns: geometry.size.width >= 400 ? 8 : 4)
                        presets
                        if editing {
                            Button(role: .destructive) {
                                focused = false
                                confirmingRemoval = true
                            } label: {
                                Label(L("移除页边贴"), systemImage: "trash")
                                    .frame(maxWidth: .infinity, minHeight: 44)
                            }
                            .accessibilityIdentifier("reader.pageTab.delete")
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 14)
                    .disabled(busy)
                }
                .modifier(NativeScrollDismissesKeyboard())
            }
            .background {
                // Older navigation views can obscure a background placed behind them.
                if #unavailable(iOS 16.4) { NativeAmbientBackground() }
            }
            .navigationTitle(editing ? L("编辑页边贴") : L("添加页边贴"))
            .navigationBarTitleDisplayMode(.inline)
            .navigationBarHidden(false)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { dismiss() }
                        .disabled(busy)
                        .accessibilityIdentifier("reader.pageTab.cancel")
                }
                ToolbarItem(placement: .confirmationAction) {
                    if busy {
                        ProgressView()
                    } else {
                        Button(editing ? L("保存") : L("贴上"), action: save)
                            .disabled(!canSave)
                            .accessibilityIdentifier("reader.pageTab.save")
                    }
                }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .font(NativeTheme.font())
        .tint(NativeTheme.ink)
        .alert(L("移除页边贴？"), isPresented: $confirmingRemoval) {
            Button(L("移除页边贴"), role: .destructive) {
                if let onDelete { perform(onDelete) }
            }
            Button(L("取消"), role: .cancel) {}
        }
        .alert(L("操作失败"), isPresented: Binding(
            get: { failure != nil }, set: { if !$0 { failure = nil } }
        )) {
            Button(L("好"), role: .cancel) {}
        } message: {
            Text(failure ?? "")
        }
    }

    private var entry: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                RoundedRectangle(cornerRadius: 4, style: .continuous)
                    .fill(selection.color)
                    .frame(width: 15, height: 32)
                    .overlay(RoundedRectangle(cornerRadius: 4).stroke(.black.opacity(0.12), lineWidth: 0.5))
                    .accessibilityHidden(true)
                TextField(L("页边贴标题"), text: $title)
                    .font(NativeTheme.font(17, relativeTo: .headline))
                    .foregroundStyle(NativeTheme.ink)
                    .focused($focused)
                    .submitLabel(.done)
                    .onSubmit { if canSave { save() } else { focused = false } }
                    .frame(minHeight: 44)
                    .accessibilityIdentifier("reader.pageTab.title")
            }
            if trimmedTitle.count > titleLimit {
                Text(L("标题最多 {0} 个字符", titleLimit))
                    .font(NativeTheme.font(13, relativeTo: .footnote))
                    .foregroundStyle(.red)
            }
            if !quote.isEmpty {
                Divider()
                Text(quote)
                    .font(NativeTheme.font(14, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.secondary)
                    .lineLimit(3)
                    .fixedSize(horizontal: false, vertical: true)
                    .accessibilityIdentifier("reader.pageTab.quote")
                    .padding(.bottom, 6)
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 8)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 20, style: .continuous)))
    }

    private func colors(columns: Int) -> some View {
        LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 0), count: columns), spacing: 0) {
            ForEach(palette) { option in
                let selected = selection.hex == option.hex
                Button {
                    chosenHex = option.hex
                    focused = false
                } label: {
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .fill(option.color)
                        .frame(width: 32, height: 30)
                        .overlay(RoundedRectangle(cornerRadius: 7).stroke(.black.opacity(0.16), lineWidth: 0.75))
                        .overlay {
                            if selected {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 15, weight: .bold))
                                    .foregroundStyle(.black)
                            }
                        }
                        .frame(maxWidth: .infinity, minHeight: 44)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(option.title)
                .accessibilityAddTraits(selected ? .isSelected : [])
                .accessibilityIdentifier("reader.pageTab.color.\(option.hex)")
            }
        }
        .padding(8)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 20, style: .continuous), compact: true))
    }

    private var presets: some View {
        let labels = [L("重点"), L("伏笔"), L("人物"), L("重读")]
        let options = palette
        return VStack(alignment: .leading, spacing: 8) {
            Text(quickAdd ? L("快速贴上") : L("常用标签"))
                .font(NativeTheme.font(14, relativeTo: .subheadline))
                .foregroundStyle(NativeTheme.secondary)
                .accessibilityAddTraits(.isHeader)
            LazyVGrid(columns: [GridItem(.adaptive(minimum: typeSize.isAccessibilitySize ? 240 : 132), spacing: 10)], spacing: 8) {
                ForEach(labels.indices, id: \.self) { index in
                    // A deliberate color choice overrides the preset's paper, even for one-tap saves.
                    let paper = quickAdd && chosenHex == nil ? options[index] : selection
                    let label = labels[index]
                    Button {
                        let submitImmediately = quickAdd
                        title = label
                        chosenHex = paper.hex
                        focused = false
                        if submitImmediately { save() }
                    } label: {
                        Text(label)
                            .foregroundStyle(.black.opacity(0.86))
                            .multilineTextAlignment(.center)
                            .fixedSize(horizontal: false, vertical: true)
                            .padding(.horizontal, 8)
                            .padding(.vertical, 6)
                            .frame(maxWidth: .infinity, minHeight: 44)
                            .background(paper.color, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .accessibilityValue(paper.title)
                    .accessibilityHint(quickAdd ? L("快速贴上") : "")
                    .accessibilityIdentifier("reader.pageTab.preset.\(index)")
                }
            }
        }
    }

    private func save() {
        guard canSave else { return }
        let name = trimmedTitle
        let hex = selection.hex
        perform { try await onSave(name, hex) }
    }

    private func perform(_ operation: @escaping () async throws -> Void) {
        guard !busy else { return }
        busy = true
        focused = false
        Task { @MainActor in
            do {
                try await operation()
                dismiss()
            } catch {
                busy = false
                failure = error.localizedDescription
            }
        }
    }
}

@available(iOS 16.4, *)
private struct PageTabSheetBackground: ViewModifier {
    @ObservedObject var ambient: NativeAmbientState
    let colorful: Bool
    @Environment(\.colorScheme) private var scheme

    func body(content: Content) -> some View {
        content.presentationBackground(LinearGradient(colors: stops, startPoint: .topLeading, endPoint: .bottomTrailing))
    }

    private var stops: [Color] {
        let colors = ambient.colors
        guard colorful, let first = colors.first, let last = colors.last else {
            return [NativeTheme.page, NativeTheme.page]
        }
        let opacity = scheme == .dark ? 0.20 : 0.24
        return [first, colors[colors.count / 2], last].map { color in
            let amount = opacity * color.strength
            if #available(iOS 18, *) {
                return NativeTheme.page.mix(with: color.color, by: amount)
            }
            // Match the page color on pre-mix SDKs without adding a translucent layer.
            let base = (scheme == .dark ? 18.0 / 255 : 1) * (1 - amount)
            return Color(red: base + amount * color.red, green: base + amount * color.green,
                         blue: base + amount * color.blue)
        }
    }
}
