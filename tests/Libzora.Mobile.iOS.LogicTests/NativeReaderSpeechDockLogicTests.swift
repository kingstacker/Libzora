@main
struct NativeReaderSpeechDockLogicTests {
    static func main() {
        typealias Policy = NativeReaderSpeechDockPolicy
        func policy(_ state: Int = 2, presented: Bool = false, cache: Bool = false,
                    accessible: Bool = false, suspended: Bool = false, docked: Bool = false) -> Policy {
            Policy(speechState: state, presented: presented, hasCacheJob: cache,
                   needsPersistentControls: accessible, suspended: suspended, docked: docked)
        }

        precondition(Policy.delayNanoseconds == 4_000_000_000)
        for state in [1, 2, 1, 2, 5, 1, 2] {
            precondition(policy(state) == .countdown, "Segment and chapter updates must not rearm the timer")
            precondition(policy(state, docked: true) == .edge, "Progress must not reopen the bar")
        }
        precondition(policy(suspended: true) == .suspended, "Touch, overlays and inactivity cancel the timer")
        precondition(policy(suspended: true, docked: true) == .edge, "Suspension preserves the edge button")
        precondition(policy(docked: false) == .countdown, "Restoring the bar starts a fresh countdown")

        for docked in [false, true] {
            for state in [0, 3, 4] {
                precondition(policy(state, docked: docked) == .pinned, "Stopped, paused or failed speech cannot dock")
            }
            precondition(policy(presented: true, docked: docked) == .pinned, "Never auto-collapse the player")
            precondition(policy(accessible: true, docked: docked) == .pinned, "Keep accessible controls available")
            precondition(policy(cache: true, docked: docked) == .pinned, "Keep cache progress and controls visible")
            precondition(policy(0, cache: true, docked: docked) == .pinned, "Cache-only jobs never dock")
        }
        print("Native reader speech docking policy passed")
    }
}
