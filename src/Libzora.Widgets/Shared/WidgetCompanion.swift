import SwiftUI
import ImageIO

/// Both the live picker and WidgetKit draw the same scene. The original tree
/// is rendered separately; only its three additional US holidays pass here.
struct CompanionPortrait {
    let character: ReadingCompanion
    var appearance: CompanionAppearance? = nil
    let reading: Bool
    let fullColor: Bool
    let stage: KkTreeStage
    let atmosphere: KkTreeAtmosphere
    let scheme: ColorScheme
    var showMilestoneDetails: Bool = true

    private static let images: NSCache<NSString, CGImage> = {
        let result = NSCache<NSString, CGImage>()
        // The app picker draws six thumbnails alongside the current animals.
        result.countLimit = Bundle.main.bundleURL.pathExtension == "appex" ? 3 : 9
        result.totalCostLimit = result.countLimit * 512 * 512 * 4
        return result
    }()

    private static func image(_ name: String) -> CGImage? {
        let key = name as NSString
        if let image = images.object(forKey: key) { return image }
        guard let url = Bundle.main.url(forResource: name, withExtension: "png", subdirectory: "ReadingCompanions"),
              let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return nil }
        images.setObject(image, forKey: key, cost: image.bytesPerRow * image.height)
        return image
    }

    func draw(in context: GraphicsContext, frame: CGRect) {
        guard frame.width > 12, frame.height > 12 else { return }
        let area = CompanionMascotLayout.fit(frame)
        var scene = context
        scene.translateBy(x: area.minX, y: area.minY)
        scene.scaleBy(x: area.width, y: area.height)
        let festivals = atmosphere.enabled ? atmosphere.festivals : []
        if character == .tree {
            for event in festivals where event.isCompanionOnly {
                drawCharm(event, in: CGRect(x: 0.70, y: 0.71, width: 0.19, height: 0.19), context: scene)
            }
            return
        }

        if festivals.contains(.midAutumn) {
            let moon = Path(ellipseIn: CGRect(x: 0.32, y: 0.11, width: 0.57, height: 0.57))
            scene.fill(moon, with: .color(color(0xEDCD7C, opacity: scheme == .dark ? 0.62 : 0.42)))
            scene.stroke(moon, with: .color(color(0xD3AE58, opacity: 0.55)), lineWidth: 0.009)
        }
        if festivals.isEmpty { drawAtmosphere(in: scene) }

        let wear = atmosphere.enabled ? atmosphere.solarTerm?.companionWear : nil
        let ground = CompanionMascotLayout.seasonalGroundFrame(stage: stage.petMilestone, role: character)
        let leftFestival = festivals.enumerated().contains { index, event in
            event != .midAutumn && event != .qixi && !(index.isMultiple(of: 2) != (character == .cat))
        }
        if character.isAnimal {
            drawAnimal(in: scene, wear: festivals.isEmpty ? wear : nil, scarf: festivals.contains(.christmas))
            if showMilestoneDetails {
                drawMilestoneDetails(in: scene, allowGroundProps: !leftFestival)
            }
        } else {
            CompanionBotanicalArtwork.draw(kind: character.rawValue, level: stage.rawValue,
                                             in: context, frame: area, fullColor: fullColor, scheme: scheme)
        }

        if festivals.isEmpty, let wear {
            if !character.isAnimal && wear.shape == .wheat {
                drawGrain(wear, ground: ground, in: scene)
            } else if !character.isAnimal && wear.shape == .flake {
                drawFrost(wear, in: scene)
            } else {
                drawSeasonalGround(wear, frame: ground, context: scene)
            }
        }
        // Place overlapping lunar and Gregorian celebrations on opposite
        // banks of the same ground line. Never replace the growth stage.
        for (index, event) in festivals.enumerated() where event != .midAutumn {
            let side: CGFloat = character.isAnimal ? 0.23 : 0.22
            let right = index.isMultiple(of: 2) != (character == .cat)
            let x = right ? ground.midX : 1 - ground.midX
            let y = character.isAnimal ? CompanionMascotLayout.pawLine : 0.91
            var bounds = CGRect(x: x - side / 2, y: y - side * 0.80, width: side, height: side)
            if event == .springFestival && character == .plum && stage.rawValue >= 4 {
                // Follow the right-hand flowering twig through the last three stages.
                let scale: CGFloat = [0.83, 0.93, 1][stage.rawValue - 4]
                bounds = CGRect(x: 0.5 + 0.135 * scale, y: 0.91 - 0.265 * scale,
                                width: 0.22 * scale, height: 0.26 * scale)
            } else if event == .qixi {
                // Twin stars immediately above the flower spike or an ear.
                let y: CGFloat = character.isAnimal ? 0.18 : [0.63, 0.56, 0.35, 0.29, 0.22, 0.18, 0.15][stage.rawValue]
                bounds = CGRect(x: 0.72, y: y - 0.08, width: 0.16, height: 0.16)
            }
            drawCharm(event, in: bounds, context: scene)
        }
    }

    private func drawAnimal(in scene: GraphicsContext, wear: CompanionSeasonalWear?, scarf: Bool) {
        guard let pose = CompanionMascotLayout.animalAnchors(character) else { return }
        let frame = CompanionMascotLayout.imageFrame(stage: stage.petMilestone)
        var ctx = scene
        ctx.translateBy(x: frame.minX, y: frame.minY)
        ctx.scaleBy(x: frame.width, y: frame.height)
        let y = CompanionMascotLayout.pawLine
        let earth = Path(ellipseIn: CGRect(x: 0.08, y: y - 0.020, width: 0.84, height: 0.036))
        ctx.fill(earth, with: .color(color(0x978872, opacity: 0.18)))
        var line = Path()
        line.move(to: CGPoint(x: 0.07, y: y))
        line.addQuadCurve(to: CGPoint(x: 0.93, y: y), control: CGPoint(x: 0.5, y: y - 0.013))
        ctx.stroke(line, with: .color(color(0x867E64, opacity: 0.65)), lineWidth: 0.005)
        if showMilestoneDetails && (stage == .seed || stage == .sprout) {
            drawNestCushion(at: y, in: ctx)
        }

        // A slight tilt at first sight, and then a straighter, taller stance.
        let tilt: Double = stage == .seed ? -2.5 : stage == .sprout ? 1.8 : 0
        ctx.translateBy(x: 0.5, y: y)
        ctx.rotate(by: .degrees(tilt))
        ctx.translateBy(x: -0.5, y: -y)
        let portrait = appearance.flatMap { character.appearances.contains($0) ? Self.image($0.rawValue) : nil }
        guard let image = portrait ?? Self.image(character.rawValue) else {
            fallback(in: ctx)
            return
        }
        ctx.drawLayer { layer in
            if !fullColor { layer.addFilter(.saturation(0)) }
            if scheme == .dark && (appearance == .labrador || appearance == .collie || appearance == .tuxedo
                || (character == .cat && (appearance == nil || appearance == .gray))) {
                layer.addFilter(.brightness(0.12))
            }
            layer.draw(Image(decorative: image, scale: 1), in: CGRect(x: 0, y: 0, width: 1, height: 1))
        }
        if scarf || wear?.shape == .knit {
            let tint = scarf ? 0xAD5945 : wear?.tint ?? 0x9B6F62
            let neck = pose.neck
            let right = CGPoint(x: neck.x + pose.span * 0.46, y: neck.y - 0.018)
            var wrap = Path()
            wrap.move(to: CGPoint(x: neck.x - pose.span * 0.46, y: right.y))
            wrap.addQuadCurve(to: right, control: CGPoint(x: neck.x, y: neck.y + 0.067))
            wrap.move(to: CGPoint(x: neck.x + 0.05, y: neck.y + 0.019))
            wrap.addQuadCurve(to: CGPoint(x: neck.x + 0.097, y: neck.y + 0.14),
                              control: CGPoint(x: neck.x + 0.10, y: neck.y + 0.06))
            ctx.stroke(wrap, with: .color(color(tint)), style: StrokeStyle(lineWidth: 0.049, lineCap: .round))
        } else {
            if showMilestoneDetails && character == .cat && stage.rawValue >= KkTreeStage.sapling.rawValue {
                drawMilestoneCollar(at: pose.neck, span: pose.span, in: ctx)
            }
            if let wear {
                attachSeasonal(wear, at: pose.ear, in: ctx)
            }
        }
    }

    private func drawNestCushion(at y: CGFloat, in ctx: GraphicsContext) {
        let cushion = Path(ellipseIn: CGRect(x: 0.10, y: y - 0.045, width: 0.80, height: 0.095))
        ctx.fill(cushion, with: .linearGradient(
            Gradient(colors: [color(0xEFE3CC, opacity: scheme == .dark ? 0.55 : 0.85),
                              color(0xD6C2A3, opacity: scheme == .dark ? 0.48 : 0.78)]),
            startPoint: CGPoint(x: 0.5, y: y - 0.045), endPoint: CGPoint(x: 0.5, y: y + 0.050)))
        let inner = Path(ellipseIn: CGRect(x: 0.17, y: y - 0.028, width: 0.66, height: 0.054))
        ctx.stroke(inner, with: .color(color(0xB89F7B, opacity: 0.42)),
                   style: StrokeStyle(lineWidth: 0.008, dash: [0.022, 0.018]))
    }

    private func drawMilestoneCollar(at neck: CGPoint, span: CGFloat, in ctx: GraphicsContext) {
        let milestone = stage.petMilestone
        let isScholar = milestone == .graduate
        let isStarred = milestone == .star || milestone == .spectacles || isScholar
        let primary = isScholar ? 0x4E6178 : isStarred ? 0xB86250 : 0x6E8B63
        let shade = isScholar ? 0x38485C : isStarred ? 0x94483A : 0x55704C
        let centerX: CGFloat = 0.458
        let center = CGPoint(x: centerX, y: neck.y + 0.024)

        // Soft ribbon collar strap hugging the cat's slender neck
        let bandY = neck.y - 0.004
        var band = Path()
        band.move(to: CGPoint(x: centerX - span * 0.34, y: bandY))
        band.addQuadCurve(to: CGPoint(x: centerX + span * 0.34, y: bandY),
                          control: CGPoint(x: center.x, y: center.y + 0.012))
        ctx.stroke(band, with: .color(color(shade, opacity: 0.88)),
                   style: StrokeStyle(lineWidth: 0.018, lineCap: .round))

        // Neat storybook bow loops
        let loopW = span * 0.24
        let loopH: CGFloat = 0.034
        for side in [-1.0, 1.0] {
            let s = CGFloat(side)
            let loop = Path { p in
                p.move(to: center)
                p.addCurve(to: CGPoint(x: center.x + s * loopW, y: center.y - loopH * 0.15),
                           control1: CGPoint(x: center.x + s * loopW * 0.42, y: center.y - loopH * 0.85),
                           control2: CGPoint(x: center.x + s * loopW * 1.05, y: center.y - loopH * 0.72))
                p.addCurve(to: center,
                           control1: CGPoint(x: center.x + s * loopW * 0.98, y: center.y + loopH * 0.72),
                           control2: CGPoint(x: center.x + s * loopW * 0.42, y: center.y + loopH * 0.52))
                p.closeSubpath()
            }
            ctx.fill(loop, with: .linearGradient(
                Gradient(colors: [color(primary), color(shade)]),
                startPoint: CGPoint(x: center.x, y: center.y - loopH),
                endPoint: CGPoint(x: center.x + s * loopW, y: center.y + loopH)))
        }

        // Center knot or golden reading star charm
        if isStarred {
            star(center: CGPoint(x: center.x, y: center.y + 0.003), radius: 0.023, color: color(0xF0C565), in: ctx)
            ctx.fill(Path(ellipseIn: CGRect(x: center.x - 0.006, y: center.y - 0.003, width: 0.012, height: 0.012)),
                     with: .color(color(0xFFF1C6)))
        } else {
            ctx.fill(Path(ellipseIn: CGRect(x: center.x - 0.013, y: center.y - 0.013, width: 0.026, height: 0.026)),
                     with: .color(color(primary)))
        }
    }

    private func drawMilestoneDetails(in scene: GraphicsContext, allowGroundProps: Bool) {
        let milestone = stage.petMilestone
        if milestone == .star || milestone == .graduate {
            let glow = color(0xE8B955, opacity: scheme == .dark ? 0.85 : 0.78)
            star(center: CGPoint(x: 0.16, y: 0.25), radius: milestone == .graduate ? 0.028 : 0.024, color: glow, in: scene)
            star(center: CGPoint(x: 0.22, y: 0.19), radius: 0.014, color: glow.opacity(0.75), in: scene)
        }
        guard allowGroundProps, milestone != .nest else { return }
        let frame = CompanionMascotLayout.milestoneGroundFrame(stage: milestone)
        var ctx = scene
        ctx.translateBy(x: frame.minX, y: frame.minY)
        ctx.scaleBy(x: frame.width / 100, y: frame.height / 100)

        func fillRect(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ radius: CGFloat, _ light: Int, _ shade: Int) {
            let p = Path(roundedRect: CGRect(x: x, y: y, width: w, height: h), cornerRadius: radius)
            ctx.fill(p, with: .linearGradient(Gradient(colors: [color(light), color(shade)]),
                                              startPoint: CGPoint(x: x, y: y), endPoint: CGPoint(x: x + w, y: y + h)))
        }
        func drawClosedBook(y: CGFloat, width: CGFloat, height: CGFloat, cover: Int, spine: Int, offsetX: CGFloat = 0) {
            let x = 50 - width / 2 + offsetX
            fillRect(x, y, width, height, 4.5, cover, spine)
            // Cream paper pages peeking along the front edge
            fillRect(x + 8, y + height * 0.26, width - 13, height * 0.48, 2.0, 0xFAF3E2, 0xE5D9BF)
            ctx.fill(Path(roundedRect: CGRect(x: x + 2, y: y + 2, width: 6, height: height - 4), cornerRadius: 2),
                     with: .color(color(spine)))
        }

        // Ground contact shadow
        let shadow = Path(ellipseIn: CGRect(x: 10, y: 74, width: 80, height: 15))
        ctx.fill(shadow, with: .radialGradient(Gradient(colors: [color(0x5E4B3E, opacity: 0.24), .clear]),
                                               center: CGPoint(x: 50, y: 81), startRadius: 1, endRadius: 40))

        switch milestone {
        case .nest: break
        case .peek:
            drawClosedBook(y: 66, width: 62, height: 16, cover: 0x7E9C6B, spine: 0x5A764A)
            // Small terracotta bookmark ribbon peeking out
            let ribbon = Path { p in
                p.move(to: CGPoint(x: 61, y: 74))
                p.addLine(to: CGPoint(x: 68, y: 74))
                p.addLine(to: CGPoint(x: 68, y: 86))
                p.addLine(to: CGPoint(x: 64.5, y: 82.5))
                p.addLine(to: CGPoint(x: 61, y: 86))
                p.closeSubpath()
            }
            ctx.fill(ribbon, with: .color(color(0xC96652)))
        case .sprout, .bow:
            let lift: CGFloat = milestone == .bow ? 13 : 0
            if milestone == .bow {
                drawClosedBook(y: 67, width: 70, height: 15, cover: 0x799667, spine: 0x577248, offsetX: -1)
            }
            // Open storybook resting beside the paws (or atop a hardcover at stage 3)
            fillRect(12, 65 - lift, 76, 17, 4, 0xB86652, 0x8F4738)
            let leftPage = Path { p in
                p.move(to: CGPoint(x: 50, y: 69 - lift))
                p.addQuadCurve(to: CGPoint(x: 16, y: 67 - lift), control: CGPoint(x: 33, y: 58 - lift))
                p.addLine(to: CGPoint(x: 16, y: 78 - lift))
                p.addQuadCurve(to: CGPoint(x: 50, y: 80 - lift), control: CGPoint(x: 33, y: 72 - lift))
                p.closeSubpath()
            }
            let rightPage = Path { p in
                p.move(to: CGPoint(x: 50, y: 69 - lift))
                p.addQuadCurve(to: CGPoint(x: 84, y: 67 - lift), control: CGPoint(x: 67, y: 58 - lift))
                p.addLine(to: CGPoint(x: 84, y: 78 - lift))
                p.addQuadCurve(to: CGPoint(x: 50, y: 80 - lift), control: CGPoint(x: 67, y: 72 - lift))
                p.closeSubpath()
            }
            ctx.fill(leftPage, with: .color(color(0xFBF4E4)))
            ctx.fill(rightPage, with: .color(color(0xF3E9D2)))
            ctx.stroke(Path { p in p.move(to: CGPoint(x: 50, y: 68 - lift)); p.addLine(to: CGPoint(x: 50, y: 80 - lift)) },
                       with: .color(color(0xBDA98B)), lineWidth: 2)
            for row in [0, 1] {
                let yOff = CGFloat(row) * 4.5
                var ink = Path()
                ink.move(to: CGPoint(x: 23, y: 68 - lift + yOff))
                ink.addLine(to: CGPoint(x: 42, y: 70 - lift + yOff))
                ink.move(to: CGPoint(x: 58, y: 70 - lift + yOff))
                ink.addLine(to: CGPoint(x: 76, y: 68 - lift + yOff))
                ctx.stroke(ink, with: .color(color(0x9E8D76, opacity: 0.65)), style: StrokeStyle(lineWidth: 1.8, lineCap: .round))
            }
        case .star:
            drawClosedBook(y: 66, width: 70, height: 16, cover: 0x799667, spine: 0x577248, offsetX: -1)
            drawClosedBook(y: 52, width: 62, height: 15, cover: 0xDFAC58, spine: 0xB88233, offsetX: 3)
        case .spectacles:
            drawClosedBook(y: 67, width: 72, height: 15, cover: 0x5B738A, spine: 0x41566B, offsetX: -1)
            drawClosedBook(y: 53, width: 66, height: 15, cover: 0x799667, spine: 0x577248, offsetX: 2)
            drawClosedBook(y: 40, width: 58, height: 14, cover: 0xC66B56, spine: 0x9E4B3B, offsetX: -2)
            // Delicate golden reading glasses resting neatly on top of the stack
            let gold = color(0xD8A243)
            let lensFill = color(0xFFFDF5, opacity: 0.35)
            for cx in [37.0, 61.0] {
                let lens = Path(ellipseIn: CGRect(x: cx - 10, y: 27, width: 20, height: 13))
                ctx.fill(lens, with: .color(lensFill))
                ctx.stroke(lens, with: .color(gold), lineWidth: 2.6)
            }
            var bridge = Path()
            bridge.move(to: CGPoint(x: 47, y: 33))
            bridge.addQuadCurve(to: CGPoint(x: 51, y: 33), control: CGPoint(x: 49, y: 29.5))
            bridge.move(to: CGPoint(x: 27, y: 32))
            bridge.addLine(to: CGPoint(x: 21, y: 38))
            bridge.move(to: CGPoint(x: 71, y: 32))
            bridge.addLine(to: CGPoint(x: 77, y: 38))
            ctx.stroke(bridge, with: .color(gold), style: StrokeStyle(lineWidth: 2.4, lineCap: .round))
        case .graduate:
            drawClosedBook(y: 67, width: 72, height: 15, cover: 0x5B738A, spine: 0x41566B, offsetX: -1)
            drawClosedBook(y: 53, width: 66, height: 15, cover: 0x799667, spine: 0x577248, offsetX: 2)
            drawClosedBook(y: 40, width: 58, height: 14, cover: 0xC66B56, spine: 0x9E4B3B, offsetX: -1)
            // Miniature scholar mortarboard resting on the books with a golden tassel
            let capBase = Path(roundedRect: CGRect(x: 34, y: 28, width: 32, height: 13), cornerRadius: 4)
            ctx.fill(capBase, with: .linearGradient(Gradient(colors: [color(0x46556B), color(0x2F3B4D)]),
                                                    startPoint: CGPoint(x: 34, y: 28), endPoint: CGPoint(x: 66, y: 41)))
            let board = Path { p in
                p.move(to: CGPoint(x: 50, y: 16))
                p.addLine(to: CGPoint(x: 80, y: 26))
                p.addLine(to: CGPoint(x: 50, y: 34))
                p.addLine(to: CGPoint(x: 20, y: 26))
                p.closeSubpath()
            }
            ctx.fill(board, with: .linearGradient(Gradient(colors: [color(0x556780), color(0x364357)]),
                                                  startPoint: CGPoint(x: 50, y: 16), endPoint: CGPoint(x: 50, y: 34)))
            var tassel = Path()
            tassel.move(to: CGPoint(x: 50, y: 25))
            tassel.addQuadCurve(to: CGPoint(x: 75, y: 31), control: CGPoint(x: 65, y: 24))
            tassel.addLine(to: CGPoint(x: 75, y: 46))
            ctx.stroke(tassel, with: .color(color(0xEBB954)), style: StrokeStyle(lineWidth: 2.5, lineCap: .round))
            ctx.fill(Path(ellipseIn: CGRect(x: 47.5, y: 22.5, width: 5, height: 5)), with: .color(color(0xF6D37B)))
            ctx.fill(Path(ellipseIn: CGRect(x: 72, y: 44, width: 6, height: 8)), with: .color(color(0xEBB954)))
        }
    }

    private func drawGrain(_ wear: CompanionSeasonalWear, ground: CGRect, in ctx: GraphicsContext) {
        for (x, direction) in [(ground.midX, CGFloat(1)), (1 - ground.midX, CGFloat(-1))] {
            for stalk in 0..<2 {
                var stem = ctx
                stem.translateBy(x: x + CGFloat(stalk) * 0.054 * direction, y: 0.91)
                stem.rotate(by: .degrees((stalk == 0 ? 11 : 23) * Double(direction)))
                let h: CGFloat = stalk == 0 ? 0.175 : 0.125
                var line = Path()
                line.move(to: .zero)
                line.addLine(to: CGPoint(x: 0, y: -h))
                stem.stroke(line, with: .color(color(wear.tint)), lineWidth: 0.005)
                for i in 0..<(wear.detail + 3) {
                    let sign: CGFloat = i.isMultiple(of: 2) ? 1 : -1
                    var kernel = stem
                    kernel.translateBy(x: 0, y: -h + CGFloat(i) * 0.012)
                    kernel.rotate(by: .degrees(38 * Double(sign)))
                    kernel.fill(Path(ellipseIn: CGRect(x: -0.008, y: -0.036, width: 0.016, height: 0.038)),
                                with: .color(color(wear.tint)))
                }
            }
        }
    }

    private func drawFrost(_ wear: CompanionSeasonalWear, in ctx: GraphicsContext) {
        for i in 0..<(wear.detail * 4) {
            let x = 0.19 + CGFloat((i * 19) % 43) / 70
            let y = 0.90 - CGFloat((i * 7) % 11) * 0.009
            let r: CGFloat = i.isMultiple(of: 3) ? 0.009 : 0.005
            ctx.fill(Path(ellipseIn: CGRect(x: x, y: y, width: 2 * r, height: r)),
                     with: .color(color(wear.tint, opacity: 0.68)))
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
            .cat: "cat.fill", .dog: "dog.fill", .fox: "pawprint.fill"
        ]
        let text = Text(Image(systemName: names[character] ?? "tree.fill"))
            .font(.system(size: 64)).foregroundColor(color(0x9DAF82))
        var scaled = ctx
        scaled.scaleBy(x: 0.011, y: 0.011)
        scaled.draw(scaled.resolve(text), at: CGPoint(x: 45, y: 47), anchor: .center)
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

    /// A small prop grouping rests near the feet instead of floating in a
    /// corner. Its own contact shadow keeps it visually tied to the portrait.
    private func drawSeasonalGround(_ wear: CompanionSeasonalWear, frame: CGRect, context: GraphicsContext) {
        var ctx = context
        ctx.translateBy(x: frame.minX, y: frame.minY)
        ctx.scaleBy(x: frame.width / 100, y: frame.height / 100)
        func fill(_ p: Path, _ light: Int, _ shade: Int, _ from: CGPoint, _ to: CGPoint) {
            ctx.fill(p, with: .linearGradient(Gradient(colors: [color(light), color(shade)]),
                                            startPoint: from, endPoint: to))
        }
        func oval(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ light: Int, _ shade: Int) {
            let path = Path(ellipseIn: CGRect(x: x, y: y, width: w, height: h))
            fill(path, light, shade, CGPoint(x: x + w * 0.25, y: y), CGPoint(x: x + w * 0.65, y: y + h))
        }
        func leaf(from: CGPoint, to: CGPoint, _ tint: Int, _ shade: Int) {
            let dx = to.x - from.x, dy = to.y - from.y
            let p = Path { p in
                p.move(to: from)
                p.addQuadCurve(to: to, control: CGPoint(x: from.x + dx * 0.48 - dy * 0.47, y: from.y + dy * 0.48 + dx * 0.47))
                p.addQuadCurve(to: from, control: CGPoint(x: from.x + dx * 0.51 + dy * 0.38, y: from.y + dy * 0.51 - dx * 0.38))
                p.closeSubpath()
            }
            fill(p, tint, shade, to, from)
            let vein = Path { p in
                p.move(to: from)
                p.addQuadCurve(to: CGPoint(x: from.x + dx * 0.7, y: from.y + dy * 0.7),
                               control: CGPoint(x: from.x + 0.5 * dx, y: from.y + 0.35 * dy))
            }
            ctx.stroke(vein, with: .color(color(0xFFF4D8, opacity: 0.64)),
                       style: StrokeStyle(lineWidth: 2, lineCap: .round))
        }
        func flower(_ x: CGFloat, _ y: CGFloat, _ r: CGFloat, _ tone: Int) {
            for i in 0..<5 {
                let a = Double(i) * 2 * .pi / 5
                let px = x + cos(a) * r * 0.64
                let py = y + sin(a) * r * 0.64
                oval(px - r * 0.47, py - r * 0.47, r * 0.94, r * 0.94, 0xFFF0D5, tone)
            }
            oval(x - r * 0.33, y - r * 0.33, r * 0.66, r * 0.66, 0xFFE7A0, 0xD49246)
        }
        let shadow = Path(ellipseIn: CGRect(x: 11, y: 71, width: 79, height: 18))
        ctx.fill(shadow, with: .radialGradient(Gradient(colors: [color(0x674C4E, opacity: 0.23), .clear]),
                 center: CGPoint(x: 49, y: 80), startRadius: 1, endRadius: 37))
        switch wear.shape {
        case .knit, .flake:
            oval(19, 63, 58, 17, 0xFBF7EE, 0xCCD7E3)
            oval(29, 47, 32, 29, 0xFFFDF4, 0xBCCFE1)
            oval(52, 58, 28, 18, 0xFFFDF5, wear.tint)
            if wear.shape == .knit {
                leaf(from: CGPoint(x: 67, y: 76), to: CGPoint(x: 82, y: 48), 0xB0BB84, 0x738A65)
                oval(70, 48, 9, 9, 0xF7B2A7, 0xD77873)
            } else {
                oval(35, 48, 11, 7, 0xFFFFFF, 0xEEF4F8)
            }
        case .drops:
            oval(14, 63, 74, 21, 0xD9ECEF, wear.tint)
            oval(23, 65, 33, 5, 0xF6FFFB, 0xB1DAE2)
            oval(51, 74, 21, 3, 0xEBF7F7, 0xA1C8D5)
            leaf(from: CGPoint(x: 60, y: 70), to: CGPoint(x: 87, y: 46), 0xB6C88B, 0x668A69)
            if wear.detail > 1 { oval(70, 53, 11, 8, 0xF6FDFF, 0x97CAD6) }
        case .leaves, .wheat:
            let autumn = wear.shape == .leaves && [0xBC9A54, 0xCF9659, 0xC67453].contains(wear.tint)
            let light = wear.shape == .wheat ? 0xF3D392 : autumn ? 0xE7AE69 : 0xC6DB91
            leaf(from: CGPoint(x: 46, y: 79), to: CGPoint(x: 18, y: autumn ? 64 : 52), light, wear.tint)
            leaf(from: CGPoint(x: 51, y: 78), to: CGPoint(x: 83, y: autumn ? 72 : 48), light, wear.tint)
            if wear.detail > 2 {
                leaf(from: CGPoint(x: 49, y: 76), to: CGPoint(x: 59, y: autumn ? 52 : 34), 0xF1C17E, wear.tint)
            } else if !autumn {
                oval(36, 58, 13, 11, 0xFFE5C8, 0xE58E98)
            }
        case .sun, .flower, .beetle:
            leaf(from: CGPoint(x: 50, y: 78), to: CGPoint(x: 24, y: 55), 0xC1D797, 0x75976B)
            leaf(from: CGPoint(x: 58, y: 77), to: CGPoint(x: 81, y: 55), 0xC9DAA0, 0x769D73)
            flower(48, 56, wear.shape == .sun ? 18 : 15, wear.tint)
            flower(69, 70, 10, wear.shape == .sun ? 0xF0BD60 : 0xE89CA3)
            if wear.shape == .beetle { oval(25, 53, 10, 8, 0xF6B19D, 0xAC5E57) }
        }
    }

    private func attachSeasonal(_ wear: CompanionSeasonalWear, at ear: CGPoint, in context: GraphicsContext) {
        var ctx = context
        ctx.translateBy(x: ear.x, y: ear.y)
        ctx.rotate(by: .degrees(-12))
        ctx.scaleBy(x: 0.00148, y: 0.00148)
        ctx.translateBy(x: -50, y: -50)
        let tint = color(wear.tint)
        let highlight = color(0xFFF0DA)
        let edge = color(0x59485D, opacity: 0.26)
        func oval(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ pigment: Color) {
            let p = Path(ellipseIn: CGRect(x: x, y: y, width: w, height: h))
            ctx.fill(p, with: .color(pigment))
        }
        func puff(_ p: Path, _ pigment: Color, from start: CGPoint, to end: CGPoint) {
            ctx.fill(p, with: .color(pigment))
            ctx.fill(p, with: .linearGradient(
                Gradient(stops: [.init(color: highlight.opacity(0.54), location: 0),
                                 .init(color: .clear, location: 0.48),
                                 .init(color: color(0x614355, opacity: 0.32), location: 1)]),
                startPoint: start, endPoint: end))
            ctx.stroke(p, with: .color(edge), style: StrokeStyle(lineWidth: 1.4, lineCap: .round, lineJoin: .round))
        }
        func stroke(_ a: CGPoint, _ b: CGPoint, _ pigment: Color, _ width: CGFloat) {
            let path = Path { p in p.move(to: a); p.addLine(to: b) }
            ctx.stroke(path, with: .color(pigment), style: StrokeStyle(lineWidth: width, lineCap: .round))
        }
        func point(_ angle: Double, _ radius: CGFloat) -> CGPoint {
            let radians = CGFloat(angle)
            return CGPoint(x: 50 + cos(radians) * radius, y: 50 + sin(radians) * radius)
        }
        switch wear.shape {
        case .knit: break // Sized to the neck, never the ear.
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
                puff(drop, tint, from: CGPoint(x: c.x - rx, y: c.y - rx),
                     to: CGPoint(x: c.x + rx, y: c.y + rx))
                oval(c.x - 0.43 * rx, c.y - 0.03 * rx, 0.4 * rx, 0.34 * rx, highlight)
            }
        case .flower:
            for i in 0..<wear.detail {
                let p = point(Double(i) * 2 * .pi / Double(wear.detail) - .pi / 2, 16)
                let petal = Path(ellipseIn: CGRect(x: p.x - 13, y: p.y - 13, width: 26, height: 26))
                puff(petal, tint, from: CGPoint(x: p.x - 7, y: p.y - 9), to: CGPoint(x: p.x + 7, y: p.y + 11))
                oval(p.x - 7, p.y - 8, 8, 5, highlight.opacity(0.62))
            }
            oval(41, 41, 18, 18, color(0xDDA24F))
            oval(44, 44, 6, 5, highlight)
        case .beetle:
            let shell = color(0x704455)
            oval(38, 21, 24, 20, shell)
            puff(Path(ellipseIn: CGRect(x: 26, y: 34, width: 48, height: 42)), tint,
                 from: CGPoint(x: 35, y: 34), to: CGPoint(x: 68, y: 75))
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
                puff(foil, tint, from: tip, to: pin)
                stroke(pin, CGPoint(x: (pin.x + tip.x) / 2, y: (pin.y + tip.y) / 2), highlight.opacity(0.63), 2)
            }
            if isWheat { oval(60, 20, 12, 19, tint) }
        }
    }

    /// Small vector decorations in the subject's coordinate system.
    private func drawCharm(_ part: KkTreeFestival, in bounds: CGRect, context: GraphicsContext) {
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
        func line(_ x: CGFloat, _ y: CGFloat, _ u: CGFloat, _ v: CGFloat, _ hue: Int, _ width: CGFloat = 3) {
            var p = Path()
            p.move(to: CGPoint(x: x, y: y))
            p.addLine(to: CGPoint(x: u, y: v))
            ctx.stroke(p, with: .color(color(hue)), style: StrokeStyle(lineWidth: width, lineCap: .round))
        }
        func loop(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ hue: Int) {
            ctx.stroke(Path(ellipseIn: CGRect(x: x, y: y, width: w, height: h)),
                       with: .color(color(hue)), lineWidth: 4)
        }
        let red = 0xB34B39
        let gold = 0xCE9642
        switch part {
        case .none, .midAutumn: break // The moon is behind the subject.
        case .springFestival:
            line(50, 0, 50, 57, red)
            for (x, y) in [(23.0, 32.0), (49.0, 32.0), (36.0, 20.0), (36.0, 44.0)] {
                loop(x, y, 26, 18, red)
            }
            oval(41, 32, 18, 18, red, 0x94372E)
            for i in -2...2 { line(49, 58, 49 + CGFloat(i) * 5, 82, red) }
            oval(43, 56, 12, 9, 0xFBD886, gold)
        case .lanternFestival, .nationalDay:
            line(50, 10, 50, 82, gold, 6)
            oval(16, 21, 68, 50, 0xEC7B58, red)
            loop(34, 22, 32, 49, gold)
            if part == .nationalDay { star(center: CGPoint(x: 50, y: 46), radius: 14, color: color(0xFFE494), in: ctx) }
        case .newYear:
            for i in 0..<10 {
                let angle = Double(i) * .pi / 5
                let dx = cos(angle), dy = sin(angle)
                line(50 + 13 * dx, 45 + 13 * dy, 50 + 36 * dx, 45 + 36 * dy, i.isMultiple(of: 2) ? red : gold, 5)
            }
            oval(42, 37, 16, 16, 0xFFE9AF, gold)
        case .dragonBoat:
            let rice = Path { p in
                p.move(to: CGPoint(x: 11, y: 72))
                p.addQuadCurve(to: CGPoint(x: 49, y: 13), control: CGPoint(x: 21, y: 46))
                p.addQuadCurve(to: CGPoint(x: 92, y: 72), control: CGPoint(x: 78, y: 41))
                p.addQuadCurve(to: CGPoint(x: 11, y: 72), control: CGPoint(x: 50, y: 86))
            }
            fill(rice, 0x98AC5E, 0x44582E)
            line(19, 66, 62, 34, 0x597237)
            line(47, 49, 77, 72, 0xA4B06E)
            line(27, 45, 76, 47, 0xE8B375, 5)
            loop(29, 35, 20, 13, red)
            loop(50, 34, 20, 13, red)
            line(49, 48, 42, 68, red, 4)
        case .qixi:
            for (x, y, radius) in [(31.0, 64.0, 15.0), (70.0, 36.0, 24.0)] {
                let points = (0..<8).map { i -> CGPoint in
                    let angle = Double(i) * .pi / 4
                    let r = i.isMultiple(of: 2) ? radius : radius * 0.3
                    return CGPoint(x: x + 0.75 * r * cos(angle), y: y + r * sin(angle))
                }
                fill(polygon(points), 0xF6CA69, gold)
            }
        case .doubleNinth:
            for (x, y, scale) in [(13.0, 76.0, 1.0), (63.0, 79.0, 0.64)] {
                let leaf = [(0, 0), (6, -15), (0, -21), (18, -23), (17, -34), (31, -27),
                            (44, -31), (40, -17), (48, -14), (33, -9), (31, -2), (22, -6)]
                fill(polygon(leaf.map { CGPoint(x: x + Double($0.0) * scale, y: y + Double($0.1) * scale) }),
                     0xEDB566, 0xB57740)
                line(x, y, x + 48 * scale, y - 32 * scale, 0x9F663B, 2)
            }
        case .christmas:
            line(10, 80, 90, 25, 0x635946, 4)
            for i in 0..<5 {
                let x = 20.0 + Double(i) * 14, y = 74.0 - Double(i) * 10
                line(x, y, x - 6, y - 16, 0x456F58, 5)
                line(x, y, x + 15, y + 7, 0x597760, 5)
            }
            oval(42, 48, 11, 11, 0xDB8072, red)
            oval(51, 41, 10, 10, 0xE9785B, red)
        case .halloween:
            line(50, 34, 56, 12, 0x685536, 7)
            oval(12, 28, 76, 53, 0xED9A47, 0xBD662E)
            oval(31, 27, 38, 55, 0xF6B85C, 0xD87931)
            for x in [36.0, 64.0] {
                fill(polygon([CGPoint(x: x, y: 41), CGPoint(x: x - 6, y: 52), CGPoint(x: x + 6, y: 52)]),
                     0xFFF0B6, 0xFFE289)
            }
            var smile = Path()
            smile.move(to: CGPoint(x: 34, y: 60))
            smile.addQuadCurve(to: CGPoint(x: 66, y: 60), control: CGPoint(x: 50, y: 78))
            ctx.stroke(smile, with: .color(color(0xFFE8A0)), lineWidth: 4)
        case .arborDay, .qingming:
            line(51, 80, 51, 38, 0x718665, 4)
            for sign in [-1.0, 1.0] {
                let origin = CGPoint(x: 51, y: sign < 0 ? 44 : 63)
                let tip = CGPoint(x: 51 + 32 * sign, y: part == .qingming ? 72 : origin.y - 23)
                var leaf = Path()
                leaf.move(to: origin)
                leaf.addQuadCurve(to: tip, control: CGPoint(x: 51 + 25 * sign, y: origin.y - 26))
                leaf.addQuadCurve(to: origin, control: CGPoint(x: 51 + 20 * sign, y: origin.y + 8))
                fill(leaf, 0xABBC70, 0x62875B)
            }
        case .valentinesDay:
            oval(18, 27, 36, 36, 0xED9A96, 0xB65D68)
            oval(45, 27, 36, 36, 0xED9A96, 0xB65D68)
            fill(polygon([CGPoint(x: 22, y: 56), CGPoint(x: 77, y: 56), CGPoint(x: 50, y: 81)]), 0xD57D80, 0xB65D68)
        case .independenceDay:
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
        case .thanksgiving:
            fill(polygon([CGPoint(x: 64, y: 31), CGPoint(x: 74, y: 17), CGPoint(x: 81, y: 34),
                          CGPoint(x: 89, y: 36), CGPoint(x: 79, y: 52), CGPoint(x: 62, y: 47)]), 0xE9A451, 0xBB5542)
            fill(Path(roundedRect: CGRect(x: 44, y: 22, width: 8, height: 18), cornerRadius: 4), 0x8F9B52, 0x5D743C)
            oval(14, 38, 43, 40, 0xFFB65F, 0xD46637)
            oval(38, 37, 39, 41, 0xF6A24B, 0xC55B34)
            oval(30, 34, 34, 47, 0xFFC371, 0xDC763D)
        case .easter:
            oval(13, 22, 39, 54, 0xD0C3F9, 0x9475B9)
            oval(47, 30, 39, 54, 0xC5E9AD, 0x6DA662)
            for (x, y) in [(23.0, 48.0), (57.0, 56.0)] {
                oval(x, y, 7, 7, 0xFFF6E2, 0xFFE2C0)
                oval(x + 12, y - 4, 7, 7, 0xFFF6E2, 0xFFE2C0)
            }
        case .memorialDay:
            for (x, y) in [(18.0, 32.0), (32.0, 19.0), (49.0, 23.0), (52.0, 42.0), (28.0, 47.0)] {
                oval(x, y, 32, 31, 0xEF8E83, 0xB74254)
            }
            oval(43, 39, 16, 16, 0x64444D, 0x372E3B)
        case .usLaborDay, .laborDay:
            fill(Path(roundedRect: CGRect(x: 37, y: 19, width: 27, height: 23), cornerRadius: 7), 0xE2B774, 0xAD694F)
            fill(Path(roundedRect: CGRect(x: 16, y: 32, width: 69, height: 43), cornerRadius: 11), 0xF6BA77, 0xB8794D)
            fill(Path(roundedRect: CGRect(x: 43, y: 47, width: 15, height: 12), cornerRadius: 3), 0xFFF1CC, 0xD8B675)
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

}
