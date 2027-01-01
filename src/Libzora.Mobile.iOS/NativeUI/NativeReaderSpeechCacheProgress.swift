import Foundation

struct NativeSpeechCacheChapter: Decodable, Identifiable, Equatable {
    let id: Int
    let title: String
    let cached: Bool
    let state: String
    let completedParagraphs: Int
    let totalParagraphs: Int
    let error: String?

    var retryable: Bool { !cached && (state == "failed" || state == "cancelled") }
    var active: Bool { state == "queued" || state == "preparing" || state == "caching" }
    var inCacheList: Bool { cached || active || retryable }

    var stateTitle: String {
        // Only a validated cache entry makes a chapter playable or deletable.
        if cached { return L("已完成") }
        switch state {
        case "queued": return L("等待缓存")
        case "preparing": return L("准备中")
        case "caching": return L("缓存中")
        case "failed": return L("缓存失败")
        case "cancelled": return L("已取消")
        default: return ""
        }
    }

    var paragraphProgress: String? {
        guard totalParagraphs > 0 else { return nil }
        let done = min(max(completedParagraphs, 0), totalParagraphs)
        let percent = Int(Double(done) * 100 / Double(totalParagraphs))
        return L("已缓存 {0} / {1} 段 · {2}%", done, totalParagraphs, percent)
    }
}

extension NativeSpeechCacheChapter {
    private enum CodingKeys: String, CodingKey {
        case id, title, cached, state, completedParagraphs, totalParagraphs, error
    }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        id = try values.decode(Int.self, forKey: .id)
        title = try values.decode(String.self, forKey: .title)
        cached = try values.decode(Bool.self, forKey: .cached)
        state = try values.decodeIfPresent(String.self, forKey: .state) ?? (cached ? "completed" : "idle")
        completedParagraphs = try values.decodeIfPresent(Int.self, forKey: .completedParagraphs) ?? 0
        totalParagraphs = try values.decodeIfPresent(Int.self, forKey: .totalParagraphs) ?? 0
        error = try values.decodeIfPresent(String.self, forKey: .error)
    }
}

struct NativeSpeechCacheStart: Decodable {
    let startedJobId: String?
}

/// Shared by the player's ring and the sheet. The final manifest must be
/// published before the batch can be considered complete.
struct NativeSpeechCacheMeter {
    let fraction: Double?

    init(_ audioFraction: Double?) {
        guard let value = audioFraction, value.isFinite else { fraction = nil; return }
        fraction = min(0.99, max(0, value))
    }

    var label: String {
        guard let fraction else { return L("准备中") }
        return "\(Int((fraction * 100).rounded(.down)))%"
    }
}

struct NativeSpeechCacheJob: Decodable, Equatable {
    let running: Bool
    let completed: Int
    let total: Int
    let jobId: String?
    let error: String?
    let cancelled: Bool
    var audioFraction: Double? = nil
    var meter: NativeSpeechCacheMeter { NativeSpeechCacheMeter(audioFraction) }

    var status: String {
        guard total > 0, meter.fraction != nil else { return L("正在准备章节缓存…") }
        return meter.label + " · " + L("正在缓存：{0} / {1} 章", completed, total)
    }

    enum Outcome { case running, completed, failed, ignored }

    func outcome(for pendingID: String) -> Outcome {
        guard !pendingID.isEmpty, jobId == pendingID, !cancelled, total > 0 else { return .ignored }
        if running { return .running }
        return error == nil && completed == total ? .completed : .failed
    }
}

struct NativeSpeechCacheProgress: Decodable, Equatable {
    let configurationId: String
    let running: Bool
    let completed: Int
    let total: Int
    let workingChapterId: Int?
    let error: String?
    let chapters: [NativeSpeechCacheChapter]
    var audioFraction: Double? = nil
}

struct NativeSpeechCacheStatus: Decodable {
    let available: Bool
    let canStart: Bool?
    let canSelect: Bool?
    let requiresStop: Bool?
    let cachedBytes: Int64?
    let onlineEngine: Bool?
    let currentChapterId: Int?
    var workingChapterId: Int?
    let playbackActive: Bool?
    let maxChapters: Int?
    let configurationId: String?
    let engineName: String
    let modelName: String
    let voiceName: String
    var chapters: [NativeSpeechCacheChapter]
    let running: Bool
    var completed: Int
    var total: Int
    var error: String?
    let notice: String?
    var audioFraction: Double? = nil
    var meter: NativeSpeechCacheMeter { NativeSpeechCacheMeter(audioFraction) }

    var limit: Int { max(0, maxChapters ?? chapters.count) }
    var hasAudio: Bool { (cachedBytes ?? 0) > 0 || chapters.contains(where: \.cached) }

    // A progress reply contains the current batch only. Keep the book's order,
    // prior failures and chapters belonging to earlier batches intact.
    mutating func mergeRunningBatch(_ progress: NativeSpeechCacheProgress) {
        guard running, progress.running, configurationId == progress.configurationId else { return }
        workingChapterId = progress.workingChapterId
        completed = progress.completed
        total = progress.total
        audioFraction = progress.audioFraction
        error = progress.error
        let updates = Dictionary(progress.chapters.map { ($0.id, $0) }, uniquingKeysWith: { _, last in last })
        for index in chapters.indices {
            if let update = updates[chapters[index].id] { chapters[index] = update }
        }
    }
}

#if DEBUG
/// Isolated UI fixture; real audio generation and request authorization are
/// tested in the managed layer, with no credentials or external connection.
@MainActor
enum NativeSpeechCachePreview {
    private static var cached: Set<Int> = [0]
    private static var playing = ProcessInfo.processInfo.arguments.contains("--libzora-test-speech-cache-playing")
    private static var batch: [Int] = []
    private static var jobId: String?
    private static var running = false
    private static var polls = 0
    private static var failedOnce = false
    private static var entries: [Int: NativeSpeechCacheChapter] = [:]
    private static let configuration = "offline-speech-preview"

    private static func entry(_ id: Int, _ state: String, done: Int = 0, total: Int = 0) -> NativeSpeechCacheChapter {
        NativeSpeechCacheChapter(id: id, title: L("测试章节 {0}", id + 1), cached: cached.contains(id),
                                 state: state, completedParagraphs: done, totalParagraphs: total,
                                 error: state == "failed" ? L("章节缓存未完成，请检查网络、语音设置和设备存储后重试。") : nil)
    }

    private static func advance() {
        guard running, let first = batch.first else { return }
        polls += 1
        // Keep a multi-selection active long enough for the cancellation test.
        let step = batch.count == 1 ? polls : 1 + polls / 10
        if step < 4 {
            entries[first] = entry(first, "caching", done: step * 2, total: 8)
            return
        }
        for id in batch {
            if id == 3 && !failedOnce {
                failedOnce = true
                entries[id] = entry(id, "failed", done: 6, total: 8)
            } else {
                cached.insert(id)
                entries[id] = entry(id, "completed", done: 8, total: 8)
            }
        }
        running = false
    }

    static func reply(_ command: String, _ args: [String: Any]) throws -> Any? {
        guard Bundle.main.bundleIdentifier == "com.kingstacker.libzora.nativepreview",
              ProcessInfo.processInfo.arguments.contains("--libzora-test-speech-cache") else { return nil }
        switch command {
        case "reader.speechCacheStatus": break
        case "reader.speechCacheJob": advance()
        case "reader.speechCacheProgress":
            guard args["expectedConfigurationId"] as? String == configuration else {
                throw NativeFailure(message: "Invalid offline cache preview configuration")
            }
            advance()
        case "reader.speechCacheStart":
            guard !running, args["expectedConfigurationId"] as? String == configuration,
                  args["confirmedOnline"] as? Bool == true,
                  (playing ? args["stopPlayback"] as? Bool == true : args["stopPlayback"] == nil),
                  let chapters = args["chapterIndexes"] as? [Int],
                  (1...2).contains(chapters.count), cached.isDisjoint(with: chapters) else {
                throw NativeFailure(message: "Invalid offline cache preview request")
            }
            playing = false
            jobId = UUID().uuidString
            running = true
            batch = chapters
            polls = 0
            for id in batch { entries[id] = entry(id, id == batch.first ? "preparing" : "queued") }
            return NativeSpeechCacheStart(startedJobId: jobId)
        case "reader.speechCacheCancel":
            if running {
                for id in batch {
                    entries[id] = entry(id, "cancelled", done: entries[id]?.completedParagraphs ?? 0,
                                        total: entries[id]?.totalParagraphs ?? 0)
                }
                running = false
            }
        case "reader.speechCacheDelete":
            guard !playing, !running, args["confirmed"] as? Bool == true,
                  args["expectedConfigurationId"] as? String == configuration else {
                throw NativeFailure(message: "Invalid offline cache preview deletion")
            }
            if let index = args["chapterIndex"] as? Int, args["allVoices"] == nil {
                cached.remove(index)
                entries.removeValue(forKey: index)
                batch.removeAll { $0 == index }
            } else if args["allVoices"] as? Bool == true, args["chapterIndex"] == nil {
                cached.removeAll()
                entries.removeAll()
                batch.removeAll()
            } else { throw NativeFailure(message: "Invalid offline cache preview scope") }
        default: return nil
        }
        let current = batch.compactMap { entries[$0] }
        let completed = current.filter(\.cached).count
        let error = current.compactMap(\.error).first
        let fraction: Double? = running && !current.isEmpty ? current.reduce(0.0) { sum, row in
            sum + Double(row.completedParagraphs) / Double(max(1, row.totalParagraphs))
        } / Double(current.count) : nil
        if command == "reader.speechCacheJob" {
            return NativeSpeechCacheJob(running: running, completed: completed, total: batch.count,
                                        jobId: jobId, error: error, cancelled: current.contains { $0.state == "cancelled" },
                                        audioFraction: fraction)
        }
        let working = running ? batch.first : nil
        if command == "reader.speechCacheProgress" {
            return NativeSpeechCacheProgress(configurationId: configuration, running: running, completed: completed,
                                             total: batch.count, workingChapterId: working, error: error, chapters: current,
                                             audioFraction: fraction)
        }
        return NativeSpeechCacheStatus(
            available: true, canStart: !running, canSelect: !running, requiresStop: playing,
            cachedBytes: Int64(cached.count) * 1_500_000, onlineEngine: true, currentChapterId: 1,
            workingChapterId: working, playbackActive: playing, maxChapters: 2, configurationId: configuration,
            engineName: "Fish Audio", modelName: "S2 Pro", voiceName: "Fixture Voice",
            chapters: (0..<4).map { entries[$0] ?? entry($0, cached.contains($0) ? "completed" : "idle") },
            running: running, completed: completed, total: batch.count, error: error, notice: nil, audioFraction: fraction)
    }
}
#endif
