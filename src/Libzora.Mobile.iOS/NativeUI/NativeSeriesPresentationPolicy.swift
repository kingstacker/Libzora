import Foundation

/// One timing boundary for the series panel, source badge and panel teardown.
/// Reduced motion keeps the crossfade but removes the scale excursion.
enum NativeSeriesPresentationPolicy {
    static func duration(reduceMotion: Bool) -> Double { reduceMotion ? 0.12 : 0.26 }
    static func badgeScale(expanded: Bool, reduceMotion: Bool) -> Double {
        expanded && !reduceMotion ? 0.92 : 1
    }
    static func panelScale(visible: Bool, reduceMotion: Bool) -> Double {
        visible || reduceMotion ? 1 : 0.78
    }
}
