import SwiftUI
import UIKit

struct NativeReaderAdvancedTypography: View {
    @ObservedObject var store: NativeStore
    let isPdf: Bool
    let isManga: Bool
    let fontOptions: [ReaderFontOption]
    @Binding var paper: Int
    let close: () -> Void
    @State private var latinFontPicker = false

    private var original: Bool { store.preferences.readerTypographyMode == 1 }
    private var latinFontName: String {
        let key = store.preferences.readerLatinFontFamily
        if let option = fontOptions.first(where: { $0.kind == "latin" && $0.key == key }) { return option.name }
        return key.hasPrefix("system:") ? String(key.dropFirst("system:".count)) : L("跟随正文")
    }

    func preference<Value>(_ key: WritableKeyPath<MobilePreferences, Value>) -> Binding<Value> {
        Binding(get: { store.preferences[keyPath: key] }, set: { newValue in
            var value = store.preferences
            value[keyPath: key] = newValue
            store.setPreferences(value)
        })
    }

    // Selecting the same value as the preset still pins it. Only the explicit
    // follow choice clears that field; the bridge resolves its effective value.
    private func spacing(_ metric: WritableKeyPath<MobilePreferences, Double>,
                         manual: WritableKeyPath<MobilePreferences, Bool>) -> Binding<Double> {
        Binding(get: {
            store.preferences[keyPath: manual] ? store.preferences[keyPath: metric] : -1
        }, set: { choice in
            var value = store.preferences
            value[keyPath: manual] = choice >= 0
            if choice >= 0 { value[keyPath: metric] = choice }
            store.setPreferences(value)
        })
    }

    // Keep the legacy booleans meaningful; automatic mode is a separate choice.
    private func automatic(_ key: WritableKeyPath<MobilePreferences, Bool>,
                           _ follows: WritableKeyPath<MobilePreferences, Bool?>) -> Binding<Int> {
        Binding(get: {
            if store.preferences[keyPath: key] { return 1 }
            return store.preferences[keyPath: follows] == false ? 0 : -1
        }, set: { mode in
            var value = store.preferences
            value[keyPath: key] = mode == 1
            value[keyPath: follows] = mode == -1
            if key == \.readerVerticalWriting && mode == 1 { value.readerFlowMode = 1 }
            store.setPreferences(value)
        })
    }

    var body: some View {
        NavigationView {
            List {
                if isPdf { pdfOptions }
                else if isManga { mangaOptions }
                else { proseOptions }
                displayOptions
                if !isPdf {
                    Section {
                        Button {
                            var value = store.preferences
                            value.mangaMode = !isManga
                            store.setPreferences(value)
                            close()
                        } label: {
                            Label(isManga ? L("切换到正文模式") : L("切换到漫画模式"),
                                  systemImage: isManga ? "text.alignleft" : "photo")
                        }.accessibilityIdentifier("typography.mangaMode")
                    }
                }
            }
            .listStyle(.insetGrouped)
            .accessibilityIdentifier("advancedTypography.list")
            .navigationTitle(L("高级排版"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("完成"), action: close).accessibilityIdentifier("advancedTypography.done")
                }
            }
        }
        .navigationViewStyle(.stack)
        .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(Color(uiColor: .systemBlue))
        .sheet(isPresented: $latinFontPicker) {
            NativeReaderLatinFontPicker(store: store, close: { latinFontPicker = false })
        }
    }

    @ViewBuilder private var proseOptions: some View {
        Section {
            row(L("阅读方式")) {
                Picker(L("阅读方式"), selection: preference(\.readerFlowMode)) {
                    Text(L("翻页")).tag(1); Text(L("滚动")).tag(0)
                }.disabled(store.preferences.readerVerticalWriting).accessibilityIdentifier("typography.flowMode")
            }
        }
        Section(header: Text(L("段落与间距"))) {
            row(L("排版模式")) {
                Picker(L("排版模式"), selection: preference(\.readerTypographyMode)) {
                    Text(L("智能")).tag(0); Text(L("原书")).tag(1); Text(L("纯净")).tag(2)
                }.accessibilityIdentifier("typography.mode")
            }
            row(L("行距")) {
                Picker(L("行距"), selection: spacing(\.readerLineHeight, manual: \.readerLineHeightManual)) {
                    Text(L("跟随排版")).tag(-1.0)
                    Text(L("紧凑")).tag(1.5); Text(L("标准")).tag(1.75); Text(L("宽松")).tag(2.1)
                }.accessibilityIdentifier("typography.lineHeight")
            }
            row(L("段间距")) {
                Picker(L("段间距"), selection: spacing(\.readerParagraphSpacing, manual: \.readerParagraphSpacingManual)) {
                    Text(L("跟随排版")).tag(-1.0)
                    Text(L("紧凑")).tag(0.0); Text(L("标准")).tag(0.5); Text(L("宽松")).tag(1.0)
                }.disabled(original).accessibilityIdentifier("typography.paragraphSpacing")
            }
            row(L("页边距")) {
                Picker(L("页边距"), selection: spacing(\.readerBodyPadding, manual: \.readerBodyPaddingManual)) {
                    Text(L("跟随排版")).tag(-1.0)
                    Text(L("窄")).tag(16.0); Text(L("标准")).tag(24.0); Text(L("宽")).tag(36.0)
                }.accessibilityIdentifier("typography.bodyPadding")
            }
            row(L("首行缩进")) {
                Picker(L("首行缩进"), selection: automatic(\.readerParagraphIndent, \.readerAutomaticIndent)) {
                    Text(L("自动")).tag(-1); Text(L("关")).tag(0); Text(L("开")).tag(1)
                }.disabled(original).accessibilityIdentifier("typography.indent")
            }
            row(L("对齐方式")) {
                Picker(L("对齐方式"), selection: preference(\.readerAlignLeft)) {
                    Text(L("两端")).tag(false); Text(L("左对齐")).tag(true)
                }.disabled(original).accessibilityIdentifier("typography.alignment")
            }
        }
        Section(header: Text(L("混排与分页"))) {
            row(L("排版方向")) {
                Picker(L("排版方向"), selection: automatic(\.readerVerticalWriting, \.readerAutomaticDirection)) {
                    Text(L("自动")).tag(-1); Text(L("横排")).tag(0); Text(L("竖排")).tag(1)
                }.accessibilityIdentifier("typography.direction")
            }
            if UIDevice.current.userInterfaceIdiom == .pad {
                toggle(L("横屏双栏"), \.readerTwoPageInLandscape, "twoColumn")
                    .disabled(store.preferences.readerVerticalWriting || store.preferences.readerFlowMode == 0)
            }
            Button { latinFontPicker = true } label: {
                HStack {
                    Text(L("英文字体"))
                    Spacer()
                    Text(latinFontName).foregroundStyle(NativeTheme.secondary).lineLimit(1)
                    Image(systemName: "chevron.right").font(.caption).foregroundStyle(NativeTheme.secondary)
                }.frame(minHeight: 36).contentShape(Rectangle())
            }.buttonStyle(.plain).accessibilityIdentifier("typography.latinFontFamily")
            toggle(L("英文断词"), \.readerHyphenation, "hyphenation")
            toggle(L("中西间距"), \.readerCjkLatinSpacing, "cjkLatinSpacing")
            toggle(L("孤行保护"), \.readerAvoidWidowsAndOrphans, "widowsOrphans")
        }
    }

    private var pdfOptions: some View {
        Section(header: Text(L("显示设置"))) {
            toggle(L("自动裁边"), \.pdfAutoCrop, "pdfAutoCrop")
            row(L("缩放")) {
                Picker(L("缩放"), selection: preference(\.pdfZoom)) {
                    Text(L("1 倍")).tag(1.0); Text(L("1.5 倍")).tag(1.5)
                    Text(L("2 倍")).tag(2.0); Text(L("3 倍")).tag(3.0)
                }.accessibilityIdentifier("typography.pdfZoom")
            }
            Button { store.perform { try await store.command("reader.pdfRotate") } } label: {
                Label(L("顺时针旋转 90°"), systemImage: "rotate.right")
            }.accessibilityIdentifier("typography.pdfRotate")
        }
    }

    private var mangaOptions: some View {
        Section(header: Text(L("显示设置"))) {
            toggle(L("自动裁边"), \.mangaAutoCrop, "mangaAutoCrop")
            toggle(L("纯黑背景"), \.mangaBlackBackground, "mangaBlackBg")
            mangaDisplaySettings
        }
    }

    private var displayOptions: some View {
        Section(header: Text(L("阅读与外观"))) {
            if isPdf || isManga {
                row(L("纸张")) {
                    Picker(L("纸张"), selection: $paper) {
                        Text(L("跟随")).tag(-1); Text(L("白")).tag(0); Text(L("米")).tag(1)
                        Text(L("绿")).tag(2); Text(L("黑")).tag(5)
                    }.accessibilityIdentifier("typography.paper")
                }
                row(L("翻页动画")) {
                    NativePageAnimationPicker(selection: preference(\.readerPageAnimation))
                }
            }
            if !isManga {
                row(L("底部进度")) {
                    Picker(L("底部进度"), selection: preference(\.readerProgressDisplay)) {
                        Text(L("关")).tag(4); Text(L("页码")).tag(0); Text(L("章节")).tag(1); Text(L("剩余时间")).tag(3)
                    }.accessibilityIdentifier("typography.progressDisplay")
                }
            }
            if !isPdf && !isManga {
                row(L("页边贴")) {
                    Picker(L("页边贴"), selection: preference(\.readerPageTabMode)) {
                        Text(L("智能")).tag(0); Text(L("展开")).tag(1); Text(L("色条")).tag(2); Text(L("隐藏")).tag(3)
                    }.accessibilityIdentifier("typography.pageTabs")
                }
            }
            row(L("省电模式")) {
                Picker(L("省电模式"), selection: preference(\.readerPowerSavingMode)) {
                    Text(L("关")).tag(0); Text(L("跟随")).tag(1); Text(L("开")).tag(2)
                }.accessibilityIdentifier("typography.powerSaving")
            }
        }
    }

    func row<Content: View>(_ title: String, @ViewBuilder controls: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(title).font(NativeTheme.font(14, relativeTo: .subheadline))
            controls().pickerStyle(.segmented).labelsHidden()
        }.padding(.vertical, 4)
    }

    func toggle(_ title: String, _ key: WritableKeyPath<MobilePreferences, Bool>, _ identifier: String) -> some View {
        settingToggle(title, identifier: "typography.\(identifier)", isOn: preference(key))
    }
}
