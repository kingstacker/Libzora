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
            } else {
                switch atmosphere.solarTerm {
                case .startOfSpring, .awakeningOfInsects, .springEquinox, .clearAndBright:
                    if atmosphere.enabled { attach(.blossom, sideOnly: true, in: ctx) }
                default: break
                }
            }
        } else if let first = festive.first {
            attach(first, in: ctx)
            if let second = festive.dropFirst().first(where: { $0 != first && !$0.isHat }) {
                attach(second, sideOnly: true, in: ctx)
            }
        } else if atmosphere.enabled && atmosphere.solarTerm == .springEquinox {
            attach(.blossom, sideOnly: true, in: ctx)
        }
    }

    private func attach(_ part: CompanionAttachment, sideOnly: Bool = false, in context: GraphicsContext) {
        let pose = CompanionMascotLayout.attachment(part, for: character, sideOnly: sideOnly)
        var ctx = context
        ctx.translateBy(x: pose.anchor.x, y: pose.anchor.y)
        ctx.rotate(by: .degrees(pose.degrees))
        _ = render(part.assetName, at: pose.unrotatedFrame, in: ctx)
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
        case .newYear, .springFestival, .lanternFestival, .nationalDay, .dragonBoat, .independenceDay: return .knot
        case .midAutumn, .doubleNinth, .thanksgiving: return .moon
        case .valentinesDay, .qingming, .qixi, .arborDay, .laborDay: return .blossom
        case .none: return nil
        }
    }
}
#endif
