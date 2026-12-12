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

    var body: some View {
        ZStack(alignment: .topLeading) {
            if start.offscreen != true { grip(start, leading: true) }
            if end.offscreen != true { grip(end, leading: false) }
        }
        .allowsHitTesting(voiceOver)
        .transaction { $0.animation = nil }
    }

    private func grip(_ handle: NativeSelectionHandle, leading: Bool) -> some View {
        // Keep the original renderer hit target. Its center is six points
        // beyond the text band; offset the 18pt drop by three more so the
        // point touches the band in horizontal, vertical and rotated layouts.
        let darkPaper = ((inkRGB ?? 0) >> 8 & 255) > 127
        return SelectionDrop()
            .fill(.black)
            .background {
                if darkPaper || contrast == .increased {
                    SelectionDrop().stroke(.white, style: StrokeStyle(
                        lineWidth: contrast == .increased ? 3 : 1.5, lineJoin: .round))
                }
            }
            .frame(width: 13.5, height: 18)
            .rotationEffect(.radians(atan2(-handle.dx, handle.dy)))
            .offset(x: handle.dx + handle.dx.signumForGrip * 3,
                    y: handle.dy + handle.dy.signumForGrip * 3)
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

/// A single silhouette: two straight tangents meet a round lobe, with
/// just enough rounding at the point to avoid a jagged single pixel.
private struct SelectionDrop: Shape {
    func path(in rect: CGRect) -> Path {
        let radius = rect.width / 2
        let center = CGPoint(x: rect.midX, y: rect.maxY - radius)
        let tangent = asin(0.6 as Double) // radius / (height - radius) for a 3:4 drop
        let tip = CGPoint(x: rect.midX, y: rect.minY)
        let right = CGPoint(x: tip.x + 0.3, y: tip.y + 0.4)
        var path = Path()
        path.move(to: right)
        path.addArc(center: center, radius: radius, startAngle: .radians(-tangent),
                    endAngle: .radians(.pi + tangent), clockwise: false)
        path.addLine(to: CGPoint(x: tip.x - 0.3, y: tip.y + 0.4))
        path.addQuadCurve(to: right, control: tip)
        path.closeSubpath()
        return path
    }
}

private extension Double {
    var signumForGrip: CGFloat { self == 0 ? 0 : (self > 0 ? 1 : -1) }
}
