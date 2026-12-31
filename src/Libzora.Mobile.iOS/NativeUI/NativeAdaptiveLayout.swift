import Foundation
import CoreGraphics

/// Window-based geometry shared by the shelf, its cover prefetcher and reader.
/// No screen-size or orientation assumptions: iPad windows can resize without
/// changing the device's size class or rebuilding a navigation stack.
enum NativeAdaptiveLayout {
    static let pageInset: CGFloat = 24
    static let mastheadHeight: CGFloat = 44
    static let mastheadTopInset: CGFloat = 16
    static let readerMaxWidth: CGFloat = 840
    static let readerSpreadMaxWidth: CGFloat = 1240
    static let readerToolsMaxWidth: CGFloat = 720
    static let libraryFilterMaxWidth: CGFloat = 520
    static let libraryBatchBarMaxWidth: CGFloat = 520
    static let noteMaxWidth: CGFloat = 560

    struct Grid: Equatable {
        let columns: Int
        let itemWidth: CGFloat
        let spacing: CGFloat
    }

    static func bookGrid(pageWidth: CGFloat) -> Grid {
        let width = finiteWidth(pageWidth)
        // Preserve the phone's compact three-column shelf. Let covers grow
        // gradually on wider windows instead of dropping columns at a breakpoint.
        let minimum = min(132, max(88, (width - pageInset * 2) / 5))
        return grid(pageWidth: width, minimumItemWidth: minimum, spacing: 16)
    }

    static func collectionGrid(pageWidth: CGFloat) -> Grid {
        let width = finiteWidth(pageWidth)
        let minimum = min(164, max(124, (width - pageInset * 2) / 4))
        return grid(pageWidth: width, minimumItemWidth: minimum, spacing: 14)
    }

    private static func grid(pageWidth: CGFloat, minimumItemWidth: CGFloat, spacing: CGFloat) -> Grid {
        let available = max(1, pageWidth - pageInset * 2)
        let columns = max(1, Int((available + spacing) / (minimumItemWidth + spacing)))
        let itemWidth = max(1, (available - CGFloat(columns - 1) * spacing) / CGFloat(columns))
        return Grid(columns: columns, itemWidth: itemWidth, spacing: spacing)
    }

    /// Every page shares the shelf's window edges; only reader content and
    /// standalone overlays have independent width limits.
    static func pageWidth(viewportWidth: CGFloat) -> CGFloat { finiteWidth(viewportWidth) }

    static func cardInset(isTablet: Bool, isRegularWidth: Bool) -> CGFloat {
        isTablet || isRegularWidth ? pageInset : 16
    }

    /// The chart scrolls only when equal, contiguous targets no longer fit.
    static func chartBucketWidth(availableWidth: CGFloat, count: Int) -> CGFloat {
        max(44, finiteWidth(availableWidth) / CGFloat(max(1, count)))
    }

    static func dashboardColumns(pageWidth: CGFloat) -> Int {
        let available = max(1, finiteWidth(pageWidth) - pageInset * 2)
        // Keep all six cards in complete rows, allowing at least 150 pt per card.
        let capacity = max(1, Int((available + 10) / 160))
        return capacity >= 6 ? 6 : min(3, capacity)
    }

    static func readerWidth(viewportWidth: CGFloat, isPdf: Bool, isTwoPage: Bool = false) -> CGFloat {
        let width = finiteWidth(viewportWidth)
        // PDF zoom and page fitting still use the whole window.
        if isPdf { return width }
        return min(isTwoPage ? readerSpreadMaxWidth : readerMaxWidth, width)
    }

    /// The local reading column already excludes safe areas and any sidebar.
    /// Media sizing and placement share the same body edges, so a full-width
    /// preview cannot drift toward the reference that opened it.
    static func readerFootnoteHorizontalLayout(
        viewportWidth: CGFloat, bodyInset: CGFloat, anchorX: CGFloat?, isMedia: Bool
    ) -> (width: CGFloat, centerX: CGFloat) {
        let viewport = finiteWidth(viewportWidth)
        let width: CGFloat
        let edge: CGFloat
        if isMedia {
            let margin = bodyInset.isFinite ? min(64, max(16, bodyInset)) : 24
            edge = min(margin, viewport / 2)
            width = min(460, viewport - 2 * edge)
        } else {
            // Text notes keep their existing width and extra anchor travel.
            edge = 8
            width = max(180, min(360, viewport - 32))
        }
        let x = anchorX.flatMap { $0.isFinite ? $0 : nil } ?? viewport / 2
        let minX = edge + width / 2
        return (width, max(minX, min(x, viewport - minX)))
    }

    static func isLandscapeSpread(
        viewportSize: CGSize,
        isPdf: Bool,
        isManga: Bool,
        verticalWriting: Bool,
        twoPageInLandscape: Bool
    ) -> Bool {
        guard !isPdf, !isManga, !verticalWriting, twoPageInLandscape else { return false }
        return isWideBookDetail(viewportSize: viewportSize)
    }

    static func isWideBookDetail(viewportSize: CGSize) -> Bool {
        guard viewportSize.width.isFinite, viewportSize.height.isFinite,
              viewportSize.width >= 760, viewportSize.height > 0 else { return false }
        return viewportSize.width > viewportSize.height
    }

    // Preserve fractional points: 519.5 → 520 and 759.5 → 760 cross native spread thresholds.
    struct ReaderViewport: Equatable {
        let session: String
        let left, top, right, bottom: CGFloat
        let viewportLeft: CGFloat
        let size: CGSize
    }

    static func noteWidth(viewportWidth: CGFloat) -> CGFloat {
        min(noteMaxWidth, max(0, finiteWidth(viewportWidth) - 16))
    }

    /// safeArea is expressed in the overlay's local coordinates. In particular,
    /// an iPad's top tab bar must not imply a phone-sized bottom exclusion zone.
    static func popupBounds(in size: CGSize, safeArea: CGRect, bottomBarInset: CGFloat = 0) -> CGRect {
        let top = max(12, safeArea.minY + 8)
        let bottom = max(top, min(size.height - max(12, bottomBarInset + 8), safeArea.maxY - 8))
        return CGRect(x: 12, y: top, width: max(0, size.width - 24), height: bottom - top)
    }

    /// Both rectangles are in the owning window's coordinates, not UIScreen's.
    /// Floating keyboards and keyboards outside a resized window reserve nothing.
    static func keyboardOverlap(windowBounds: CGRect, keyboardFrame: CGRect) -> CGFloat {
        let overlap = windowBounds.intersection(keyboardFrame)
        guard windowBounds.width > 0, !overlap.isNull,
              overlap.width >= windowBounds.width * 0.8,
              overlap.maxY >= windowBounds.maxY - 1 else { return 0 }
        return max(0, overlap.height)
    }

    struct SeriesPanel: Equatable {
        let width: CGFloat
        let height: CGFloat
        let coverWidth: CGFloat
        let headerHeight: CGFloat
        let rowHeight: CGFloat
    }

    static func seriesPanel(in size: CGSize, preferredCoverWidth: CGFloat,
                            headerHeight: CGFloat, metadataHeight: CGFloat) -> SeriesPanel {
        let availableHeight = max(0, size.height - 32)
        let header = min(max(44, headerHeight), max(0, availableHeight - 12))
        let coverRoom = max(44, (availableHeight - header - metadataHeight - 26) / 1.45)
        let cover = min(160, max(1, preferredCoverWidth), coverRoom)
        let row = min(cover * 1.45 + metadataHeight + 14, max(0, availableHeight - header - 12))
        return SeriesPanel(width: min(600, max(0, size.width - 32)),
                           height: min(availableHeight, header + row + 12),
                           coverWidth: cover, headerHeight: header, rowHeight: row)
    }

    static func readerSettingsHeight(maxHeight: CGFloat, isPdf: Bool, isTablet: Bool) -> CGFloat {
        return min(isPdf ? 304 : (isTablet ? 374 : 354), maxHeight)
    }

    static func assistantSidebarWidth(contentWidth: CGFloat, preferredWidth: CGFloat? = nil) -> CGFloat {
        let width = finiteWidth(contentWidth)
        let minimum: CGFloat = 280
        let maximum = max(minimum, min(600, width * 0.60))
        let fallback = min(420, max(320, width * 0.36))
        let target = preferredWidth.flatMap { $0.isFinite && $0 > 0 ? $0 : nil } ?? fallback
        return min(maximum, max(minimum, target))
    }

    /// Computes the outer top padding for the reader host. Since horizontal/vertical
    /// paged prose already applies `bodyInset` inside the composed page canvas,
    /// subtract that internal margin from the window safe top so iPhone and iPad
    /// do not stack redundant blank space below the status bar or Dynamic Island.
    static func readerSurfaceTopInset(
        isContinuousScroll: Bool,
        isPdfOrManga: Bool,
        isRegularWidth: Bool,
        safeTopInset: CGFloat,
        bodyInset: CGFloat
    ) -> CGFloat {
        if isContinuousScroll { return 0 }
        let safeTop = safeTopInset.isFinite ? max(0, safeTopInset) : 0
        let clampedBody = bodyInset.isFinite ? min(64, max(16, bodyInset)) : 24
        if isRegularWidth {
            return max(0, max(24, safeTop) - clampedBody)
        }
        if isPdfOrManga {
            return safeTop
        }
        return max(0, safeTop - clampedBody)
    }

    /// Computes the outer bottom padding for the reader host.
    /// - Manga hides the persistent footer and fills down to the bottom edge so
    ///   comic panels are not cut off by a blank band or overlaid with text.
    /// - Prose and PDF reserve the safe bottom plus any footer height not already
    ///   covered by the page's internal margin while the footer is visible.
    /// - When the footer is hidden, continuous scroll runs edge-to-edge (matching
    ///   top) while paged prose (which keeps an 8pt internal `BodyBottomPadding`)
    ///   and PDF cap the safe-area contribution to 12pt (20pt total on Face ID
    ///   devices, safely above the ~13pt Home Indicator).
    static func readerSurfaceBottomInset(
        isContinuousScroll: Bool,
        isPdf: Bool,
        isManga: Bool,
        footerVisible: Bool,
        safeBottomInset: CGFloat,
        bodyInset: CGFloat,
        footerHeight: CGFloat = 24
    ) -> CGFloat {
        if isManga { return 0 }
        let safeBottom = safeBottomInset.isFinite ? max(0, safeBottomInset) : 0
        let clampedFooter = footerHeight.isFinite ? max(0, footerHeight) : 24
        let clampedBody = bodyInset.isFinite ? min(64, max(16, bodyInset)) : 24
        if footerVisible {
            let extraFooter = (isPdf || isContinuousScroll)
                ? clampedFooter
                : max(0, clampedFooter - clampedBody)
            return safeBottom + extraFooter
        }
        if isContinuousScroll { return 0 }
        return min(safeBottom, 12)
    }

    /// Height of the frosted top backdrop shown behind the system status bar
    /// whenever reader chrome reveals time/battery over edge-to-edge content.
    static func readerStatusBarBackdropHeight(statusBarVisible: Bool, safeTopInset: CGFloat) -> CGFloat {
        guard statusBarVisible else { return 0 }
        let safeTop = safeTopInset.isFinite ? max(0, safeTopInset) : 0
        guard safeTop > 0 else { return 0 }
        return safeTop + 20
    }

    private static func finiteWidth(_ width: CGFloat) -> CGFloat {
        width.isFinite ? max(0, width) : 0
    }
}
