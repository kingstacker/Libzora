#if os(iOS)
import SwiftUI
import UIKit

/// Transparent artwork shared verbatim by the iOS settings and WidgetKit.
/// WidgetKit decodes only one 512px portrait and up to two 256px decorations.
struct CompanionPortrait {
    let character: ReadingCompanion
    let reading: Bool
    var fullColor = true
    var milestone: ReadingCompanion.Milestone = .graduate
    var atmosphere: KkTreeAtmosphere = .standard
    var showAccents = true

    private static let images: NSCache<NSString, UIImage> = {
        let result = NSCache<NSString, UIImage>()
        result.countLimit = 12
        result.totalCostLimit = 7 * 512 * 512 * 4
        return result
    }()

    private static func image(_ name: String) -> UIImage? {
        let key = name as NSString
        if let image = images.object(forKey: key) { return image }
        guard let url = Bundle.main.url(forResource: name, withExtension: "png", subdirectory: "ReadingCompanions"),
              let image = UIImage(contentsOfFile: url.path) else { return nil }
        let cost = (image.cgImage?.bytesPerRow ?? 0) * (image.cgImage?.height ?? 0)
        images.setObject(image, forKey: key, cost: cost)
        return image
    }

    private func render(_ name: String, at frame: CGRect, in context: GraphicsContext) -> Bool {
        guard let image = Self.image(name)?.cgImage else { return false }
        context.drawLayer { layer in
            if !fullColor { layer.addFilter(.saturation(0)) }
            layer.draw(Image(decorative: image, scale: 1), in: frame)
        }
        return true
    }

    func draw(in context: GraphicsContext, frame: CGRect) {
        guard frame.width > 0, frame.height > 0 else { return }
        let area = CompanionMascotLayout.fit(frame)
        var ctx = context
        ctx.translateBy(x: area.minX, y: area.minY)
        ctx.scaleBy(x: area.width, y: area.height)
        let bodyFrame = CompanionMascotLayout.imageFrame(stage: milestone)
        if showAccents { drawAtmosphere(in: ctx) }

        // Draw on an object-local canvas: its adornments follow its pose and
        // ground anchor as it grows, rather than floating around the card.
        ctx.translateBy(x: bodyFrame.minX, y: bodyFrame.minY)
        ctx.scaleBy(x: bodyFrame.width, y: bodyFrame.height)
        let attitude: Double = showAccents && milestone == .nest ? -4 : showAccents && milestone == .peek ? 3 : 0
        ctx.translateBy(x: 0.5, y: 0.90)
        ctx.rotate(by: .degrees(attitude))
        ctx.translateBy(x: -0.5, y: -0.90)
        let unit = CGRect(x: 0, y: 0, width: 1, height: 1)
        guard render(character.assetName, at: unit, in: ctx) else {
            fallback(in: ctx)
            return
        }
        guard showAccents else { return }

        drawGrowthProp(in: ctx)
        let festive = atmosphere.enabled ? atmosphere.festivals.compactMap(Self.festiveAttachment) : []
        if let first = festive.first, first.isHat {
            // Don't stack a graduation cap on a Santa hat. The 180-hour
            // posture/scale remains; a second celebration can add one pin.
            attach(first, in: ctx)
            if let second = festive.dropFirst().first(where: { !$0.isHat }) {
                attach(second, sideOnly: true, in: ctx)
            }
        } else if milestone == .graduate {
            attach(.graduate, in: ctx)
            if let first = festive.first {
                attach(first, sideOnly: true, in: ctx)
            } else if atmosphere.enabled, let term = atmosphere.solarTerm {
                attachSeasonal(term.companionWear, sideOnly: true, in: ctx)
            }
        } else if let first = festive.first {
            attach(first, in: ctx)
            if let second = festive.dropFirst().first(where: { $0 != first && !$0.isHat }) {
                attach(second, sideOnly: true, in: ctx)
            }
        } else if atmosphere.enabled, let term = atmosphere.solarTerm {
            attachSeasonal(term.companionWear, sideOnly: false, in: ctx)
        }
    }

    private func attach(_ part: CompanionAttachment, sideOnly: Bool = false, in context: GraphicsContext) {
        let pose = CompanionMascotLayout.attachment(part, for: character, sideOnly: sideOnly)
        var ctx = context
        ctx.translateBy(x: pose.anchor.x, y: pose.anchor.y)
        ctx.rotate(by: .degrees(pose.degrees))
        if part.isVectorCharm {
            drawCharm(part, in: pose.unrotatedFrame, context: ctx)
        } else {
            _ = render(part.assetName, at: pose.unrotatedFrame, in: ctx)
        }
    }

    private func color(_ rgb: Int, opacity: Double = 1) -> Color {
        fullColor
            ? Color(red: Double(rgb >> 16) / 255, green: Double((rgb >> 8) & 255) / 255, blue: Double(rgb & 255) / 255).opacity(opacity)
            : .primary.opacity(0.70 * opacity)
    }

    private func fallback(in ctx: GraphicsContext) {
        // Only for incomplete development bundles, never used with packaged art.
        let names: [ReadingCompanion: String] = [
            .tree: "tree.fill", .cat: "cat.fill", .dog: "dog.fill", .cloud: "cloud.fill",
            .fox: "pawprint.fill", .dumpling: "circle.fill"
        ]
        let text = Text(Image(systemName: names[character] ?? "tree.fill"))
            .font(.system(size: 64)).foregroundColor(color(0x9DAF82))
        var scaled = ctx
        scaled.scaleBy(x: 0.011, y: 0.011)
        scaled.draw(scaled.resolve(text), at: CGPoint(x: 45, y: 47), anchor: .center)
    }

    /// The photos already contain a book. Small additions touch the lower
    /// edge of that scene; leave their expression and book illustration intact.
    private func drawGrowthProp(in ctx: GraphicsContext) {
        let x: CGFloat = character == .tree || character == .fox ? 0.77 : 0.71
        let bookY: CGFloat = character == .cloud ? 0.69 : 0.81
        let muted = color(0xA96574, opacity: 0.83)
        let gold = color(0xE7A851, opacity: 0.85)
        switch milestone {
        case .nest:
            break
        case .peek:
            bookmark(x, bookY, muted, in: ctx)
        case .sprout:
            let leaf = Path(ellipseIn: CGRect(x: x - 0.013, y: bookY, width: 0.045, height: 0.021))
            ctx.fill(leaf, with: .linearGradient(Gradient(colors: [color(0xBED099), color(0x7A995B)]),
                                                startPoint: CGPoint(x: x, y: bookY),
                                                endPoint: CGPoint(x: x + 0.025, y: bookY + 0.020)))
        case .bow:
            let bow = Path { p in
                p.addEllipse(in: CGRect(x: x - 0.024, y: bookY - 0.014, width: 0.035, height: 0.030))
                p.addEllipse(in: CGRect(x: x + 0.002, y: bookY - 0.014, width: 0.035, height: 0.030))
            }
            ctx.fill(bow, with: .color(muted))
            ctx.fill(Path(ellipseIn: CGRect(x: x, y: bookY - 0.007, width: 0.014, height: 0.014)), with: .color(gold))
        case .star:
            star(center: CGPoint(x: x + 0.01, y: bookY), radius: 0.026, color: gold, in: ctx)
        case .spectacles:
            // Tiny spare reading glasses rest next to the book, not on a face.
            let plane = bookY + 0.058
            let rim = Path { p in
                p.addEllipse(in: CGRect(x: x - 0.005, y: plane, width: 0.027, height: 0.021))
                p.addEllipse(in: CGRect(x: x + 0.030, y: plane, width: 0.027, height: 0.021))
                p.move(to: CGPoint(x: x + 0.022, y: plane + 0.010))
                p.addLine(to: CGPoint(x: x + 0.030, y: plane + 0.010))
            }
            ctx.stroke(rim, with: .color(color(0x946750, opacity: 0.88)), lineWidth: 0.006)
        case .graduate:
            // Headwear is composited in the same local pose above.
            break
        }
    }

    private func bookmark(_ x: CGFloat, _ y: CGFloat, _ pigment: Color, in ctx: GraphicsContext) {
        let p = Path { p in
            p.move(to: CGPoint(x: x, y: y))
            p.addLine(to: CGPoint(x: x + 0.023, y: y))
            p.addLine(to: CGPoint(x: x + 0.023, y: y + 0.055))
            p.addLine(to: CGPoint(x: x + 0.011, y: y + 0.044))
            p.addLine(to: CGPoint(x: x, y: y + 0.055))
            p.closeSubpath()
        }
        ctx.fill(p, with: .color(pigment))
    }

    private func star(center: CGPoint, radius: CGFloat, color: Color, in ctx: GraphicsContext) {
        let p = Path { p in
            for i in 0..<10 {
                let angle = CGFloat(i) * .pi / 5 - .pi / 2
                let r = i.isMultiple(of: 2) ? radius : radius * 0.46
                let point = CGPoint(x: center.x + cos(angle) * r, y: center.y + sin(angle) * r)
                if i == 0 { p.move(to: point) } else { p.addLine(to: point) }
            }
            p.closeSubpath()
        }
        ctx.fill(p, with: .color(color))
    }

    private func attachSeasonal(_ wear: CompanionSeasonalWear, sideOnly: Bool, in context: GraphicsContext) {
        let pose = CompanionMascotLayout.attachment(.blossom, for: character, sideOnly: sideOnly)
        var ctx = context
        ctx.translateBy(x: pose.anchor.x, y: pose.anchor.y)
        ctx.rotate(by: .degrees(pose.degrees))
        let frame = pose.unrotatedFrame
        ctx.translateBy(x: frame.minX, y: frame.minY)
        ctx.scaleBy(x: frame.width / 100, y: frame.height / 100)
        let tint = color(wear.tint)
        let highlight = color(0xFFF0DA)
        let edge = color(0x59485D, opacity: 0.26)
        func oval(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ pigment: Color) {
            let p = Path(ellipseIn: CGRect(x: x, y: y, width: w, height: h))
            ctx.fill(p, with: .color(pigment))
        }
        func stroke(_ a: CGPoint, _ b: CGPoint, _ pigment: Color, _ width: CGFloat) {
            let path = Path { p in p.move(to: a); p.addLine(to: b) }
            ctx.stroke(path, with: .color(pigment), style: StrokeStyle(lineWidth: width, lineCap: .round))
        }
        func point(_ angle: Double, _ radius: CGFloat) -> CGPoint {
            CGPoint(x: 50 + cos(angle) * radius, y: 50 + sin(angle) * radius)
        }
        switch wear.shape {
        case .knit:
            let ribbon = Path { p in
                p.move(to: CGPoint(x: 49, y: 48))
                p.addQuadCurve(to: CGPoint(x: 16, y: 26), control: CGPoint(x: 27, y: 16))
                p.addQuadCurve(to: CGPoint(x: 17, y: 61), control: CGPoint(x: 11, y: 43))
                p.addLine(to: CGPoint(x: 38, y: 57))
                p.addLine(to: CGPoint(x: 26, y: 80))
                p.addLine(to: CGPoint(x: 43, y: 83))
                p.addLine(to: CGPoint(x: 51, y: 63))
                p.addLine(to: CGPoint(x: 63, y: 80))
                p.addLine(to: CGPoint(x: 77, y: 75))
                p.addLine(to: CGPoint(x: 64, y: 57))
                p.addQuadCurve(to: CGPoint(x: 85, y: 61), control: CGPoint(x: 83, y: 65))
                p.addQuadCurve(to: CGPoint(x: 84, y: 26), control: CGPoint(x: 90, y: 40))
                p.addQuadCurve(to: CGPoint(x: 49, y: 48), control: CGPoint(x: 75, y: 18))
                p.closeSubpath()
            }
            ctx.fill(ribbon, with: .linearGradient(Gradient(colors: [tint.opacity(0.82), tint]),
                startPoint: CGPoint(x: 30, y: 22), endPoint: CGPoint(x: 67, y: 78)))
            ctx.stroke(ribbon, with: .color(edge), lineWidth: 2)
            for i in 0..<wear.detail {
                let y = CGFloat(34 + i * 7)
                stroke(CGPoint(x: 19, y: y), CGPoint(x: 32, y: y + 4), highlight.opacity(0.82), 2.5)
                stroke(CGPoint(x: 68, y: y + 4), CGPoint(x: 81, y: y), highlight.opacity(0.82), 2.5)
            }
            oval(41, 43, 20, 22, tint)
            oval(45, 46, 11, 5, highlight.opacity(0.65))
        case .flake, .sun:
            let isSnow = wear.shape == .flake
            for i in 0..<wear.detail {
                let angle = Double(i) * 2 * .pi / Double(wear.detail) - .pi / 2
                let end = point(angle, isSnow ? 30 : 32)
                stroke(point(angle, isSnow ? 8 : 21), end, tint, isSnow ? 6 : 5)
                if isSnow {
                    let joint = point(angle, 20)
                    for delta in [-0.24, 0.24] {
                        stroke(joint, point(angle + delta, 29), tint, 4)
                    }
                }
            }
            oval(isSnow ? 42 : 34, isSnow ? 42 : 34,
                 isSnow ? 16 : 32, isSnow ? 16 : 32, tint)
            oval(44, 40, 8, 5, highlight)
        case .drops:
            let anchors: [CGPoint] = wear.detail == 1 ? [CGPoint(x: 50, y: 48)]
                : wear.detail == 2 ? [CGPoint(x: 40, y: 43), CGPoint(x: 65, y: 57)]
                : [CGPoint(x: 29, y: 49), CGPoint(x: 53, y: 38), CGPoint(x: 72, y: 60)]
            for c in anchors {
                let rx: CGFloat = wear.detail == 1 ? 18 : 10
                let drop = Path { p in
                    p.move(to: CGPoint(x: c.x, y: c.y - rx * 1.45))
                    p.addQuadCurve(to: CGPoint(x: c.x, y: c.y + rx),
                                   control: CGPoint(x: c.x + 2.1 * rx, y: c.y + rx))
                    p.addQuadCurve(to: CGPoint(x: c.x, y: c.y - rx * 1.45),
                                   control: CGPoint(x: c.x - 2.1 * rx, y: c.y + rx))
                    p.closeSubpath()
                }
                ctx.fill(drop, with: .color(tint))
                ctx.stroke(drop, with: .color(edge), lineWidth: 2)
                oval(c.x - 0.43 * rx, c.y - 0.03 * rx, 0.4 * rx, 0.34 * rx, highlight)
            }
        case .flower:
            for i in 0..<wear.detail {
                let p = point(Double(i) * 2 * .pi / Double(wear.detail) - .pi / 2, 16)
                oval(p.x - 12, p.y - 12, 24, 24, tint)
                oval(p.x - 8, p.y - 7, 8, 5, highlight.opacity(0.52))
            }
            oval(41, 41, 18, 18, color(0xDDA24F))
            oval(44, 44, 6, 5, highlight)
        case .beetle:
            let shell = color(0x704455)
            oval(38, 21, 24, 20, shell)
            oval(26, 34, 48, 42, tint)
            stroke(CGPoint(x: 50, y: 37), CGPoint(x: 50, y: 72), shell.opacity(0.55), 3)
            for (x, y) in [(34.0, 47.0), (41.0, 59.0), (59.0, 47.0), (54.0, 60.0)] {
                oval(x, y, 7, 7, shell)
            }
            oval(38, 38, 8, 4, highlight)
        case .leaves, .wheat:
            let isWheat = wear.shape == .wheat
            let stem = color(isWheat ? 0xAB7848 : 0x737F52)
            stroke(CGPoint(x: 35, y: 78), CGPoint(x: 66, y: 24), stem, 4)
            for i in 0..<wear.detail {
                let y: CGFloat = 64 - CGFloat(i) * (isWheat ? 9 : 10)
                let x: CGFloat = 42 + CGFloat(i) * 5
                let s: CGFloat = i.isMultiple(of: 2) ? -1 : 1
                let tip = CGPoint(x: x + s * (isWheat ? 19 : 24), y: y - 15)
                let pin = CGPoint(x: x, y: y)
                let foil = Path { p in
                    p.move(to: pin)
                    p.addQuadCurve(to: tip, control: CGPoint(x: x + s * 3, y: y - 18))
                    p.addQuadCurve(to: pin, control: CGPoint(x: x + s * 22, y: y + 2))
                    p.closeSubpath()
                }
                ctx.fill(foil, with: .color(tint))
                ctx.stroke(foil, with: .color(edge), lineWidth: 1.5)
                stroke(pin, CGPoint(x: (pin.x + tip.x) / 2, y: (pin.y + tip.y) / 2), highlight.opacity(0.63), 2)
            }
            if isWheat { oval(60, 20, 12, 19, tint) }
        }
    }

    /// Compact enamel-style pins drawn in the same pose and bounds as the plush accessories.
    private func drawCharm(_ part: CompanionAttachment, in bounds: CGRect, context: GraphicsContext) {
        var ctx = context
        ctx.translateBy(x: bounds.minX, y: bounds.minY)
        ctx.scaleBy(x: bounds.width / 100, y: bounds.height / 100)
        func fill(_ path: Path, _ light: Int, _ shade: Int) {
            ctx.fill(path, with: .linearGradient(Gradient(colors: [color(light), color(shade)]),
                    startPoint: CGPoint(x: 30, y: 17), endPoint: CGPoint(x: 67, y: 88)))
        }
        func oval(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ light: Int, _ shade: Int) {
            fill(Path(ellipseIn: CGRect(x: x, y: y, width: w, height: h)), light, shade)
        }
        func polygon(_ points: [CGPoint]) -> Path {
            Path { p in
                p.move(to: points[0])
                for point in points.dropFirst() { p.addLine(to: point) }
                p.closeSubpath()
            }
        }
        switch part {
        case .independenceBow:
            for left in [true, false] {
                let x: CGFloat = left ? 14 : 53
                let ribbon = Path(roundedRect: CGRect(x: x, y: 29, width: 33, height: 41),
                                  cornerRadius: 11)
                fill(ribbon, left ? 0x5C82BD : 0xF5847B, left ? 0x2B488B : 0xB63243)
                if left {
                    star(center: CGPoint(x: 29, y: 45), radius: 9, color: color(0xFFF4D9), in: ctx)
                } else {
                    for y in [41.0, 54.0] {
                        fill(Path(roundedRect: CGRect(x: 58, y: y, width: 23, height: 5), cornerRadius: 2.5),
                             0xFFF5E5, 0xFFE3CA)
                    }
                }
            }
            oval(39, 40, 22, 22, 0xFAE1AE, 0xCF9B51)
        case .harvest:
            fill(polygon([CGPoint(x: 64, y: 31), CGPoint(x: 74, y: 17), CGPoint(x: 81, y: 34),
                          CGPoint(x: 89, y: 36), CGPoint(x: 79, y: 52), CGPoint(x: 62, y: 47)]), 0xE9A451, 0xBB5542)
            fill(Path(roundedRect: CGRect(x: 44, y: 22, width: 8, height: 18), cornerRadius: 4), 0x8F9B52, 0x5D743C)
            oval(14, 38, 43, 40, 0xFFB65F, 0xD46637)
            oval(38, 37, 39, 41, 0xF6A24B, 0xC55B34)
            oval(30, 34, 34, 47, 0xFFC371, 0xDC763D)
        case .easterEggs:
            oval(13, 22, 39, 54, 0xD0C3F9, 0x9475B9)
            oval(47, 30, 39, 54, 0xC5E9AD, 0x6DA662)
            for (x, y) in [(23.0, 48.0), (57.0, 56.0)] {
                oval(x, y, 7, 7, 0xFFF6E2, 0xFFE2C0)
                oval(x + 12, y - 4, 7, 7, 0xFFF6E2, 0xFFE2C0)
            }
        case .remembrance:
            for (x, y) in [(18.0, 32.0), (32.0, 19.0), (49.0, 23.0), (52.0, 42.0), (28.0, 47.0)] {
                oval(x, y, 32, 31, 0xEF8E83, 0xB74254)
            }
            oval(43, 39, 16, 16, 0x64444D, 0x372E3B)
        case .worker:
            fill(Path(roundedRect: CGRect(x: 37, y: 19, width: 27, height: 23), cornerRadius: 7), 0xE2B774, 0xAD694F)
            fill(Path(roundedRect: CGRect(x: 16, y: 32, width: 69, height: 43), cornerRadius: 11), 0xF6BA77, 0xB8794D)
            fill(Path(roundedRect: CGRect(x: 43, y: 47, width: 15, height: 12), cornerRadius: 3), 0xFFF1CC, 0xD8B675)
        default: break
        }
    }

    private func drawAtmosphere(in ctx: GraphicsContext) {
        guard atmosphere.enabled else { return }
        let tone: Int
        switch atmosphere.solarTerm {
        case .rainWater, .grainRain, .whiteDew, .coldDew: tone = 0x8CAFBD
        case .awakeningOfInsects, .clearAndBright, .startOfSpring, .springEquinox: tone = 0xD79CAE
        case .grainFull, .grainInEar: tone = 0xA4AD79
        case .minorHeat, .majorHeat, .summerSolstice: tone = 0xE0B56A
        case .minorSnow, .majorSnow, .winterSolstice, .minorCold, .majorCold: tone = 0x8BAFC8
        default:
            switch atmosphere.season {
            case .spring: tone = 0xA1BE83
            case .summer: tone = 0xDAB668
            case .autumn: tone = 0xCF9F68
            case .winter: tone = 0x97B7C9
            }
        }
        let glow = color(tone, opacity: reading ? 0.58 : 0.35)
        let drops = atmosphere.solarTerm == .majorSnow ? 4 : 2
        for i in 0..<drops {
            let x: CGFloat = i.isMultiple(of: 2) ? 0.17 + CGFloat(i) * 0.056 : 0.89 - CGFloat(i) * 0.045
            let y: CGFloat = 0.20 + CGFloat(i) * 0.09
            let radius: CGFloat = i == 0 ? 0.008 : 0.005
            ctx.fill(Path(ellipseIn: CGRect(x: x, y: y, width: radius * 2, height: radius * 2)), with: .color(glow))
        }
    }

    private static func festiveAttachment(_ festival: KkTreeFestival) -> CompanionAttachment? {
        switch festival {
        case .christmas: return .santa
        case .halloween: return .pumpkin
        case .newYear, .springFestival, .lanternFestival, .nationalDay, .dragonBoat: return .knot
        case .midAutumn, .doubleNinth: return .moon
        case .independenceDay: return .independenceBow
        case .thanksgiving: return .harvest
        case .easter: return .easterEggs
        case .memorialDay: return .remembrance
        case .usLaborDay: return .worker
        case .valentinesDay, .qingming, .qixi, .arborDay, .laborDay: return .blossom
        case .none: return nil
        }
    }
}
#endif
