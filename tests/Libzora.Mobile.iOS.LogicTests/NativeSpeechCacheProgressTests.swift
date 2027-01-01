import Foundation

// The app's localization layer uses UIKit. Keep the source template for these model checks.
func L(_ source: String, _ arguments: Any...) -> String {
    arguments.enumerated().reduce(source) { result, item in
        result.replacingOccurrences(of: "{\(item.offset)}", with: String(describing: item.element))
    }
}

@main
struct NativeSpeechCacheProgressTests {
    static func main() throws {
        let decoder = JSONDecoder()
        let declined = try decoder.decode(NativeSpeechCacheStart.self, from: Data("{}".utf8))
        precondition(declined.startedJobId == nil)
        let accepted = try decoder.decode(NativeSpeechCacheStart.self, from: Data(#"{"startedJobId":"new"}"#.utf8))
        let id = accepted.startedJobId!
        let done = try decoder.decode(NativeSpeechCacheJob.self, from: Data(
            #"{"jobId":"new","running":false,"completed":1,"total":1,"cancelled":false}"#.utf8))
        precondition(done.outcome(for: id) == .completed && done.outcome(for: "old") == .ignored)
        func outcome(_ completed: Int, _ total: Int, running: Bool = false, cancelled: Bool = false,
                     error: String? = nil) -> NativeSpeechCacheJob.Outcome {
            NativeSpeechCacheJob(running: running, completed: completed, total: total,
                                 jobId: id, error: error, cancelled: cancelled).outcome(for: id)
        }
        precondition(outcome(1, 1, running: true) == .running)
        precondition(outcome(0, 0) == .ignored && outcome(1, 1, cancelled: true) == .ignored)
        precondition(outcome(1, 2) == .failed && outcome(1, 1, error: "failed") == .failed)
        let partial = try decoder.decode(NativeSpeechCacheJob.self, from: Data(
            #"{"jobId":"new","running":true,"completed":0,"total":1,"cancelled":false,"audioFraction":0.375}"#.utf8))
        precondition(partial.meter.fraction == 0.375 && partial.meter.label == "37%")
        precondition(partial.status.contains("37%") && partial.outcome(for: id) == .running)
        precondition(NativeSpeechCacheMeter(nil).fraction == nil && NativeSpeechCacheMeter(.nan).fraction == nil)
        precondition(NativeSpeechCacheMeter(-1).label == "0%" && NativeSpeechCacheMeter(1).label == "99%")
        let full = #"""
        {"available":true,"engineName":"system","modelName":"","voiceName":"fixture",
         "configurationId":"A","running":true,"completed":0,"total":2,
         "chapters":[{"id":0,"title":"Ready","cached":true},
                     {"id":2,"title":"One","cached":false,"state":"queued"},
                     {"id":3,"title":"Two","cached":false,"state":"queued"},
                     {"id":4,"title":"Idle","cached":false}]}
        """#
        var status = try decoder.decode(NativeSpeechCacheStatus.self, from: Data(full.utf8))
        precondition(status.chapters.filter(\.inCacheList).map(\.id) == [0, 2, 3])
        precondition(status.chapters[0].stateTitle == "已完成" && status.chapters[0].paragraphProgress == nil)
        let progress = #"""
        {"configurationId":"A","running":true,"completed":0,"total":2,"workingChapterId":2,"audioFraction":0.125,
         "chapters":[{"id":3,"title":"Two","cached":false,"state":"queued"},
                     {"id":2,"title":"One","cached":false,"state":"caching","completedParagraphs":2,"totalParagraphs":8}]}
        """#
        let update = try decoder.decode(NativeSpeechCacheProgress.self, from: Data(progress.utf8))
        status.mergeRunningBatch(update)
        precondition(status.chapters.map(\.id) == [0, 2, 3, 4] && status.workingChapterId == 2)
        precondition(status.meter.fraction == 0.125 && status.meter.label == "12%")
        let row = status.chapters[1]
        precondition(row.active && !row.retryable && row.paragraphProgress == "已缓存 2 / 8 段 · 25%")
        let failure = NativeSpeechCacheChapter(id: 2, title: "One", cached: false, state: "failed",
                                               completedParagraphs: 6, totalParagraphs: 8, error: "fixture")
        precondition(failure.retryable && failure.inCacheList && !failure.active)
        precondition(failure.paragraphProgress == "已缓存 6 / 8 段 · 75%")
        for (configuration, running) in [("B", true), ("A", false)] {
            // A changed voice or completed job requires a new full snapshot, not a stale patch.
            status.mergeRunningBatch(NativeSpeechCacheProgress(configurationId: configuration, running: running,
                completed: 1, total: 2, workingChapterId: nil, error: nil, chapters: [failure]))
            precondition(status.chapters[1] == row && status.completed == 0 && status.meter.fraction == 0.125)
        }
        print("Native speech cache progress and batch isolation passed")
    }
}
