/// Every link supersedes the previous intent, even if its destination is
/// already visible. Async work may execute only for its captured revision.
struct NativeWidgetNavigationIntent {
    enum Destination: Equatable {
        case tab(Int)
        case book(String)
    }
    private(set) var revision = 0
    private(set) var destination: Destination?
    private(set) var presentedRevision: Int?

    mutating func begin(_ destination: Destination) -> Int {
        revision += 1
        self.destination = destination
        return revision
    }

    func isCurrent(_ expected: Int) -> Bool { revision == expected }

    @discardableResult
    mutating func markPresented(_ expected: Int) -> Bool {
        guard isCurrent(expected) else { return false }
        presentedRevision = expected
        return true
    }

    var hasPresentedCurrent: Bool { presentedRevision == revision }

    var isTabPresentationPending: Bool {
        if case .some(.tab(_)) = destination { return !hasPresentedCurrent }
        return false
    }
}

enum NativeWidgetNavigationPolicy {
    enum LaunchDestination { case shelf, tab, reader, retry }

    static let launchTransitionDuration = 0.18

    /// The first library result, never a timer or a cosmetic task, gates entry.
    static func launchDestination(libraryLoaded: Bool, cancelled: Bool,
                                  requestedTab: Int?, hasReader: Bool) -> LaunchDestination {
        guard libraryLoaded && !cancelled else { return .retry }
        if requestedTab != nil { return .tab }
        return hasReader ? .reader : .shelf
    }

    /// Backend opening/closing flags are intentionally not presentation gates.
    /// Tabs need only a prepared shell and an actually dismissed reader modal.
    static func canPresentTab(libraryPreparing: Bool, readerVisible: Bool) -> Bool {
        !libraryPreparing && !readerVisible
    }

    static func shouldAnimateTab(currentTab: Int, targetTab: Int, readerVisible: Bool,
                                 libraryReady: Bool, reduceMotion: Bool, powerSaving: Bool) -> Bool {
        libraryReady && !reduceMotion && !powerSaving && (currentTab != targetTab || readerVisible)
    }

    /// Only cold launches (or an interrupted launch restore) enter through the
    /// Libzora icon page; warm widget taps slide directly from the current view.
    static func shouldUseLaunchBrandCover(preparingLibrary: Bool, libraryLoaded: Bool,
                                          restoringReader: Bool) -> Bool {
        preparingLibrary || !libraryLoaded || restoringReader
    }

    /// Warm widget book opens start loading immediately so book parsing and
    /// layout overlap with iOS's home-screen zoom animation instead of waiting
    /// up to 500ms for foreground activation.
    static func shouldAwaitForegroundBeforeBookOpen(isWidgetSource: Bool,
                                                    useBrandCover: Bool,
                                                    isApplicationActive: Bool) -> Bool {
        false
    }

    /// Only capture a live window snapshot when the app is already active in
    /// the foreground; background wake-ups can snapshot a blank white surface.
    static func shouldCaptureWidgetEntrySnapshot(isWidgetSource: Bool,
                                                 useBrandCover: Bool,
                                                 isApplicationActive: Bool) -> Bool {
        isWidgetSource && !useBrandCover && isApplicationActive
    }
}
