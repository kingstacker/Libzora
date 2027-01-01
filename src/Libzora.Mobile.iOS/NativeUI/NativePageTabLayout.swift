import CoreGraphics

/// A book-ordered row, independent of the current page and its text geometry.
struct NativePageTab: Identifiable, Decodable, Equatable {
    let id: String
    let title: String
    let color: String
    let quote: String

    /// Only follow a newly inserted tab, never an initial load, edit or reorder.
    static func insertedID(from previous: [Self], to current: [Self]) -> String? {
        guard !previous.isEmpty, current.count == previous.count + 1 else { return nil }
        let known = Set(previous.map(\.id))
        return current.first { !known.contains($0.id) }?.id
    }
}

/// Only activity on the rail restarts the delay. Turning pages and consuming
/// the scroll target must leave a running countdown alone.
struct NativePageTabAutoCollapse: Equatable {
    let delayNanoseconds: UInt64
    let revision: Int

    init?(mode: Int, chrome: Bool, touching: Bool, scrolling: Bool, assisted: Bool, revision: Int, margin: CGFloat) {
        guard mode == 0, !chrome, !touching, !scrolling, !assisted else { return nil }
        // Retract sooner when even the narrowest caption intrudes into the text.
        delayNanoseconds = margin < NativePageTabLayout.minimumTitleWidth + 2 ? 1_500_000_000 : 4_000_000_000
        self.revision = revision
    }
}

struct NativePageTabLayout {
    static let spacing: CGFloat = 6
    static let minimumTitleWidth: CGFloat = 28
    static let speechBarFallbackHeight: CGFloat = 56
    static let speechPlayerFallbackHeight: CGFloat = 300
    static let speechBarClearance: CGFloat = 16
    static let speechPlayerClearance: CGFloat = 12
    let frame: CGRect
    let rowHeight: CGFloat
    let paperWidth: CGFloat
    let showsTitle: Bool
    let tapExpands: Bool
    private let markerWidth: CGFloat
    var hitWidth: CGFloat { frame.width }
    func tipWidth(current: Bool) -> CGFloat {
        current ? min(markerWidth, hitWidth - paperWidth) : 0
    }

    /// Reserves bottom space on the trailing edge so overflowing page tabs stay
    /// clear of the reader toolbar, footer, right-docked speech button
    /// and expanded speech player.
    static func bottomInset(
        safeBottom: CGFloat,
        chromeVisible: Bool,
        footerVisible: Bool,
        footerHeight: CGFloat,
        speechPresented: Bool,
        speechBarVisible: Bool,
        speechControlsHeight: CGFloat = 0
    ) -> CGFloat {
        let safe = safeBottom.isFinite ? max(0, safeBottom) : 0
        let footer = footerHeight.isFinite ? max(0, footerHeight) : 0
        let measured = speechControlsHeight.isFinite ? max(0, speechControlsHeight) : 0
        if speechPresented {
            return safe + max(measured, speechPlayerFallbackHeight) + speechPlayerClearance
        }
        let base: CGFloat = chromeVisible ? 140 : (footerVisible ? footer : 4)
        if speechBarVisible {
            let barHeight = min(measured, 120)
            return safe + base + max(barHeight, speechBarFallbackHeight) + speechBarClearance
        }
        return safe + base
    }

    /// The parent sets the safe trailing edge. Only the occupied portion of the
    /// margin should take touches, even when the book has just one tab.
    init?(count: Int, in size: CGSize, mode: Int, collapsed: Bool = false,
          margin: CGFloat, top: CGFloat, bottom: CGFloat) {
        guard count > 0, mode != 3, size.width > 0, size.width.isFinite, size.height.isFinite,
              top.isFinite, bottom.isFinite, margin.isFinite else { return nil }
        let start = max(0, top)
        let available = size.height - max(0, bottom) - start
        guard available >= 44 else { return nil }

        // Automatic mode retracts only the paper. Keep the scroll view and
        // touch targets stationary when a finger lands on a narrow strip.
        let titleWidth = min(34, max(Self.minimumTitleWidth, margin - 2))
        tapExpands = mode == 0 && collapsed
        showsTitle = mode != 2 && !tapExpands
        // Fit the strip and its current-page marker inside the gutter together.
        let stripWidth = min(20, max(0, margin - 4))
        paperWidth = min(size.width, showsTitle ? titleWidth : stripWidth * 0.6)
        markerWidth = showsTitle ? 12 : stripWidth * 0.4
        let width = min(size.width, max(44, titleWidth + 14))
        rowHeight = min(72, available)
        let contentHeight = CGFloat(count) * rowHeight + CGFloat(count - 1) * Self.spacing
        frame = CGRect(x: size.width - width, y: start, width: width, height: min(contentHeight, available))
    }
}
