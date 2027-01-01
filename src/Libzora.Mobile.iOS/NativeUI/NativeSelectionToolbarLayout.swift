import CoreGraphics
import Foundation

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

enum NativeSelectionLookup {
    case dictionary, translation

    // Inspect only a short prefix while dragging. Never change the actual selection.
    static func primary(for selection: String) -> Self {
        let sample = selection.prefix(65)
        guard sample.count <= 64 else { return .translation }
        let text = String(sample).trimmingCharacters(in: .whitespacesAndNewlines)
        if text.contains(where: { $0.isNewline || "。！？!?；;，,…".contains($0) })
            || text.last == "." { return .translation }
        let words = text.split(maxSplits: 3, whereSeparator: \.isWhitespace)
        if words.count > 3 { return .translation }
        // CJK phrases generally have no inter-word spaces. Count characters,
        // not UTF-16 code units, so supplementary ideographs count once.
        let cjkCount = text.filter { character in
            guard let scalar = character.unicodeScalars.first else { return false }
            switch scalar.value {
            case 0x3040...0x30ff, 0x3400...0x9fff, 0xac00...0xd7af, 0xf900...0xfaff, 0x20000...0x323af:
                return true
            default: return false
            }
        }.count
        return cjkCount > 8 ? .translation : .dictionary
    }
}

enum NativeSelectionToolbarLayout {
    static let height: CGFloat = 52
    static let paletteHeight: CGFloat = 40
    static let actionWidth: CGFloat = 44
    static func width(in size: CGSize) -> CGFloat { min(5 * actionWidth + 20, max(0, size.width - 16)) }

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
        // The seven-color palette is wider than the five-action bar.
        let inset = min(size.width / 2, 188)
        return CGPoint(x: min(max(inset, bar.midX), size.width - inset), y: top + paletteHeight / 2)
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
            // Keep the pill steady on phones while the selection grows or shrinks.
            if size.width >= 440 {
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
