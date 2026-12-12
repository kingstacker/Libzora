import SwiftUI

/// The renderer receives and captures the original pointer. The overlay is
/// passive, so the same touch can never start a SwiftUI drag and a page turn.
struct NativeSelectionHandles: View {
    let start: NativeSelectionHandle
    let end: NativeSelectionHandle
    let adjust: (Bool, Int) -> Void
    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver

    var body: some View {
        ZStack(alignment: .topLeading) {
            grip(start, leading: true)
            grip(end, leading: false)
        }
        .allowsHitTesting(voiceOver)
        .transaction { $0.animation = nil }
    }

    private func grip(_ handle: NativeSelectionHandle, leading: Bool) -> some View {
        let vertical = handle.dx != 0
        let extent = max(1, abs(vertical ? handle.dx : handle.dy) - 3)
        return ZStack {
            Capsule()
                .frame(width: vertical ? 2 * extent : 2.5, height: vertical ? 2.5 : 2 * extent)
                .offset(x: handle.dx.signumForGrip * 3, y: handle.dy.signumForGrip * 3)
            Circle().frame(width: 13, height: 13)
                .offset(x: handle.dx, y: handle.dy)
        }
        .foregroundStyle(Color(uiColor: .systemBlue))
        .shadow(color: .white.opacity(0.45), radius: 0.75)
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
