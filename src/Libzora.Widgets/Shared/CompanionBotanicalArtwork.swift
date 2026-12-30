import SwiftUI

/// Native vector bookplates for the four plants. The seven stages change the
/// plants' structure (not just scale); the branch and root collar only ever
/// meet the top of the soil. A caller can add seasonal details in the gutters.
enum CompanionBotanicalArtwork {
    static func draw(kind: String, level: Int, in ctx: GraphicsContext, frame: CGRect,
                     fullColor: Bool, scheme: ColorScheme) {
        guard frame.width > 12, frame.height > 12,
              frame.minX.isFinite, frame.minY.isFinite,
              frame.width.isFinite, frame.height.isFinite,
              let plant = Plant(rawValue: kind) else { return }
        let level = min(6, max(0, level))
        let size = min(frame.width, frame.height)
        let scale = size / 200
        var context = ctx
        // For wide or tall frames, keep the ground at 91% of the actual frame
        // height, rather than centering the illustration vertically.
        context.translateBy(x: frame.midX - size / 2, y: frame.minY + frame.height * 0.91 - size * 0.915)
        context.scaleBy(x: scale, y: scale)
        let art = Drawing(context: context, fullColor: fullColor, dark: scheme == .dark)
        art.ground(level: level)
        switch plant {
        case .plum: art.plum(level)
        case .orchid: art.orchid(level)
        case .bamboo: art.bamboo(level)
        case .chrysanthemum: art.chrysanthemum(level)
        }
    }

    private enum Plant: String {
        case plum, orchid, bamboo, chrysanthemum
    }
}

private struct Drawing {
    let context: GraphicsContext
    let fullColor: Bool
    let dark: Bool

    private var wood: Color { pigment(0x50392C, ink: 0.92) }
    private var green: Color { pigment(0x546737, ink: 0.79) }
    private var sage: Color { pigment(0x748D50, ink: 0.63) }
    private var lime: Color { pigment(0x9CA75D, ink: 0.51) }
    private var paper: Color { dark ? Color(white: 0.16) : Color(white: 0.96) }

    private func pigment(_ hex: UInt32, ink: Double) -> Color {
        if !fullColor { return .primary.opacity(ink) }
        let lift = dark ? 0.26 : 0.0
        func channel(_ shift: UInt32) -> Double {
            let value = Double((hex >> shift) & 255) / 255
            return value + (1 - value) * lift
        }
        return Color(red: channel(16), green: channel(8), blue: channel(0))
    }

    func ground(level: Int) {
        let r: CGFloat = 23 + CGFloat(level) * 4.5
        let upper: CGFloat = 182
        let soil = filled(point(100 - r, upper + 1), [
            .quad(point(100, upper - 2), point(100 + r, upper + 1)),
            .quad(point(100 + r * 0.75, upper + 9), point(100, upper + 9)),
            .quad(point(100 - r * 0.7, upper + 9), point(100 - r, upper + 1))
        ])
        let core = pigment(0x9A8465, ink: 0.54).opacity(dark ? 0.42 : 0.29)
        context.fill(soil, with: .radialGradient(Gradient(colors: [core, core.opacity(0.43), .clear]),
                                                center: point(100, 183), startRadius: 1, endRadius: r))
        stroke(point(100 - r * 0.82, upper + 1), [
            .quad(point(100, upper - 1.5), point(100 + r * 0.82, upper + 1))
        ], pigment(0x9A8465, ink: 0.56).opacity(0.28), width: 0.62)
    }

    // Plum: serrated leaves become wood and buds, then clusters of five
    // distinctly rounded coral petals (one accent hue for the whole tree).
    func plum(_ level: Int) {
        if level < 2 {
            let height: CGFloat = level == 0 ? 31 : 58
            let crown = 182 - height
            stroke(point(99, 183), [.quad(point(104, 182 - height * 0.5), point(98, crown))],
                   wood, width: level == 0 ? 1.6 : 2.3)
            simpleLeaf(point(98, crown + 5), angle: -153, length: height * 0.63, breadth: height * 0.13,
                       tone: sage, toothed: true)
            simpleLeaf(point(98, crown + 1), angle: -37, length: height * 0.68, breadth: height * 0.15,
                       tone: lime, toothed: true)
            if level == 1 {
                simpleLeaf(point(100, crown + 16), angle: -24, length: 15, breadth: 3, tone: green, toothed: true)
            }
            return
        }
        if level <= 3 {
            let m = level == 2 ? 0.68 : 0.83
            drawAboutBase(scale: m) { art in
                art.plumTwig(mature: false, level: level)
            }
        } else {
            let m = [0.83, 0.93, 1.0][level - 4]
            drawAboutBase(scale: m) { art in
                art.plumTwig(mature: true, level: level)
            }
        }
    }

    private func plumTwig(mature: Bool, level: Int) {
        let tip = mature ? point(150, 30) : point(129, 38)
        draw(point(95, 183), [
            .cubic(point(112, 140), point(108, 78), tip),
            .cubic(point(tip.x - 29, tip.y + 41), point(119, 125), point(102, 183))
        ], wood)
        stroke(point(111, 116), [.quad(point(106, 105), point(89, 101))], wood, width: 2.6)
        stroke(point(118, 90), [.quad(point(132, 81), point(142, 72))], wood, width: 2.2)
        stroke(point(125, 62), [.quad(point(116, 56), point(116, 49))], wood, width: 1.8)
        plumBud(point(89, 100), angle: -118, size: mature ? 6.2 : 8.0)
        plumBud(point(142, 71), angle: -41, size: mature ? 6.0 : 8.0)
        plumBud(tip, angle: -54, size: 7.5)
        if level < 6 { plumBud(point(116, 48), angle: -87, size: 7) }
        if mature {
            stroke(point(106, 151), [.quad(point(82, 146), point(72, 126))], wood, width: 4)
            stroke(point(110, 147), [.quad(point(143, 139), point(161, 124))], wood, width: 2.4)
            plumBud(point(161, 123), angle: -35, size: 8)
            if level >= 5 {
                // Continue the lower bough up and out, leaving space between the two sprays.
                stroke(point(72, 126), [.quad(point(50, 98), point(53, 55))], wood, width: 2.7)
                stroke(point(58, 99), [.quad(point(45, 96), point(30, 78))], wood, width: 1.9)
                stroke(point(54, 78), [.quad(point(76, 59), point(74, 43))], wood, width: 1.7)
                plumBud(point(53, 55), angle: -78, size: 6)
                plumBud(point(30, 78), angle: -128, size: 6)
                plumBud(point(74, 43), angle: -95, size: 6)
                plumBlossom(point(56, 85), radius: 14, angle: 12)
                plumBlossom(point(135, 138), radius: 10, angle: -9)
            }
            if level == 6 {
                stroke(point(134, 51), [.quad(point(151, 58), point(169, 47))], wood, width: 1.8)
                plumBud(point(169, 47), angle: -32, size: 5.5)
                plumBlossom(point(116, 51), radius: 12, angle: 6)
                plumBlossom(point(71, 57), radius: 9, angle: -16)
                plumBlossom(point(38, 86), radius: 7, angle: -8)
                plumBlossom(point(105, 108), radius: 8.5, angle: 4)
            }
            plumBlossom(point(79, 131), radius: level == 4 ? 11 : 16, angle: -11)
            plumBlossom(point(132, 87), radius: level == 4 ? 15 : 22, angle: -25)
        } else if level == 3 {
            stroke(point(106, 146), [.quad(point(122, 145), point(125, 133))], wood, width: 2.7)
            plumBud(point(125, 132), angle: -53, size: 7)
        }
    }

    private func plumBud(_ base: CGPoint, angle: CGFloat, size: CGFloat) {
        let coral = pigment(0xCD706A, ink: 0.73)
        let head = polar(base, angle, size * 0.64)
        petal(base, angle: angle, length: size * 1.48, breadth: size * 0.63, tone: coral)
        petal(base, angle: angle - 38, length: size * 0.83, breadth: size * 0.31,
              tone: pigment(0x925349, ink: 0.81))
        petal(head, angle: angle - 4, length: size * 0.43, breadth: size * 0.23,
              tone: pigment(0xE6968C, ink: 0.42))
    }

    private func plumBlossom(_ center: CGPoint, radius: CGFloat, angle: CGFloat) {
        for i in 0..<5 {
            let heading = angle + CGFloat(i) * 72
            let root = polar(center, heading, radius * 0.11)
            petal(root, angle: heading, length: radius * (i == 4 ? 0.99 : 1.09),
                  breadth: radius * 0.51,
                  tone: pigment(i.isMultiple(of: 2) ? 0xD87972 : 0xDE827B, ink: 0.52))
        }
        dot(center, radius: radius * 0.23, tone: pigment(0xBB635E, ink: 0.67))
        for i in 0..<11 {
            let heading = CGFloat(i) * 360 / 11
            let offset = radius * [0.51, 0.55, 0.62][i % 3]
            let end = polar(center, heading, offset)
            stroke(polar(center, heading, radius * 0.09), [.line(end)], wood, width: 0.62)
            dot(end, radius: 0.86, tone: wood)
        }
    }

    // Orchid: arching, continuous ribbon leaves; the flowers are separate
    // pink sprays, not generic radial flowers.
    func orchid(_ level: Int) {
        let size: [CGFloat] = [0.56, 0.67, 0.76, 0.85, 0.91, 0.96, 1]
        drawAboutBase(scale: size[level]) { art in
            if level >= 2 { art.orchidFlowerSpike(level) }
            art.ribbon(point(99, 183), bend: point(82, 111), tip: point(39, 126), width: 5.8, tone: green)
            art.ribbon(point(100, 183), bend: point(116, 113), tip: point(152, 130), width: 5.6, tone: sage)
            if level > 0 {
                art.ribbon(point(100, 183), bend: point(110, 135), tip: point(124, 138), width: 3.0, tone: green)
            }
            if level > 1 {
                art.ribbon(point(100, 183), bend: point(104, 82), tip: point(48, 78), width: 6.1, tone: sage)
            }
            if level > 2 {
                art.ribbon(point(101, 183), bend: point(119, 97), tip: point(168, 104), width: 5.4, tone: green)
            }
            if level > 3 {
                art.ribbon(point(101, 183), bend: point(142, 121), tip: point(169, 155), width: 6.5, tone: green)
            }
        }
    }

    private func orchidFlowerSpike(_ level: Int) {
        let top: CGPoint = point(133, level > 3 ? 38 : 48)
        stroke(point(100, 183), [.cubic(point(94, 125), point(102, 79), top)], green, width: 2.15)
        let stemColor = pigment(0x667C47, ink: 0.70)
        if level < 4 {
            orchidBud(top, angle: -44, scale: level == 2 ? 0.69 : 0.98)
            if level == 3 {
                stroke(point(112, 90), [.quad(point(125, 85), point(129, 74))], stemColor, width: 1.7)
                orchidBud(point(129, 74), angle: -54, scale: 0.78)
            }
        } else {
            orchidBlossom(top, scale: level == 4 ? 0.75 : 0.98, angle: 8)
            if level >= 5 {
                stroke(point(110, 87), [.quad(point(123, 81), point(129, 71))], stemColor, width: 1.75)
                orchidBlossom(point(128, 74), scale: 0.80, angle: -17)
            }
            if level == 6 {
                stroke(point(105, 112), [.quad(point(103, 103), point(97, 97))], stemColor, width: 1.5)
                orchidBud(point(97, 97), angle: -76, scale: 0.58)
            }
        }
    }

    private func orchidBud(_ root: CGPoint, angle: CGFloat, scale: CGFloat) {
        simpleLeaf(root, angle: angle, length: 20 * scale, breadth: 5.5 * scale,
                   tone: pigment(0xD6AAA8, ink: 0.44), vein: pigment(0xAF7B79, ink: 0.61))
        simpleLeaf(root, angle: angle - 5, length: 16 * scale, breadth: 3.8 * scale,
                   tone: pigment(0xEDCDCA, ink: 0.34))
    }

    private func orchidBlossom(_ center: CGPoint, scale: CGFloat, angle: CGFloat) {
        let ivory = pigment(0xEDCCCA, ink: 0.32)
        let blush = pigment(0xDDB4B3, ink: 0.48)
        let throat = pigment(0xA94966, ink: 0.76)
        let petals: [(CGFloat, CGFloat, CGFloat, Color)] = [
            (-154, 26, 6.5, blush), (-68, 29, 7.2, ivory), (-18, 23, 7.0, blush),
            (143, 17, 8.4, ivory), (44, 20, 8.3, ivory)
        ]
        for (heading, length, width, color) in petals {
            petal(center, angle: heading + angle, length: length * scale, breadth: width * scale, tone: color)
        }
        petal(center, angle: 69 + angle, length: 16 * scale, breadth: 6.4 * scale, tone: throat)
        petal(polar(center, 82 + angle, scale * 3), angle: 69 + angle, length: 12 * scale,
              breadth: 3.6 * scale, tone: pigment(0xF2DBCE, ink: 0.27))
        for i in 0..<6 {
            let p = polar(center, 54 + angle + CGFloat(i % 3) * 10, CGFloat(5 + i) * scale)
            dot(p, radius: 0.75 * scale, tone: throat)
        }
        dot(center, radius: 2.6 * scale, tone: pigment(0xC6A167, ink: 0.54))
    }

    // Bamboo goes from sheathed shoot to a culm and then a grove, preserving
    // the negative space under the leaf sprays. No flowers at any milestone.
    func bamboo(_ level: Int) {
        if level < 2 {
            let height: CGFloat = level == 0 ? 44 : 69
            let y = 183 - height
            draw(point(87, 183), [
                .cubic(point(83, 183 - height * 0.51), point(94, y + 12), point(103, y)),
                .cubic(point(103, y + 19), point(121, 183 - height * 0.29), point(112, 183))
            ], lime)
            draw(point(88, 182), [
                .quad(point(103, 183 - height * 0.51), point(107, y + 12)),
                .cubic(point(112, y + 32), point(116, 175), point(110, 183))
            ], pigment(0xB1B77A, ink: 0.48))
            for fraction in [0.33, 0.57, 0.75] {
                let y = 183 - height * fraction
                stroke(point(90 + fraction * 10, y - 4), [
                    .quad(point(101, y + 7), point(109, y + 6))
                ], pigment(0x79794D, ink: 0.75), width: 0.8)
                stroke(point(89 + fraction * 10, y + 7), [
                    .quad(point(99, y + 5), point(105 + fraction * 5, y - 3))
                ], sage.opacity(0.86), width: 0.9)
            }
            if level > 0 {
                simpleLeaf(point(102, y + 12), angle: -48, length: 17, breadth: 2.8, tone: sage)
            }
            return
        }
        let tall = [89, 112, 128, 142, 149][level - 2]
        if level >= 5 {
            culm(base: 124, lean: 13, top: 63 - CGFloat(level - 5) * 10, width: 5.1,
                 secondary: true, sprays: 2, reverse: false)
        }
        if level == 6 {
            culm(base: 78, lean: -12, top: 84, width: 4.6,
                 secondary: true, sprays: 1, reverse: true)
        }
        culm(base: level >= 5 ? 98 : 100, lean: level >= 4 ? 11 : 6,
             top: CGFloat(183 - tall), width: level <= 3 ? 5.8 : 7.6,
             secondary: false, sprays: level >= 4 ? 3 : 2, reverse: false)
    }

    private func culm(base: CGFloat, lean: CGFloat, top: CGFloat, width: CGFloat,
                      secondary: Bool, sprays: Int, reverse: Bool) {
        let height = 183 - top
        for i in 0..<Int(height / 23) + 1 {
            let low = 183 - CGFloat(i) * 23
            let high = max(top, low - 22.25)
            let fraction = (183 - low) / height
            let root = base + lean * fraction
            let end = base + lean * (183 - high) / height
            let radius = width * (0.52 - fraction * 0.12)
            let tone = secondary ? sage : pigment(i.isMultiple(of: 2) ? 0x879852 : 0x92A165, ink: 0.65)
            draw(point(root - radius, low), [
                .line(point(root + radius, low)),
                .quad(point((end + root) / 2 + radius * 0.78, (low + high) / 2), point(end + radius, high)),
                .line(point(end - radius * 0.84, high)),
                .quad(point((end + root) / 2 - radius, (high + low) / 2), point(root - radius, low))
            ], tone)
            if i > 0 {
                stroke(point(root - radius - 0.2, low), [
                    .quad(point(root, low - 1.3), point(root + radius + 0.2, low))
                ], green, width: 1.55)
                stroke(point(root - radius, low + 1.06), [.line(point(root + radius, low + 1.06))],
                       paper.opacity(0.62), width: 0.62)
            }
        }
        for i in 0..<sprays {
            let side: CGFloat = (i.isMultiple(of: 2) != reverse) ? 1 : -1
            let fraction: CGFloat = [0.73, 0.51, 0.90][i]
            let core = point(base + lean * fraction, 183 - height * fraction)
            let length: CGFloat = secondary ? 23 : [30, 31, 18][i]
            let branch = point(core.x + side * length, core.y - (i == 2 ? 19 : 13))
            stroke(core, [.quad(point(core.x + side * (length * 0.28), core.y - 12), branch)],
                   green, width: secondary ? 0.95 : 1.36)
            let shift: CGFloat = secondary ? 0.8 : 1
            for j in 0..<(secondary ? 3 : 5) {
                let part = 0.34 + CGFloat(j) * 0.145
                let root = point(core.x + side * length * part, core.y + (branch.y - core.y) * part - 4)
                let angle: CGFloat = [-48, 65, -28, 30, -13][j]
                simpleLeaf(root, angle: side > 0 ? angle : 180 - angle,
                           length: [23, 26, 30, 27, 28][j] * shift, breadth: 3.8 * shift,
                           tone: j.isMultiple(of: 2) ? sage : green)
            }
        }
    }

    // Chrysanthemum: lobed greens, a tightly folded bud, finally curled
    // narrow petals. Root level is unchanged across growing branching stalks.
    func chrysanthemum(_ level: Int) {
        let size: [CGFloat] = [0.43, 0.55, 0.68, 0.80, 0.87, 0.95, 1.0]
        drawAboutBase(scale: size[level]) { art in
            let center = point(100, level < 2 ? 113 : (level <= 3 ? 73 : 57))
            let base = point(100, 183)
            let bend = level < 2 ? point(102, 145) : point(95, 124)
            art.stroke(base, [.quad(bend, center)], green,
                       width: level < 2 ? 2.2 : 3.0)
            if level < 2 {
                art.mumLeaf(point(100, 161), angle: -158, length: 42, breadth: 14, light: false)
                art.mumLeaf(point(100, 149), angle: -27, length: 43, breadth: 14, light: true)
                art.mumLeaf(point(100, 127), angle: -124, length: 24, breadth: 8, light: true)
                return
            }
            if level >= 3 { art.mumSideShoots(level) }
            art.mumLeaf(point(99, 160), angle: -160, length: 52, breadth: 14, light: false)
            art.mumLeaf(point(99, 144), angle: -18, length: 43, breadth: 13, light: false)
            art.mumLeaf(point(98, 117), angle: -154, length: level < 5 ? 43 : 29, breadth: 11, light: true)
            if level > 2 {
                art.mumLeaf(point(99, 99), angle: -2, length: 25, breadth: 6.5, light: true)
            }
            if level <= 3 {
                art.mumBud(center, angle: -64, scale: level == 2 ? 0.80 : 1.0)
            } else {
                art.mumFlower(center, radius: [33, 37, 40][level - 4])
            }
        }
    }

    private func mumSideShoots(_ level: Int) {
        let left = point(42, 94), right = point(154, 102)
        stroke(point(98, 178), [.quad(point(53, 144), left)], green, width: 2.2)
        mumLeaf(point(57, 132), angle: -163, length: 35, breadth: 10, light: true)
        if level >= 5 {
            mumFlower(left, radius: level == 5 ? 21 : 24)
        } else {
            mumBud(left, angle: -108, scale: 0.85)
        }
        guard level >= 4 else { return }
        stroke(point(100, 175), [.quad(point(139, 158), right)], green, width: 2.2)
        mumLeaf(point(131, 149), angle: -10, length: 42, breadth: 10, light: true)
        if level >= 5 {
            stroke(point(145, 128), [.quad(point(138, 90), point(157, 60))], green, width: 1.6)
            mumBud(point(157, 60), angle: -59, scale: 0.68)
        }
        if level == 6 {
            mumFlower(right, radius: 27)
        } else {
            mumBud(right, angle: -63, scale: 0.87)
        }
    }

    private func mumLeaf(_ base: CGPoint, angle: CGFloat, length: CGFloat, breadth: CGFloat, light: Bool) {
        simpleLeaf(base, angle: angle, length: length, breadth: breadth, tone: light ? sage : green,
                   toothed: true, lobes: 4, vein: lime.opacity(0.45))
    }

    private func mumBud(_ center: CGPoint, angle: CGFloat, scale: CGFloat) {
        petal(center, angle: angle, length: 24 * scale, breadth: 8.2 * scale,
              tone: pigment(0xE7B353, ink: 0.61))
        petal(center, angle: angle + 26, length: 18 * scale, breadth: 5.9 * scale,
              tone: pigment(0xD99838, ink: 0.78))
        petal(center, angle: angle - 24, length: 13 * scale, breadth: 4.6 * scale, tone: sage)
        let guide = polar(center, angle - 16, 8 * scale)
        stroke(guide, [.quad(polar(center, angle - 27, 14 * scale), polar(center, angle, 21 * scale))],
               pigment(0xF6D894, ink: 0.37), width: 0.8)
    }

    private func mumFlower(_ center: CGPoint, radius: CGFloat) {
        let rings: [(count: Int, size: CGFloat, width: CGFloat, hue: UInt32, ink: Double)] = [
            (17, 1.00, 0.085, 0xDFA949, 0.59),
            (15, 0.75, 0.089, 0xE7B758, 0.66),
            (13, 0.54, 0.087, 0xEABF62, 0.71),
            (10, 0.32, 0.078, 0xE8AC47, 0.80)
        ]
        for (layer, ring) in rings.enumerated() {
            for i in 0..<ring.count {
                let heading = CGFloat(i) * 360 / CGFloat(ring.count) + CGFloat(layer) * 12
                let yStretch: CGFloat = (i % 3 == 0 ? 0.89 : 1.0)
                let length = radius * ring.size * yStretch
                let base = polar(center, heading, radius * 0.055)
                let peak = polar(center, heading + 17, length)
                let ending = polar(center, heading + 25, length * 0.84)
                stroke(base, [
                    .cubic(polar(center, heading - 13, length * 0.54),
                           polar(center, heading - 17, length * 1.18), peak),
                    .quad(polar(center, heading + 26, length * 1.02), ending)
                ], pigment(ring.hue, ink: ring.ink), width: radius * ring.width)
                if layer < 2 && i.isMultiple(of: 3) {
                    stroke(polar(center, heading - 11, length * 0.46), [
                        .quad(polar(center, heading - 10, length * 1.04), peak)
                    ], pigment(0xF3D294, ink: 0.29), width: 0.83)
                }
            }
        }
        dot(center, radius: radius * 0.09, tone: pigment(0xC98932, ink: 0.87))
        dot(point(center.x - 1, center.y - 1), radius: radius * 0.04, tone: pigment(0xEBB956, ink: 0.57))
    }

    // MARK: - Vector primitives

    private func drawAboutBase(scale: CGFloat, _ body: (Drawing) -> Void) {
        var context = context
        context.translateBy(x: 100, y: 183)
        context.scaleBy(x: scale, y: scale)
        context.translateBy(x: -100, y: -183)
        body(Drawing(context: context, fullColor: fullColor, dark: dark))
    }

    private func ribbon(_ base: CGPoint, bend: CGPoint, tip: CGPoint, width: CGFloat, tone: Color) {
        let hand: CGFloat = tip.x < base.x ? 1 : -1
        draw(base, [
            .cubic(point(bend.x + width * hand, base.y - (base.y - bend.y) * 0.82),
                   point(bend.x + width * hand, bend.y - width), tip),
            .cubic(point(bend.x - width * hand, bend.y - width * 2.6),
                   point(bend.x - width * hand, base.y - (base.y - bend.y) * 0.79),
                   point(base.x - hand * 1.9, base.y))
        ], tone)
    }

    private func simpleLeaf(_ root: CGPoint, angle: CGFloat, length: CGFloat, breadth: CGFloat,
                            tone: Color, toothed: Bool = false, lobes: Int = 7, vein: Color? = nil) {
        let theta = angle * .pi / 180
        func local(_ u: CGFloat, _ v: CGFloat) -> CGPoint {
            point(root.x + u * cos(theta) - v * sin(theta), root.y + u * sin(theta) + v * cos(theta))
        }
        if toothed {
            var steps: [Step] = []
            for side in [1, -1] {
                for i in 1...(lobes * 4) {
                    let t = CGFloat(i) / CGFloat(lobes * 4)
                    let along = side > 0 ? t : 1 - t
                    let silhouette = pow(max(0, sin(along * .pi)), 0.72)
                    let value: CGFloat = [0.72, 0.94, 1.0, 0.86][i % 4]
                    steps.append(.line(local(length * along, breadth * silhouette * value * CGFloat(side))))
                }
            }
            draw(root, steps, tone)
        } else {
            draw(root, [
                .cubic(local(length * 0.25, -breadth), local(length * 0.69, -breadth * 1.2), local(length, 0)),
                .cubic(local(length * 0.61, breadth * 0.64), local(length * 0.26, breadth), root)
            ], tone)
        }
        if let vein {
            stroke(local(1, 0), [.quad(local(length * 0.46, -breadth * 0.065), local(length * 0.87, 0))],
                   vein, width: 0.55)
        }
    }

    private func petal(_ root: CGPoint, angle: CGFloat, length: CGFloat, breadth: CGFloat, tone: Color) {
        let theta = angle * .pi / 180
        func local(_ u: CGFloat, _ v: CGFloat) -> CGPoint {
            point(root.x + u * cos(theta) - v * sin(theta), root.y + u * sin(theta) + v * cos(theta))
        }
        draw(root, [
            .cubic(local(length * 0.38, -breadth * 1.45), local(length * 1.10, -breadth), local(length, 0)),
            .cubic(local(length * 1.02, breadth), local(length * 0.39, breadth * 1.38), root)
        ], tone)
    }

    private enum Step {
        case line(CGPoint)
        case quad(CGPoint, CGPoint)
        case cubic(CGPoint, CGPoint, CGPoint)
    }

    private func shape(_ start: CGPoint, _ steps: [Step], close: Bool = false) -> Path {
        Path { path in
            path.move(to: start)
            for step in steps {
                switch step {
                case let .line(end): path.addLine(to: end)
                case let .quad(control, end): path.addQuadCurve(to: end, control: control)
                case let .cubic(a, b, end): path.addCurve(to: end, control1: a, control2: b)
                }
            }
            if close { path.closeSubpath() }
        }
    }

    private func filled(_ start: CGPoint, _ steps: [Step]) -> Path {
        shape(start, steps, close: true)
    }

    private func draw(_ start: CGPoint, _ steps: [Step], _ tone: Color) {
        context.fill(filled(start, steps), with: .color(tone))
    }

    private func stroke(_ start: CGPoint, _ steps: [Step], _ tone: Color, width: CGFloat) {
        context.stroke(shape(start, steps), with: .color(tone),
                       style: StrokeStyle(lineWidth: width, lineCap: .round, lineJoin: .round))
    }

    private func dot(_ p: CGPoint, radius: CGFloat, tone: Color) {
        context.fill(Path(ellipseIn: CGRect(x: p.x - radius, y: p.y - radius, width: radius * 2, height: radius * 2)),
                     with: .color(tone))
    }

    private func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: x, y: y) }

    private func polar(_ center: CGPoint, _ degrees: CGFloat, _ radius: CGFloat) -> CGPoint {
        let theta = degrees * .pi / 180
        return point(center.x + cos(theta) * radius, center.y + sin(theta) * radius)
    }
}
