import SwiftUI
import UIKit

extension NativeTypography {
    @ViewBuilder var mangaDisplaySettings: some View {
        if store.preferences.mangaDirection == 2 {
            mangaSlider(L("图片间距"), \.mangaImageGap, 0...40, "mangaImageGap", unit: " pt")
            mangaSlider(L("滚动速度"), \.mangaAutoScrollSpeed, 10...200, "mangaAutoScrollSpeed", unit: " pt/s")
        } else {
            row(L("画面适配")) {
                Picker(L("画面适配"), selection: preference(\.mangaFitMode)) {
                    Text(L("整页")).tag(0)
                    Text(L("适宽")).tag(1)
                    Text(L("适高")).tag(2)
                }.pickerStyle(.segmented).accessibilityIdentifier("typography.mangaFitMode")
            }
            if UIDevice.current.userInterfaceIdiom == .pad {
                mangaSwitch(L("横屏双页"), \.mangaTwoPageInLandscape, "mangaTwoPageInLandscape")
                if store.preferences.mangaTwoPageInLandscape {
                    mangaSwitch(L("封面单独显示"), \.mangaCoverAlone, "mangaCoverAlone")
                    mangaSwitch(L("智能跨页"), \.mangaSmartSpread, "mangaSmartSpread")
                    mangaSwitch(L("错开一页"), \.mangaSpreadOffset, "mangaSpreadOffset")
                }
            }
        }
        row(L("缩放")) {
            MangaAdjustmentSlider(title: L("缩放"), value: preference(\.mangaZoom),
                                  range: 1...4, step: 0.05, unit: "×", identifier: "mangaZoom")
        }
        mangaSlider(L("对比度"), \.mangaContrast, 50...150, "mangaContrast", unit: "%")
        mangaSlider(L("锐化"), \.mangaSharpness, 0...100, "mangaSharpness", unit: "%")
    }

    private func mangaSwitch(_ title: String, _ key: WritableKeyPath<MobilePreferences, Bool>,
                             _ identifier: String) -> some View {
        row(title) {
            Picker(title, selection: preference(key)) {
                Text(L("关")).tag(false)
                Text(L("开")).tag(true)
            }.pickerStyle(.segmented).accessibilityIdentifier("typography.\(identifier)")
        }
    }

    private func mangaSlider(_ title: String, _ key: WritableKeyPath<MobilePreferences, Int>,
                             _ range: ClosedRange<Double>, _ identifier: String, unit: String) -> some View {
        let setting = preference(key)
        return row(title) {
            MangaAdjustmentSlider(title: title,
                                  value: Binding(get: { Double(setting.wrappedValue) },
                                                 set: { setting.wrappedValue = Int($0.rounded()) }),
                                  range: range, step: 1, unit: unit, identifier: identifier)
        }
    }
}

/// Drag locally; persist once on release rather than reconfiguring the host every frame.
private struct MangaAdjustmentSlider: View {
    let title: String
    @Binding var value: Double
    let range: ClosedRange<Double>
    let step: Double
    let unit: String
    let identifier: String
    @State private var draft: Double?

    var body: some View {
        let displayed = draft ?? value
        let label = displayed.formatted(.number.precision(.fractionLength(0...2))) + unit
        HStack(spacing: 8) {
            Slider(value: Binding(get: { draft ?? value }, set: { draft = $0 }),
                   in: range, step: step, onEditingChanged: { editing in
                if !editing, let pending = draft {
                    draft = nil
                    if value != pending { value = pending }
                }
            })
            .accessibilityLabel(Text(title)).accessibilityValue(Text(label))
            .accessibilityIdentifier("typography.\(identifier)")
            .accessibilityAdjustableAction { direction in
                let delta = direction == .increment ? step : -step
                value = min(range.upperBound, max(range.lowerBound, value + delta))
            }
            Text(label).font(NativeTheme.font(12)).monospacedDigit().lineLimit(1)
                .minimumScaleFactor(0.8).frame(width: 58, alignment: .trailing)
                .accessibilityHidden(true)
        }
    }
}

/// The toolbar owns this view only during scrubbing. SwiftUI cancels both tasks on
/// dismissal; NativeStore forwards task cancellation to the managed request token.
struct NativeMangaScrubPreview: View {
    let store: NativeStore
    let sessionId: String
    @Binding var progress: Double
    let height: CGFloat
    @State private var sampledProgress: Double?
    @State private var image: UIImage?

    private struct Reply: Decodable { let image: Data? }

    var body: some View {
        ZStack {
            if let image {
                Image(uiImage: image).resizable().scaledToFit()
                    .accessibilityLabel(L("漫画预览"))
                    .accessibilityIdentifier("reader.mangaThumbnail")
            }
        }
        .frame(width: height * 0.78, height: height)
        .padding(6)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 12)))
        .opacity(image == nil ? 0 : 1)
        .offset(y: -height - 22)
        .allowsHitTesting(false)
        .task(id: sessionId) {
            // Sample, rather than debounce, so an uninterrupted drag still shows pages.
            while !Task.isCancelled {
                if sampledProgress != progress { sampledProgress = progress }
                do { try await Task.sleep(nanoseconds: 90_000_000) } catch { return }
            }
        }
        .task(id: sampledProgress) {
            guard let sample = sampledProgress else { return }
            let result: Reply? = try? await store.request("reader.mangaThumbnail",
                ["sessionId": sessionId, "progress": sample])
            guard !Task.isCancelled, sample == sampledProgress else { return }
            image = result?.image.flatMap { UIImage(data: $0) }
        }
    }
}
