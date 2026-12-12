import SwiftUI

/// A small hand-drawn bookplate shared by the picker and the widget. Use a
/// single canonical coordinate system so a small widget never crops the ears.
struct CompanionPortrait {
    let character: ReadingCompanion
    let reading: Bool
    var fullColor = true
    var milestone: ReadingCompanion.Milestone = .star
    var festive = false

    func draw(in context: GraphicsContext, frame: CGRect) {
        guard character != .tree, frame.width > 0, frame.height > 0 else { return }
        var ctx = context
        let scale = min(frame.width, frame.height) / 120
        ctx.translateBy(x: frame.midX, y: frame.midY)
        ctx.scaleBy(x: scale, y: scale)
        // Keep their feet on the same ground as they grow. Leave room for
        // garlands above the ears on holidays without changing the milestone.
        let growth = milestone.scale * (festive ? 0.81 : 1)
        ctx.translateBy(x: 0, y: 44 * (1 - growth))
        ctx.scaleBy(x: growth, y: growth)
        ctx.translateBy(x: -60, y: -60)
        let cat = character == .cat
        func paint(_ rgb: Int, _ tone: Double) -> Color {
            guard fullColor else { return .primary.opacity(tone) }
            return Color(red: Double(rgb >> 16) / 255, green: Double((rgb >> 8) & 255) / 255,
                         blue: Double(rgb & 255) / 255)
        }
        let ink = paint(0x392A29, 1)
        let border = paint(cat ? 0x494351 : 0x74442F, 0.95)
        let fur = paint(cat ? 0xACAABB : 0xFFD293, 0.22)
        let shade = paint(cat ? 0x787486 : 0xDD8D49, 0.45)
        let milk = paint(0xFFFAEC, 0.08)
        let pink = paint(0xF69A91, 0.35)
        let book = paint(cat ? 0x397F7C : 0xB5583C, 0.65)
        let paper = paint(0xFFF2CF, 0.12)
        let edge = paint(0xCB9B62, 0.6)

        func oval(_ x: CGFloat, _ y: CGFloat, _ rx: CGFloat, _ ry: CGFloat, _ color: Color,
                  outline: Bool = false) {
            let path = Path(ellipseIn: CGRect(x: x-rx, y: y-ry, width: 2*rx, height: 2*ry))
            ctx.fill(path, with: .color(color))
            if outline { ctx.stroke(path, with: .color(border), lineWidth: 1.35) }
        }
        func shape(_ color: Color, outline: Bool = false, _ path: (inout Path) -> Void) {
            let p = Path(path)
            ctx.fill(p, with: .color(color))
            if outline {
                ctx.stroke(p, with: .color(border), style: StrokeStyle(lineWidth: 1.35, lineJoin: .round))
            }
        }
        func arc(_ a: CGPoint, _ b: CGPoint, _ c: CGPoint, _ color: Color, _ width: CGFloat) {
            var p = Path()
            p.move(to: a)
            p.addQuadCurve(to: c, control: b)
            ctx.stroke(p, with: .color(color), style: StrokeStyle(lineWidth: width, lineCap: .round))
        }
        func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: x, y: y) }
        // Both halves are mirrored around the spine, except for the tail and
        // bookmark. Inactive days get sleepy eyes instead of an empty canvas.
        func sides(_ draw: () -> Void) {
            draw()
            let original = ctx.transform
            ctx.translateBy(x: 120, y: 0)
            ctx.scaleBy(x: -1, y: 1)
            draw()
            ctx.transform = original
        }

        oval(60, 102, 46, 4, paint(0x6C6558, 0.45).opacity(0.17))
        if cat {
            for (color, width) in [(border, 11.5), (fur, 8.8)] {
                arc(point(87, 91), point(111, 91), point(107, 71), color, width)
            }
            arc(point(107, 71), point(107, 75), point(107, 76), shade, 8.8)
        }
        oval(60, 81, 32, 21, fur, outline: true)
        oval(60, 82, 20, 17, milk)
        if cat {
            sides {
                shape(fur, outline: true) { p in
                    p.move(to: point(25, 50))
                    p.addQuadCurve(to: point(26, 20), control: point(20, 25))
                    p.addQuadCurve(to: point(49, 34), control: point(30, 15))
                }
                shape(pink) { p in
                    p.move(to: point(29, 42))
                    p.addQuadCurve(to: point(29, 25), control: point(26, 27))
                    p.addQuadCurve(to: point(42, 35), control: point(32, 24))
                }
            }
        }
        // Round cheeks, slightly flattened under the chin.
        shape(fur, outline: true) { p in
            p.move(to: point(60, 27))
            p.addCurve(to: point(22, 58), control1: point(36, 27), control2: point(24, 39))
            p.addCurve(to: point(60, 79), control1: point(20, 74), control2: point(37, 79))
            p.addCurve(to: point(98, 58), control1: point(83, 79), control2: point(100, 74))
            p.addCurve(to: point(60, 27), control1: point(96, 39), control2: point(84, 27))
            p.closeSubpath()
        }
        if cat {
            arc(point(60, 29), point(60, 31), point(60, 36), shade, 4.8)
            sides {
                arc(point(51, 30), point(52, 32), point(53, 34), shade, 4.4)
                arc(point(25, 53), point(27, 54), point(30, 55), shade, 3.4)
            }
        } else {
            sides {
                shape(shade, outline: true) { p in
                    p.move(to: point(35, 30))
                    p.addCurve(to: point(12, 56), control1: point(26, 23), control2: point(14, 46))
                    p.addCurve(to: point(26, 64), control1: point(9, 68), control2: point(20, 70))
                    p.addCurve(to: point(35, 30), control1: point(32, 56), control2: point(41, 35))
                }
                arc(point(20, 51), point(23, 44), point(26, 42), fur.opacity(0.70), 2.2)
            }
        }
        shape(milk) { p in
            p.move(to: point(60, 48))
            p.addCurve(to: point(34, 70), control1: point(50, 48), control2: point(54, 63))
            p.addQuadCurve(to: point(86, 70), control: point(60, 84))
            p.addCurve(to: point(60, 48), control1: point(66, 63), control2: point(70, 48))
        }
        sides {
            oval(36, 62, 5.7, 3, pink.opacity(0.83))
            if reading {
                oval(43, 55, 4.45, 5.3, ink)
                oval(42, 53, 1.45, 1.45, .white)
            } else {
                arc(point(38, 55), point(43, 60), point(48, 55), ink, 2.35)
            }
            if cat {
                arc(point(32, 63), point(27, 62), point(20, 62), border, 1.2)
                arc(point(32, 66), point(26, 66), point(21, 69), border, 1.2)
            } else {
                arc(point(40, 45), point(43, 43), point(46, 44), milk, 2.6)
            }
        }
        if !cat && reading {
            oval(60, 68, 3.7, 4.9, pink, outline: true)
        }
        sides {
            arc(point(60, 63), point(56, 68), point(53, 64), ink, 1.6)
        }
        oval(60, 60, cat ? 3.1 : 4.7, cat ? 2.1 : 3.4, cat ? pink : ink, outline: cat)
        if !cat { oval(58.8, 58.9, 1.3, 0.7, .white.opacity(0.75)) }

        let gold = paint(0xF5B83E, 0.68)
        switch milestone {
        case .nest:
            // A new arrival peeks over a folded blanket.
            oval(60, 88, 39, 17, book, outline: true)
            arc(point(26, 81), point(51, 104), point(94, 81), paper, 5)
            sides { oval(39, 77, 7.7, 5.8, milk, outline: true) }
            return
        case .peek:
            break
        case .sprout:
            arc(point(60, 29), point(60, 24), point(58, 21), border, 1.5)
            oval(54, 21, 5, 3, paint(0x86AD59, 0.58), outline: true)
            oval(65, 18, 5, 3.5, paint(0x93BE68, 0.52), outline: true)
        case .bow:
            oval(31, 31, 6, 5.5, book, outline: true)
            oval(44, 31, 6, 5.5, book, outline: true)
            oval(37.5, 31, 3.8, 3.8, gold, outline: true)
        case .star:
            shape(gold, outline: true) { p in
                for tip in 0..<10 {
                    let angle = CGFloat(tip) * .pi / 5 - .pi / 2
                    let r: CGFloat = tip.isMultiple(of: 2) ? 7.5 : 3.9
                    let v = point(35 + r * cos(angle), 34 + r * sin(angle))
                    if tip == 0 { p.move(to: v) } else { p.addLine(to: v) }
                }
                p.closeSubpath()
            }
        case .spectacles, .graduate:
            sides {
                oval(43, 55, 9, 9, Color.white.opacity(0.09), outline: true)
                arc(point(34, 54), point(31, 52), point(29, 52), border, 1.5)
            }
            arc(point(52, 55), point(60, 51), point(68, 55), border, 1.5)
            if milestone == .graduate {
                let cap = paint(0x36465E, 0.87)
                oval(60, 25, 17, 6, cap, outline: true)
                shape(cap, outline: true) { p in
                    p.move(to: point(33, 18))
                    p.addLine(to: point(60, 9))
                    p.addLine(to: point(87, 18))
                    p.addLine(to: point(60, 26))
                    p.closeSubpath()
                }
                arc(point(60, 17), point(71, 15), point(77, 22), gold, 1.5)
                arc(point(77, 22), point(79, 27), point(78, 32), gold, 1.5)
                oval(78, 33, 2.1, 3.5, gold, outline: true)
            }
        }

        // Curved book leaves and two little paws holding the top corners.
        sides {
            shape(book, outline: true) { p in
                p.move(to: point(60, 84))
                p.addQuadCurve(to: point(25, 78), control: point(47, 78))
                p.addLine(to: point(30, 98))
                p.addQuadCurve(to: point(60, 104), control: point(47, 97))
                p.closeSubpath()
            }
            shape(paper, outline: true) { p in
                p.move(to: point(60, 83))
                p.addQuadCurve(to: point(29, 76), control: point(49, 75))
                p.addLine(to: point(33, 94))
                p.addQuadCurve(to: point(60, 100), control: point(47, 93))
                p.closeSubpath()
            }
            for y in [CGFloat(82), 86, 90] {
                arc(point(43, y), point(50, y), point(56, y+3), edge.opacity(0.68), 1.0)
            }
            oval(35, 78, 7.7, 5.8, milk, outline: true)
            arc(point(32, 80), point(32, 81), point(32, 82), border.opacity(0.7), 1)
            arc(point(36, 81), point(36, 82), point(36, 83), border.opacity(0.7), 1)
        }
        shape(paint(0xD97450, 0.87)) { p in
            p.move(to: point(70, 95))
            p.addLine(to: point(71, 105))
            p.addLine(to: point(74, 102))
            p.addLine(to: point(77, 104))
            p.addLine(to: point(76, 94))
            p.closeSubpath()
        }
    }
}
