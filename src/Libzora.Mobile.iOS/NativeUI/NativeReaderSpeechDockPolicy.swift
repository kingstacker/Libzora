/// The full player can open before playback starts. An active session, including
/// pause or a chapter transition, collapses directly to the trailing edge.
enum NativeReaderSpeechDockPolicy {
    case hidden, edge, player

    init(speechState: Int, presented: Bool) {
        if presented { self = .player }
        else if [1, 2, 3, 5].contains(speechState) { self = .edge }
        else { self = .hidden }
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
