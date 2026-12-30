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
