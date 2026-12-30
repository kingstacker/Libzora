import SwiftUI
import UIKit

struct NativePageAnimationPicker: View {
    @Binding var selection: Int

    var body: some View {
        Picker(L("翻页动画"), selection: $selection) {
            Text(L("无")).tag(0); Text(L("淡入")).tag(1); Text(L("平移")).tag(3); Text(L("仿真")).tag(4)
        }.pickerStyle(.segmented).accessibilityIdentifier("typography.animation")
    }
}

private struct NativeTypography: View {
    @ObservedObject var store: NativeStore
    let isPdf: Bool
    let isManga: Bool
    let sessionId: String
    let isAutoScrolling: Bool
    let onOpenFontPicker: () -> Void
    let onClose: () -> Void
    @State private var fontOptions: [ReaderFontOption] = []
    private var currentFontName: String {
        let key = store.preferences.readerFontFamily
        if let option = fontOptions.first(where: { $0.key == key }) { return option.name }
        if key.hasPrefix("system:") { return String(key.dropFirst("system:".count)) }
        if key.hasPrefix("catalog:") { return L("已下载字体") }
        return "京华老宋体"
    }
    private var currentFontPreview: Font {
        let key = store.preferences.readerFontFamily
        if let option = fontOptions.first(where: { $0.key == key }), option.installed, !option.previewName.isEmpty {
            return .custom(option.previewName, size: 14)
        }
        if key == "京华老宋体" { return .custom("KingHwaOldSong", size: 14) }
        return NativeTheme.font(14)
    }
    @State private var advanced = false
    func preference<Value>(_ key: WritableKeyPath<MobilePreferences, Value>) -> Binding<Value> {
        Binding(get: { store.preferences[keyPath: key] }, set: { newValue in
            var value = store.preferences; value[keyPath: key] = newValue
            store.setPreferences(value)
        })
    }
    private var paperSelection: Binding<Int> {
        Binding(get: { store.preferences.readerThemeFollowsAppearance ? -1 : store.preferences.readerTheme }, set: { selection in
            var value = store.preferences
            value.readerThemeFollowsAppearance = selection == -1
            if selection != -1 { value.readerTheme = selection }
            store.setPreferences(value)
        })
    }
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
    private var proseAutoScrollSpeed: Binding<Double> {
        Binding(
            get: { Double(store.preferences.readerAutoScrollSpeed ?? 40) },
            set: { newValue in
                var value = store.preferences
                value.readerAutoScrollSpeed = Int(newValue.rounded())
                store.setPreferences(value)
            }
        )
    }
    private var mangaAutoScrollSpeed: Binding<Double> {
        Binding(
            get: { Double(store.preferences.mangaAutoScrollSpeed) },
            set: { newValue in
                var value = store.preferences
                value.mangaAutoScrollSpeed = Int(newValue.rounded())
                store.setPreferences(value)
            }
        )
    }
    private func toggleAutoScroll() {
        let next = !isAutoScrolling
        store.perform {
            try await store.command("reader.autoScroll", ["sessionId": sessionId, "enabled": next])
            if next {
                try? await store.command("reader.hideChrome", ["sessionId": sessionId])
            }
        }
        if next { onClose() }
    }
    private func autoScrollRow(disabled: Bool = false) -> some View {
        row(L("自动滚动")) {
            Button(action: toggleAutoScroll) {
                HStack(spacing: 6) {
                    Image(systemName: isAutoScrolling ? "pause.fill" : "play.fill")
                        .font(.system(size: 12, weight: .semibold))
                    Text(isAutoScrolling ? L("停止滚动") : L("开始滚动"))
                        .font(NativeTheme.font(14))
                }
                .foregroundStyle(isAutoScrolling ? Color.white : NativeTheme.ink)
                .frame(maxWidth: .infinity, minHeight: 38)
                .background(
                    isAutoScrolling ? Color(uiColor: .systemBlue) : NativeTheme.sunk,
                    in: Capsule()
                )
                .contentShape(Capsule())
            }
            .buttonStyle(.plain)
            .disabled(disabled)
            .accessibilityIdentifier("typography.autoScroll")
        }
    }
    private func toggleRow(_ title: String, _ key: WritableKeyPath<MobilePreferences, Bool>,
                           identifier: String, disabled: Bool = false) -> some View {
        row(title) {
            HStack {
                Spacer(minLength: 0)
                Toggle(title, isOn: preference(key))
                    .labelsHidden()
                    .disabled(disabled)
                    .accessibilityIdentifier("typography.\(identifier)")
            }
        }
    }
    var body: some View {
        ScrollView {
            VStack(spacing: 2) {
                if isPdf {
                    row(L("阅读方式")) {
                        Picker(L("阅读方式"), selection: preference(\.pdfDisplayMode)) {
                            Text(L("单页")).tag(0); Text(L("滚动")).tag(1)
                            if UIDevice.current.userInterfaceIdiom == .pad { Text(L("双页")).tag(2) }
                        }.pickerStyle(.segmented).accessibilityIdentifier("typography.pdfDisplayMode")
                    }
                    fitRow(preference(\.pdfFitMode), identifier: "typography.pdfFitMode")
                    toggleRow(L("自动裁边"), \.pdfAutoCrop, identifier: "pdfAutoCrop")
                    row(L("页面方向")) {
                        Button {
                            store.perform { try await store.command("reader.pdfRotate") }
                        } label: {
                            HStack(spacing: 6) {
                                Image(systemName: "rotate.right")
                                    .font(.system(size: 13, weight: .medium))
                                Text(L("顺时针旋转 90°"))
                                    .font(NativeTheme.font(14))
                            }
                            .foregroundStyle(NativeTheme.ink)
                            .frame(maxWidth: .infinity, minHeight: 38)
                            .background(NativeTheme.sunk, in: Capsule())
                            .contentShape(Capsule())
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("typography.pdfRotate")
                    }
                } else if isManga {
                    row(L("阅读方向")) {
                        Picker(L("阅读方向"), selection: preference(\.mangaDirection)) {
                            Text(L("左开")).tag(1); Text(L("右开")).tag(0); Text(L("条漫")).tag(2)
                        }.pickerStyle(.segmented).accessibilityIdentifier("typography.mangaDirection")
                    }
                    // Webtoons are continuous and always fit the width.
                    if store.preferences.mangaDirection == 2 {
                        autoScrollRow(disabled: store.preferences.mangaZoom > 1.01 && !isAutoScrolling)
                        row(L("滚动速度")) {
                            ReaderAdjustmentSlider(title: L("滚动速度"), value: mangaAutoScrollSpeed,
                                                   range: 10...200, step: 1, unit: " pt/s",
                                                   identifier: "mangaAutoScrollSpeed")
                        }
                    } else {
                        fitRow(preference(\.mangaFitMode), identifier: "typography.mangaFitMode")
                    }
                    toggleRow(L("自动裁边"), \.mangaAutoCrop, identifier: "mangaAutoCrop")
                    toggleRow(L("纯黑背景"), \.mangaBlackBackground, identifier: "mangaBlackBg")
                } else {
                    row(L("字号")) {
                        HStack(spacing: 0) {
                            Button { changeFont(-0.1) } label: { Text("A−").frame(width: 44, height: 44) }
                                .disabled(store.preferences.readerFontScale <= 0.8).accessibilityLabel(L("减小字号"))
                            Text("\(store.preferences.readerFontScale * 100, specifier: "%.0f")%")
                                .monospacedDigit().frame(maxWidth: .infinity).accessibilityIdentifier("typography.fontScale")
                            Button { changeFont(0.1) } label: { Text("A+").frame(width: 44, height: 44) }
                                .disabled(store.preferences.readerFontScale >= 1.8).accessibilityLabel(L("增大字号"))
                        }.buttonStyle(.borderless).background(NativeTheme.sunk, in: Capsule())
                    }
                    row(L("纸张")) {
                        Picker(L("纸张"), selection: paperSelection) {
                            Text(L("跟随")).tag(-1); Text(L("白")).tag(0); Text(L("米")).tag(1)
                            Text(L("绿")).tag(2); Text(L("黑")).tag(5)
                        }.pickerStyle(.segmented).accessibilityIdentifier("typography.paper")
                    }
                    row(L("正文字体")) {
                        Button {
                            onOpenFontPicker()
                        } label: {
                            HStack(spacing: 6) {
                                Text(currentFontName)
                                    .font(currentFontPreview)
                                    .foregroundStyle(NativeTheme.ink)
                                    .lineLimit(1)
                                Spacer(minLength: 4)
                                Image(systemName: "chevron.up.chevron.down")
                                    .font(.system(size: 11, weight: .semibold))
                                    .foregroundStyle(NativeTheme.secondary)
                            }
                            .padding(.horizontal, 14)
                            .frame(maxWidth: .infinity, minHeight: 38)
                            .background(NativeTheme.sunk, in: Capsule())
                            .contentShape(Capsule())
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("typography.fontFamily")
                    }
                    row(L("排版")) {
                        Picker(L("排版"), selection: preference(\.readerSpacingPreset)) {
                            Text(L("紧凑")).tag(0); Text(L("舒适")).tag(1); Text(L("宽松")).tag(2)
                        }.pickerStyle(.segmented).accessibilityIdentifier("typography.spacing")
                    }
                    row(L("阅读方式")) {
                        Picker(L("阅读方式"), selection: preference(\.readerFlowMode)) {
                            Text(L("翻页")).tag(1); Text(L("滚动")).tag(0)
                        }.pickerStyle(.segmented)
                            .disabled(store.preferences.readerVerticalWriting)
                            .accessibilityIdentifier("typography.flowMode")
                    }
                    if !store.preferences.readerVerticalWriting {
                        autoScrollRow()
                        if store.preferences.readerFlowMode == 0 {
                            row(L("滚动速度")) {
                                ReaderAdjustmentSlider(title: L("滚动速度"), value: proseAutoScrollSpeed,
                                                       range: 10...200, step: 1, unit: " pt/s",
                                                       identifier: "readerAutoScrollSpeed")
                            }
                        }
                    }
                    row(L("翻页动画")) {
                        NativePageAnimationPicker(selection: preference(\.readerPageAnimation))
                    }
                    row(L("排版方向")) {
                        Picker(L("排版方向"), selection: automatic(\.readerVerticalWriting, \.readerAutomaticDirection)) {
                            Text(L("自动")).tag(-1); Text(L("横排")).tag(0); Text(L("竖排")).tag(1)
                        }.pickerStyle(.segmented).accessibilityIdentifier("typography.direction")
                    }
                    if UIDevice.current.userInterfaceIdiom == .pad {
                        toggleRow(L("横屏双栏"), \.readerTwoPageInLandscape, identifier: "twoColumn",
                                  disabled: store.preferences.readerVerticalWriting || store.preferences.readerFlowMode == 0)
                    }
                }
                Button { advanced = true } label: {
                    HStack {
                        Text(L("高级排版")).font(NativeTheme.font(14))
                        Spacer()
                        if !isPdf && !isManga && (store.preferences.readerLineHeightManual
                            || store.preferences.readerParagraphSpacingManual || store.preferences.readerBodyPaddingManual) {
                            Text(L("自定义")).font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
                        }
                        Image(systemName: "chevron.right").font(.system(size: 12, weight: .medium))
                            .foregroundStyle(NativeTheme.secondary)
                    }.frame(minHeight: 44).contentShape(Rectangle())
                }.buttonStyle(.plain).accessibilityIdentifier("typography.advanced")
            }.padding(.horizontal, 18).padding(.bottom, 12)
        }.accessibilityIdentifier("typography.scroll")
            .sheet(isPresented: $advanced) {
                NativeReaderAdvancedTypography(store: store, isPdf: isPdf, isManga: isManga,
                                               fontOptions: fontOptions, paper: paperSelection) { advanced = false }
            }
            .task(id: isManga) { await loadFonts() }
            .onChange(of: store.preferences.readerFontFamily) { _ in Task { await loadFonts() } }
    }
    private func fitRow(_ selection: Binding<Int>, identifier: String) -> some View {
        row(L("画面适配")) {
            Picker(L("画面适配"), selection: selection) {
                Text(L("整页")).tag(0); Text(L("适宽")).tag(1)
                if isManga { Text(L("适高")).tag(2) }
            }.pickerStyle(.segmented).accessibilityIdentifier(identifier)
        }
    }
    private func loadFonts() async {
        guard !isPdf, !isManga else { return }
        guard let list: ReaderFontList = try? await store.request("reader.fonts") else { return }
        fontOptions = list.fonts
    }
    func row<Content: View>(_ title: String, @ViewBuilder controls: () -> Content) -> some View {
        HStack(spacing: 10) {
            Text(title).font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
                .frame(width: NativeLocalization.isCjk ? 68 : 96, alignment: .leading)
                .lineLimit(2).minimumScaleFactor(0.82)
            controls().frame(maxWidth: .infinity)
        }.frame(minHeight: 44)
    }
    private func changeFont(_ delta: Double) {
        var value = store.preferences; value.readerFontScale = min(1.8, max(0.8, ((value.readerFontScale + delta) * 100).rounded() / 100))
        store.setPreferences(value)
    }
}

struct NativeTypographyPanel: View {
    @ObservedObject var store: NativeStore
    let isPdf: Bool
    let sessionId: String
    let isAutoScrolling: Bool
    private var isManga: Bool { !isPdf && store.preferences.mangaMode }
    var isPopover = false
    var popoverMaxHeight: CGFloat = 800
    let close: () -> Void
    @State private var showingFontPicker = false

    @ViewBuilder private var formatAction: some View {
        if !isPdf {
            Button {
                var value = store.preferences
                value.mangaMode.toggle()
                store.setPreferences(value)
            } label: {
                Image(systemName: isManga ? "text.alignleft" : "photo")
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
            .accessibilityLabel(isManga ? L("切换到正文模式") : L("切换到漫画模式"))
            .accessibilityIdentifier("typography.mangaMode")
        }
    }

    var body: some View {
        // Animate each subpage (header + body together) as a complete sliding
        // screen so navigating to/from 正文字体 moves the whole page cleanly.
        let panelBody = ZStack {
            if showingFontPicker {
                VStack(spacing: 0) {
                    ZStack {
                        Text(L("正文字体")).font(NativeTheme.font(17, relativeTo: .headline))
                        HStack {
                            Button {
                                withAnimation(.easeInOut(duration: 0.24)) { showingFontPicker = false }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: "chevron.left").font(.system(size: 13, weight: .semibold))
                                    Text(L("返回"))
                                }
                                .font(NativeTheme.font(14))
                                .frame(minHeight: 44)
                            }
                            .accessibilityIdentifier("fontPicker.done")
                            Spacer()
                            Button(L("完成"), action: close).font(NativeTheme.font(14)).frame(minWidth: 44, minHeight: 44)
                                .accessibilityIdentifier("fontPicker.close")
                        }
                    }.buttonStyle(.borderless).padding(.horizontal, 24).padding(.top, 8)
                    NativeReaderFontPicker(store: store) {
                        withAnimation(.easeInOut(duration: 0.24)) { showingFontPicker = false }
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(NativeTheme.page)
                .transition(.move(edge: .trailing))
                .zIndex(1)
            } else {
                VStack(spacing: 0) {
                    HStack {
                        Text(isPdf || isManga ? L("显示设置") : L("阅读设置")).font(NativeTheme.font(17, relativeTo: .headline))
                        Spacer()
                        formatAction
                        Button(L("完成"), action: close).font(NativeTheme.font(14)).frame(minWidth: 44, minHeight: 44)
                            .accessibilityIdentifier("typography.done")
                    }.buttonStyle(.borderless).padding(.horizontal, 24).padding(.top, 8)
                    NativeTypography(store: store, isPdf: isPdf, isManga: isManga,
                                     sessionId: sessionId, isAutoScrolling: isAutoScrolling,
                                     onOpenFontPicker: {
                                         withAnimation(.easeInOut(duration: 0.24)) { showingFontPicker = true }
                                     },
                                     onClose: close)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(NativeTheme.page)
                .transition(.move(edge: .leading))
                .zIndex(0)
            }
        }
        .clipped()
        .background(NativeTheme.page)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("typography.panel")
        .tint(Color(uiColor: .systemBlue))

        if isPopover {
            panelBody
                .frame(
                    width: 390,
                    height: NativeAdaptiveLayout.readerSettingsHeight(
                        maxHeight: popoverMaxHeight, isPdf: isPdf || isManga, isTablet: true)
                )
        } else {
            panelBody.modifier(NativeTypographyPresentation(isPdf: isPdf || isManga))
        }
    }
}

@available(iOS 16.0, *)
private struct NativeTypographyDetent: CustomPresentationDetent {
    static func height(in context: Context) -> CGFloat? {
        NativeAdaptiveLayout.readerSettingsHeight(maxHeight: context.maxDetentValue, isPdf: false,
            isTablet: UIDevice.current.userInterfaceIdiom == .pad)
    }
}

@available(iOS 16.0, *)
private struct NativePdfTypographyDetent: CustomPresentationDetent {
    static func height(in context: Context) -> CGFloat? {
        NativeAdaptiveLayout.readerSettingsHeight(maxHeight: context.maxDetentValue, isPdf: true,
            isTablet: UIDevice.current.userInterfaceIdiom == .pad)
    }
}

private struct NativeTypographyPresentation: ViewModifier {
    let isPdf: Bool
    @ViewBuilder func body(content: Content) -> some View {
        if #available(iOS 16.0, *) {
            content.presentationDetents([isPdf ? .custom(NativePdfTypographyDetent.self) : .custom(NativeTypographyDetent.self)])
                .presentationDragIndicator(.visible)
        } else {
            content.background(NativeLegacyTypographyPresentation())
        }
    }
}

/// SwiftUI gained detents in iOS 16. iOS 15 still uses UIKit's medium sheet so
/// opening reader settings leaves the text above it available for preview.
private struct NativeLegacyTypographyPresentation: UIViewControllerRepresentable {
    func makeUIViewController(context: Context) -> Controller { Controller() }
    func updateUIViewController(_ controller: Controller, context: Context) {}
    final class Controller: UIViewController {
        override func viewWillAppear(_ animated: Bool) {
            super.viewWillAppear(animated)
            var current: UIViewController? = self
            while let controller = current {
                if let sheet = controller.sheetPresentationController {
                    sheet.detents = [.medium()]
                    sheet.prefersGrabberVisible = true
                    sheet.prefersScrollingExpandsWhenScrolledToEdge = false
                    break
                }
                current = controller.parent
            }
        }
    }
}
