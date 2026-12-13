#if os(iOS)
import SwiftUI
import UIKit

/// One approved transparent raster per character; only the character being drawn
/// is decoded in WidgetKit. The application uses the exact same portraits.
struct CompanionPortrait {
    let character: ReadingCompanion
    let reading: Bool
    var fullColor = true
    var milestone: ReadingCompanion.Milestone = .graduate
    var atmosphere: KkTreeAtmosphere = .standard
    var showAccents = true

    private static let images: NSCache<NSString, UIImage> = {
        let result = NSCache<NSString, UIImage>()
        result.countLimit = ReadingCompanion.allCases.count
        result.totalCostLimit = 6 * 512 * 512 * 4
        return result
    }()

    private static func image(_ role: ReadingCompanion) -> UIImage? {
        let key = role.assetName as NSString
        if let image = images.object(forKey: key) { return image }
        guard let url = Bundle.main.url(forResource: role.assetName, withExtension: "png",
                                        subdirectory: "ReadingCompanions"),
              let image = UIImage(contentsOfFile: url.path) else { return nil }
        let cost = (image.cgImage?.bytesPerRow ?? 0) * (image.cgImage?.height ?? 0)
        images.setObject(image, forKey: key, cost: cost)
        return image
    }

    func draw(in context: GraphicsContext, frame: CGRect) {
        guard frame.width > 0, frame.height > 0 else { return }
        let area = CompanionMascotLayout.fit(frame)
        var ctx = context
        ctx.translateBy(x: area.minX, y: area.minY)
        ctx.scaleBy(x: area.width, y: area.height)
        let imageFrame = CompanionMascotLayout.imageFrame(stage: milestone)
        if let cgImage = Self.image(character)?.cgImage {
            ctx.drawLayer { imageContext in
                if !fullColor { imageContext.addFilter(.saturation(0)) }
                imageContext.draw(Image(decorative: cgImage, scale: 1), in: imageFrame)
            }
        } else {
            // An incomplete test bundle must stay readable and never crash WidgetKit.
            let names: [ReadingCompanion: String] = [
                .tree: "tree.fill", .cat: "cat.fill", .dog: "dog.fill",
                .cloud: "cloud.fill", .fox: "pawprint.fill", .dumpling: "circle.fill"
            ]
            icon(names[character] ?? "tree.fill", ink: color(0x628A63), at: imageFrame, in: ctx)
        }
        guard showAccents else { return }

        let leaf = color(0x679870)
        let cocoa = color(0x986D57)
        let blush = color(0xC77D8A)
        let gold = color(0xC48F37)
        let sky = color(0x7B9BAE)
        let left = CompanionMascotLayout.leftProp
        let right = CompanionMascotLayout.rightProp
        switch milestone {
        case .nest:
            // A tiny nest sits beside the smallest portrait.
            icon("moon.stars.fill", ink: cocoa, at: left, in: ctx)
        case .peek:
            icon("bookmark.fill", ink: sky, at: right, in: ctx)
        case .sprout:
            icon("leaf.fill", ink: leaf, at: left, in: ctx)
            icon("book.closed.fill", ink: cocoa, at: right, in: ctx)
        case .bow:
            icon("ribbon.fill", ink: blush, at: left, in: ctx)
            icon("book.fill", ink: leaf, at: right, in: ctx)
        case .star:
            icon("star.circle.fill", ink: gold, at: left, in: ctx)
            icon("books.vertical.fill", ink: cocoa, at: right, in: ctx)
        case .spectacles:
            // Glasses are set beside the open book rather than over their eyes.
            icon("eyeglasses", ink: cocoa, at: left, in: ctx)
            icon("bookmark.circle.fill", ink: sky, at: right, in: ctx)
        case .graduate:
            icon("graduationcap.fill", ink: cocoa, at: left, in: ctx)
            icon("seal.fill", ink: gold, at: right, in: ctx)
        }
        if reading {
            icon("sparkle", ink: gold, at: CompanionMascotLayout.readingSlot, in: ctx)
        }
        guard atmosphere.enabled else { return }
        let seasonal = seasonAccent()
        icon(seasonal.0, ink: color(seasonal.1), at: CompanionMascotLayout.seasonalSlot, in: ctx)
        for (festival, slot) in zip(atmosphere.festivals, CompanionMascotLayout.twoFestivalSlots) {
            let decoration = holidayAccent(festival)
            icon(decoration.0, ink: color(decoration.1), at: slot, in: ctx)
        }
    }

    private func color(_ rgb: Int) -> Color {
        fullColor
            ? Color(red: Double(rgb >> 16) / 255, green: Double((rgb >> 8) & 255) / 255, blue: Double(rgb & 255) / 255)
            : .primary.opacity(0.77)
    }

    private func icon(_ name: String, ink: Color, at bounds: CGRect, in context: GraphicsContext) {
        // SwiftUI text uses point-sized SF symbols. Resolve at 100 points,
        // then fit the glyph once in our normalized geometry.
        let symbol = context.resolve(Text(Image(systemName: name)).font(.system(size: 100, weight: .medium)).foregroundColor(ink))
        let size = symbol.measure(in: CGSize(width: 200, height: 200))
        guard size.width > 0, size.height > 0 else { return }
        let factor = min(bounds.width / size.width, bounds.height / size.height)
        var ctx = context
        ctx.translateBy(x: bounds.midX, y: bounds.midY)
        ctx.scaleBy(x: factor, y: factor)
        ctx.draw(symbol, at: .zero, anchor: .center)
    }

    private func seasonAccent() -> (String, Int) {
        switch atmosphere.solarTerm {
        case .rainWater, .grainRain, .whiteDew, .coldDew: return ("drop.fill", 0x7A9AAE)
        case .awakeningOfInsects: return ("ladybug.fill", 0xBC6B5B)
        case .clearAndBright, .startOfSpring, .springEquinox: return ("camera.macro", 0xC48493)
        case .grainFull, .grainInEar: return ("leaf.fill", 0x8A9D62)
        case .minorHeat, .majorHeat, .summerSolstice: return ("sun.max.fill", 0xD49B44)
        case .minorSnow, .majorSnow, .winterSolstice, .minorCold, .majorCold: return ("snowflake", 0x7396B5)
        default:
            switch atmosphere.season {
            case .spring: return ("leaf.fill", 0x72A16F)
            case .summer: return ("sun.min.fill", 0xD49B55)
            case .autumn: return ("leaf.fill", 0xBD7952)
            case .winter: return ("snowflake", 0x7396B5)
            }
        }
    }

    private func holidayAccent(_ festival: KkTreeFestival) -> (String, Int) {
        switch festival {
        case .newYear: return ("sparkles", 0xC28D44)
        case .valentinesDay, .qixi: return ("heart.fill", 0xCB718E)
        case .springFestival, .lanternFestival: return ("lightbulb.fill", 0xCC5B54)
        case .qingming: return ("leaf.fill", 0x6F9D78)
        case .dragonBoat: return ("sailboat.fill", 0x729A91)
        case .independenceDay, .nationalDay: return ("star.fill", 0xC57059)
        case .midAutumn: return ("moon.stars.fill", 0xC59444)
        case .doubleNinth: return ("mountain.2.fill", 0x938A6B)
        case .halloween: return ("moon.fill", 0xB67254)
        case .thanksgiving: return ("leaf.fill", 0xBB7652)
        case .christmas: return ("gift.fill", 0xAF655C)
        case .arborDay: return ("tree.fill", 0x719763)
        case .laborDay: return ("sun.max.fill", 0xC99251)
        case .none: return ("sparkle", 0xC28D44)
        }
    }
}
#endif
