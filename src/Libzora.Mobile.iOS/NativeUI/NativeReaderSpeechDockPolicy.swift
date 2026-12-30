/// The task identity must not include progress, chapter, or segment changes.
/// Generating, playing, and advancing a chapter are one continuous session.
enum NativeReaderSpeechDockPolicy: Equatable {
    case pinned, suspended, countdown, edge

    static let delayNanoseconds: UInt64 = 4_000_000_000

    init(speechState: Int, presented: Bool, hasCacheJob: Bool, needsPersistentControls: Bool,
         suspended: Bool, docked: Bool) {
        guard !presented, !hasCacheJob, !needsPersistentControls,
              speechState == 1 || speechState == 2 || speechState == 5 else {
            self = .pinned
            return
        }
        if docked {
            self = .edge
        } else {
            self = suspended ? .suspended : .countdown
        }
    }
}

/// Pure display and scrubbing helpers shared by the speech player UI and logic tests.
enum NativeReaderSpeechFormatting {
    /// Trims trailing parenthetical qualifiers such as "（优化音质）" or " (Enhanced)"
    /// for the compact voice chip while keeping full names for status and VoiceOver.
    static func compactVoiceLabel(_ name: String) -> String {
        let trimmed = trimWhitespace(name)
        guard !trimmed.isEmpty else { return "" }
        if let index = trimmed.firstIndex(where: { $0 == "（" || $0 == "(" }) {
            let prefix = trimWhitespace(trimmed[..<index])
            if !prefix.isEmpty { return prefix }
        }
        return trimmed
    }

    private static func trimWhitespace<S: StringProtocol>(_ value: S) -> String {
        let start = value.firstIndex(where: { !$0.isWhitespace && !$0.isNewline })
        guard let start else { return "" }
        let end = value.lastIndex(where: { !$0.isWhitespace && !$0.isNewline }) ?? start
        return String(value[start...end])
    }

    static func scrubberProgress(locationX: Double, width: Double) -> Double {
        guard width > 0, locationX.isFinite, width.isFinite else { return 0 }
        let fraction = min(1, max(0, locationX / width))
        return fraction * 100
    }

    static func adjustedProgress(_ current: Double, delta: Double) -> Double {
        guard current.isFinite, delta.isFinite else { return 0 }
        return min(100, max(0, current + delta))
    }

    static func cacheFraction(completed: Int, total: Int) -> Double {
        guard total > 0 else { return 0 }
        return min(1, max(0, Double(completed) / Double(total)))
    }
}
