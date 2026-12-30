import Foundation

enum ReaderPanel: String, Identifiable {
    case toc, typography, speech, speechCache, assistant, translation, info
    var id: String { rawValue }
}

/// Readiness is separate from loading feedback: no timer may expose an
/// unrendered page. A viewport acknowledgement also prevents a stale first
/// frame from winning a safe-area/PDF/manga inset update.
struct NativeReaderPresentationPolicy {
    private(set) var started = false

    mutating func begin(ready: Bool, frameReady: Bool, frameRevision: Int64,
                        acknowledgedRevision: Int64?, hasError: Bool,
                        sessionIsCurrent: Bool) -> Bool {
        guard !started, sessionIsCurrent,
              hasError || (ready && frameReady && frameRevision > 0
                  && acknowledgedRevision == frameRevision) else { return false }
        started = true
        return true
    }

    /// Suppress only the title capsule, without changing the reader's chrome state.
    /// AI authorization can precede presentation of either a sheet or a sidebar.
    static func hidesTopBar(panel: ReaderPanel?, speechPlayerPresented: Bool,
                            openingAssistant: Bool, assistantOpen: Bool) -> Bool {
        if speechPlayerPresented || openingAssistant || assistantOpen { return true }
        switch panel {
        case .toc, .typography, .speech, .speechCache, .assistant: return true
        case .translation, .info, nil: return false
        }
    }

    static let loadingFeedbackDelay: UInt64 = 750_000_000
    static let widgetTransitionDuration = 0.14
}
