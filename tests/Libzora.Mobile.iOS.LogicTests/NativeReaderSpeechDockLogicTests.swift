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

        typealias Formatting = NativeReaderSpeechFormatting
        precondition(Formatting.compactVoiceLabel("语舒（优化音质）") == "语舒")
        precondition(Formatting.compactVoiceLabel("Daniel (Enhanced)") == "Daniel")
        precondition(Formatting.compactVoiceLabel("  系统默认（中文） ") == "系统默认")
        precondition(Formatting.compactVoiceLabel("（自定义）") == "（自定义）")
        precondition(Formatting.compactVoiceLabel("   ") == "")
        precondition(Formatting.scrubberProgress(locationX: -12, width: 200) == 0)
        precondition(Formatting.scrubberProgress(locationX: 100, width: 200) == 50)
        precondition(Formatting.scrubberProgress(locationX: 250, width: 200) == 100)
        precondition(Formatting.scrubberProgress(locationX: 50, width: 0) == 0)
        precondition(Formatting.adjustedProgress(98, delta: 5) == 100)
        precondition(Formatting.adjustedProgress(2, delta: -5) == 0)
        precondition(Formatting.adjustedProgress(40, delta: 5) == 45)
        precondition(Formatting.cacheFraction(completed: 2, total: 5) == 0.4)
        precondition(Formatting.cacheFraction(completed: 3, total: 0) == 0)
        precondition(Formatting.cacheFraction(completed: 7, total: 5) == 1)
        print("Native reader speech docking policy passed")
    }
}
