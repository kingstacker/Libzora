import SwiftUI

/// The renderer receives and captures the original pointer. The overlay is
/// passive, so the same touch can never start a SwiftUI drag and a page turn.
struct NativeSelectionHandles: View {
    let start: NativeSelectionHandle
    let end: NativeSelectionHandle
    let inkRGB: Int?
    let adjust: (Bool, Int) -> Void
    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver

    @Environment(\.colorSchemeContrast) private var contrast

    // Use the renderer’s selection fill, not the system tint or app scheme.
    // Paper and app themes may differ, even within one reading session.
    private var ink: Color {
        guard let rgb = inkRGB else { return NativeTheme.ink }
        return Color(.sRGB, red: Double(rgb >> 16 & 255) / 255,
                     green: Double(rgb >> 8 & 255) / 255, blue: Double(rgb & 255) / 255)
    }

    var body: some View {
        ZStack(alignment: .topLeading) {
            if start.offscreen != true { grip(start, leading: true) }
            if end.offscreen != true { grip(end, leading: false) }
        }
        .allowsHitTesting(voiceOver)
        .transaction { $0.animation = nil }
    }

    private func grip(_ handle: NativeSelectionHandle, leading: Bool) -> some View {
        let vertical = handle.dx != 0
        let extent = max(1, abs(vertical ? handle.dx : handle.dy) - 3)
        let halo: Color = ((inkRGB ?? 0) >> 8 & 255) > 127 ? .black : .white
        return ZStack {
            Capsule()
                .frame(width: vertical ? 2 * extent : 2.5, height: vertical ? 2.5 : 2 * extent)
                .offset(x: handle.dx.signumForGrip * 3, y: handle.dy.signumForGrip * 3)
            Circle().frame(width: 13, height: 13)
                .background(Circle().fill(halo).padding(contrast == .increased ? -1.5 : -0.75))
                .offset(x: handle.dx, y: handle.dy)
        }
        .foregroundStyle(ink)
        .frame(width: 44, height: 44)
        .contentShape(Rectangle())
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(leading ? L("选区起点") : L("选区终点"))
        .accessibilityIdentifier(leading ? "reader.selection.start" : "reader.selection.end")
        .accessibilityAdjustableAction { direction in
            switch direction {
            case .increment: adjust(leading, 1)
            case .decrement: adjust(leading, -1)
            @unknown default: break
            }
        }
        .position(x: handle.x, y: handle.y)
    }
}

private extension Double {
    var signumForGrip: CGFloat { self == 0 ? 0 : (self > 0 ? 1 : -1) }
}
