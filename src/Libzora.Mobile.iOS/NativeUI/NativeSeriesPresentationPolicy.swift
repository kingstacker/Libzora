import Foundation

/// One timing boundary for the series panel, source badge and panel teardown.
/// Reduced motion keeps the crossfade but removes the scale excursion.
enum NativeSeriesPresentationPolicy {
    static func duration(reduceMotion: Bool) -> Double { reduceMotion ? 0.12 : 0.26 }
    /// The transparent press view covers the title and author as well as the
    /// artwork. Freeze the actual cover origin in the owning window and keep
    /// the label height outside the pivot, including for wrapped titles.
    static func volumePreviewFrame(card: CGRect, cover: CGRect?, width: CGFloat) -> CGRect {
        let artworkHeight = width * 1.45
        let origin = cover?.origin ?? card.origin
        return CGRect(origin: origin, size: CGSize(width: width, height: max(artworkHeight, card.height)))
    }

    static func volumePreviewAnchorY(frame: CGRect) -> CGFloat {
        guard frame.height > 0 else { return 0.5 }
        return min(0.5, frame.width * 1.45 / (2 * frame.height))
    }

    static func coverFrame(fromLeadingBadge badge: CGRect, width: CGFloat, height: CGFloat) -> CGRect {
        CGRect(x: badge.minX, y: badge.maxY - height, width: width, height: height)
    }

    static func badgeScale(expanded: Bool, reduceMotion: Bool) -> Double {
        expanded && !reduceMotion ? 0.92 : 1
    }
    static func panelScale(visible: Bool, reduceMotion: Bool) -> Double {
        visible || reduceMotion ? 1 : 0.78
    }

    /// Collapsed series stacks delete every volume in the series together;
    /// expanded single-volume tiles and ordinary shelf cards delete only the targeted book.
    static func deleteTargetBookIDs(bookId: String, isSeriesStack: Bool, seriesBookIds: [String]) -> [String] {
        if isSeriesStack, seriesBookIds.count > 1 {
            return seriesBookIds
        }
        return [bookId]
    }
}
