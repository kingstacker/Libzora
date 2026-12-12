import CoreGraphics

struct NativeSelectionHandle: Decodable, Equatable {
    let x, y, dx, dy: Double
    var offscreen: Bool?
}

struct NativeSelectionBounds: Decodable, Equatable {
    let x: Double
    let y: Double
    let bottom: Double
    let viewportWidth: Double
    let viewportHeight: Double
    var start: NativeSelectionHandle?
    var end: NativeSelectionHandle?
    var inkRGB: Int?
    var blocksMarkup: Bool?

    // The ink surface can extend above the content safe area. Convert the
    // toolbar anchor into content coordinates without stretching its Y axis.
    func inContent(topOffset: CGFloat, height: CGFloat) -> Self {
        guard let start, let end else { return self }
        return Self(x: x, y: min(y, start.y + start.dy, end.y + end.dy) + topOffset - 16,
                    bottom: max(bottom, start.y + start.dy, end.y + end.dy) + topOffset + 16,
                    viewportWidth: viewportWidth, viewportHeight: height, start: start, end: end,
                    inkRGB: inkRGB, blocksMarkup: blocksMarkup)
    }
}

enum NativeSelectionToolbarLayout {
    static let height: CGFloat = 52
    static let paletteHeight: CGFloat = 40
    static func width(in size: CGSize) -> CGFloat { min(360, max(0, size.width - 16)) }

    static func position(bounds: NativeSelectionBounds?, in size: CGSize,
                         chromeVisible: Bool, speechVisible: Bool, bottomInset: CGFloat = 0) -> CGPoint {
        let width = width(in: size)
        let rect = barFrame(width: width, bounds: bounds, in: size,
                            chromeVisible: chromeVisible, speechVisible: speechVisible, bottomInset: bottomInset)
        return CGPoint(x: rect.midX, y: rect.midY)
    }

    static func palettePosition(bounds: NativeSelectionBounds?, in size: CGSize,
                                chromeVisible: Bool, speechVisible: Bool, bottomInset: CGFloat = 0) -> CGPoint {
        let width = width(in: size)
        let bar = barFrame(width: width, bounds: bounds, in: size,
                           chromeVisible: chromeVisible, speechVisible: speechVisible, bottomInset: bottomInset)
        let minTop: CGFloat = chromeVisible ? 76 : 8
        let guardBottom: CGFloat = (chromeVisible ? 160 : max(24, bottomInset)) + (speechVisible ? 70 : 0) + 8
        let maxTop = max(minTop, size.height - guardBottom - paletteHeight)

        let placedBelowSelection: Bool = {
            guard let bounds, bounds.viewportHeight > 0, bounds.y.isFinite else { return false }
            let scaleY = max(1, size.height - bottomInset) / bounds.viewportHeight
            return bar.midY >= CGFloat(bounds.y) * scaleY
        }()

        var top: CGFloat
        if placedBelowSelection {
            top = bar.maxY + 8
            if top > maxTop {
                top = max(minTop, bar.minY - 8 - paletteHeight)
            }
        } else {
            top = bar.minY - 8 - paletteHeight
            if top < minTop {
                let belowBar = bar.maxY + 8
                top = belowBar <= maxTop ? belowBar : minTop
            }
        }
        top = min(max(minTop, top), maxTop)
        return CGPoint(x: bar.midX, y: top + paletteHeight / 2)
    }

    private static func barFrame(width: CGFloat, bounds: NativeSelectionBounds?, in size: CGSize,
                                 chromeVisible: Bool, speechVisible: Bool, bottomInset: CGFloat) -> CGRect {
        let minTop: CGFloat = chromeVisible ? 76 : 8
        let guardBottom: CGFloat = (chromeVisible ? 160 : max(24, bottomInset)) + (speechVisible ? 70 : 0) + 8
        let maxTop = max(minTop, size.height - guardBottom - height)
        var left = (size.width - width) / 2
        var top = max(minTop, size.height / 2 - height - 10)
        if let bounds, bounds.viewportWidth > 0, bounds.viewportHeight > 0,
           bounds.x.isFinite, bounds.y.isFinite, bounds.bottom.isFinite,
           bounds.viewportWidth.isFinite, bounds.viewportHeight.isFinite {
            let scaleX = size.width / bounds.viewportWidth
            let scaleY = max(1, size.height - bottomInset) / bounds.viewportHeight
            // On phones where the 360pt bar spans nearly the full viewport width,
            // keep it horizontally centered so multi-line drags or initial word
            // selection never cause the pill to shift sideways after appearing.
            if size.width - width >= 80 {
                left = CGFloat(bounds.x) * scaleX
            }
            top = CGFloat(bounds.y) * scaleY - height - 10
            if top < minTop {
                let below = CGFloat(bounds.bottom) * scaleY + 10
                if below <= maxTop { top = below }
                else if bounds.start != nil {
                    // A full-screen selection leaves no outside room. Keep
                    // the toolbar away from both grips rather than covering one.
                    top = (minTop + maxTop) / 2
                } else { top = minTop }
            }
        }
        left = min(max(8, left), max(8, size.width - width - 8))
        top = min(max(minTop, top), maxTop)
        return CGRect(x: left, y: top, width: width, height: height)
    }
}
