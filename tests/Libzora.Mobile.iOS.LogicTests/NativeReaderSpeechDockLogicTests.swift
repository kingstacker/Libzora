@main
struct NativeReaderSpeechDockLogicTests {
    static func main() {
        typealias Policy = NativeReaderSpeechDockPolicy
        for state in [1, 2, 3, 5, 1, 2] {
            precondition(Policy(speechState: state, presented: false) == .edge,
                         "Playing, paused and transitioning sessions collapse immediately to the edge")
            precondition(Policy(speechState: state, presented: true) == .player,
                         "A single tap opens the full player without changing playback")
        }
        for state in [0, 4] {
            precondition(Policy(speechState: state, presented: false) == .hidden)
            precondition(Policy(speechState: state, presented: true) == .player)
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
