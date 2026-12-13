import SwiftUI

struct NativeSpeechCacheChapter: Decodable, Identifiable {
    let id: Int
    let title: String
    let cached: Bool
}

struct NativeSpeechCacheStatus: Decodable {
    let available: Bool
    let canStart: Bool?
    let onlineEngine: Bool?
    let currentChapterId: Int?
    let workingChapterId: Int?
    let playbackActive: Bool?
    let maxChapters: Int?
    let configurationId: String?
    let engineName: String
    let modelName: String
    let voiceName: String
    let chapters: [NativeSpeechCacheChapter]
    let running: Bool
    let completed: Int
    let total: Int
    let error: String?
    let notice: String?
}

/// The managed reader owns the job. Closing this sheet stops polling, not
/// downloading; returning to it observes the same request and cache entries.
@MainActor
struct NativeReaderSpeechCache: View {
    let store: NativeStore
    @Environment(\.locale) private var locale
    @State private var snapshot: NativeSpeechCacheStatus?
    @State private var selected = Set<Int>()
    @State private var action: Action?
    @State private var localError: String?
    @State private var revision = 0

    private enum Action: Equatable {
        case start([Int], online: Bool, configuration: String?), cancel, stopPlayback, retry
    }

    private var loading: Bool { snapshot == nil && localError == nil }
    private var running: Bool { snapshot?.running == true }
    private var canSelect: Bool { !running && action == nil }

    var body: some View {
        let _ = locale

        NativeForm {
            if let snapshot {
                voiceSection(snapshot)
                if snapshot.available {
                    actionSection(snapshot)
                    chapterSection(snapshot)
                }
            } else if loading {
                Section {
                    HStack(spacing: 10) {
                        ProgressView()
                        Text(L("正在读取离线缓存…"))
                    }
                    .accessibilityIdentifier("reader.speech.cache.loading")
                }
            }
            if let message = localError ?? snapshot?.error, !message.isEmpty {
                Section {
                    Label(message, systemImage: "exclamationmark.circle")
                        .foregroundStyle(NativeTheme.warning)
                        .accessibilityIdentifier("reader.speech.cache.error")
                    if !running {
                        Button(L("重试")) { action = .retry }
                            .disabled(action != nil)
                    }
                }
            }
        }
        .task { await refresh() }
        .task(id: running) {
            guard running else { return }
            while !Task.isCancelled && running {
                do { try await Task.sleep(nanoseconds: 1_250_000_000) }
                catch { return }
                guard action == nil else { continue }
                await refresh()
            }
        }
        .task(id: action) {
            guard let action else { return }
            await perform(action)
        }
    }

    private func voiceSection(_ snapshot: NativeSpeechCacheStatus) -> some View {
        Section {
            if !snapshot.engineName.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    Text(snapshot.engineName).font(NativeTheme.font(15, relativeTo: .body).weight(.semibold))
                    let details = [snapshot.modelName, snapshot.voiceName].filter { !$0.isEmpty }
                    if !details.isEmpty {
                        Text(details.joined(separator: " · "))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                }
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("reader.speech.cache.voice")
            }
            if let notice = snapshot.notice, !notice.isEmpty {
                Text(notice).font(NativeTheme.font(13, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.secondary)
                if !snapshot.running {
                    Button(L("刷新")) { action = .retry }
                        .disabled(action != nil)
                        .accessibilityIdentifier("reader.speech.cache.refresh")
                }
            } else if !snapshot.available {
                Text(L("当前朗读引擎不支持章节缓存。"))
                    .font(NativeTheme.font(13, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.secondary)
            }
        } header: {
            Text(L("当前朗读配置"))
        }
    }

    private func actionSection(_ snapshot: NativeSpeechCacheStatus) -> some View {
        Section {
            if snapshot.running {
                VStack(alignment: .leading, spacing: 8) {
                    if snapshot.total > 0 {
                        ProgressView(value: Double(min(max(snapshot.completed, 0), snapshot.total)),
                                     total: Double(snapshot.total)) {
                            Text(L("正在缓存：{0} / {1} 章", snapshot.completed, snapshot.total))
                        }
                    } else {
                        ProgressView(L("正在准备章节缓存…"))
                    }
                }
                .accessibilityIdentifier("reader.speech.cache.progress")
                Button(L("取消缓存"), role: .cancel) { action = .cancel }
                    .disabled(action != nil)
                    .accessibilityIdentifier("reader.speech.cache.cancel")
            } else if snapshot.playbackActive == true {
                Button {
                    action = .stopPlayback
                } label: {
                    Label(L("停止朗读后缓存"), systemImage: "stop.circle")
                }
                .disabled(action != nil)
                .accessibilityIdentifier("reader.speech.cache.stopPlayback")
            } else {
                Button {
                    action = .start(selected.sorted(), online: snapshot.onlineEngine == true,
                                    configuration: snapshot.configurationId)
                } label: {
                    Label(startTitle(online: snapshot.onlineEngine == true), systemImage: "arrow.down.circle")
                }
                .disabled(selected.isEmpty || snapshot.canStart == false || snapshot.configurationId == nil || action != nil)
                .accessibilityIdentifier("reader.speech.cache.start")
                if action != nil {
                    ProgressView(L("正在准备章节缓存…"))
                }
            }
        } footer: {
            Text(snapshot.onlineEngine == true
                 ? L("缓存仅保存在此设备，并对应当前模型与音色。生成时，所选章节的文字会发送给 Fish Audio，可能消耗供应商配额或产生费用。")
                 : L("系统语音在设备上生成音频，不上传书籍文字。离线播放使用本机缓存。"))
        }
    }

    private func chapterSection(_ snapshot: NativeSpeechCacheStatus) -> some View {
        Section {
            if snapshot.chapters.isEmpty {
                Text(L("本书没有可缓存的章节。"))
                    .font(NativeTheme.font(13, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.secondary)
            }
            ForEach(snapshot.chapters) { chapter in
                let checked = selected.contains(chapter.id)
                Button {
                    if checked { selected.remove(chapter.id) }
                    else { selected.insert(chapter.id) }
                } label: {
                    HStack(spacing: 12) {
                        Image(systemName: chapter.cached ? "checkmark.circle.fill" :
                                (checked ? "checkmark.circle.fill" : "circle"))
                            .foregroundStyle(chapter.cached ? NativeTheme.success :
                                             (checked ? NativeTheme.ink : NativeTheme.secondary))
                            .font(.system(size: 18, weight: .medium))
                            .accessibilityHidden(true)
                        Text(chapter.title)
                            .font(NativeTheme.font(15, relativeTo: .body))
                            .foregroundStyle(NativeTheme.ink)
                            .frame(maxWidth: .infinity, alignment: .leading)
                        VStack(alignment: .trailing, spacing: 4) {
                            if chapter.cached {
                                Text(L("已可离线播放"))
                                    .foregroundStyle(NativeTheme.success)
                            } else if snapshot.workingChapterId == chapter.id {
                                Text(L("正在缓存"))
                                    .foregroundStyle(NativeTheme.secondary)
                            }
                            if snapshot.currentChapterId == chapter.id {
                                Text(L("本章"))
                                    .foregroundStyle(NativeTheme.secondary)
                            }
                        }
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .accessibilityHidden(true)
                    }
                    .frame(maxWidth: .infinity, minHeight: 38)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(!canSelect || chapter.cached || snapshot.canStart == false ||
                          (!checked && selected.count >= (snapshot.maxChapters ?? Int.max)))
                .accessibilityLabel(Text(chapter.title))
                .accessibilityValue(Text(chapterValue(chapter, checked: checked,
                    current: snapshot.currentChapterId == chapter.id, working: snapshot.workingChapterId == chapter.id)))
                .accessibilityAddTraits(checked ? .isSelected : [])
                .accessibilityIdentifier("reader.speech.cache.chapter.\(chapter.id)")
            }
        } header: {
            Text(L("选择章节"))
        } footer: {
            if let max = snapshot.maxChapters, max > 0 {
                Text(L("每次最多缓存 {0} 章。", max))
            }
        }
    }

    private func startTitle(online: Bool) -> String {
        if online {
            return selected.isEmpty ? L("发送并缓存所选章节") : L("发送并缓存所选章节（{0} 章）", selected.count)
        }
        return selected.isEmpty ? L("缓存所选章节") : L("缓存所选章节（{0} 章）", selected.count)
    }

    private func chapterValue(_ chapter: NativeSpeechCacheChapter, checked: Bool, current: Bool, working: Bool) -> String {
        let status = chapter.cached ? L("已可离线播放") : (working ? L("正在缓存") : (checked ? L("已选择") : ""))
        return [current ? L("本章") : "", status].filter { !$0.isEmpty }.joined(separator: " · ")
    }

    private func apply(_ value: NativeSpeechCacheStatus) {
        // A changed model/voice invalidates the selection. Never silently
        // start caching for a different configuration than the one displayed.
        if let previous = snapshot,
           [previous.configurationId, previous.engineName, previous.modelName, previous.voiceName] !=
            [value.configurationId, value.engineName, value.modelName, value.voiceName] {
            selected.removeAll()
        }
        selected.formIntersection(value.chapters.lazy.filter { !$0.cached }.map(\.id))
        snapshot = value
    }

    private func refresh() async {
        let expected = revision
        do {
            let value: NativeSpeechCacheStatus = try await store.request(
                "reader.speechCacheStatus", timeoutNanoseconds: 10_000_000_000)
            guard !Task.isCancelled, revision == expected else { return }
            localError = nil
            apply(value)
        } catch {
            guard !Task.isCancelled, revision == expected else { return }
            localError = error.localizedDescription
        }
    }

    private func perform(_ request: Action) async {
        revision += 1
        defer { action = nil }
        localError = nil
        switch request {
        case .retry:
            await refresh()
        case .stopPlayback:
            do {
                try await store.command("reader.speechStop")
                guard !Task.isCancelled else { return }
                await refresh()
            } catch {
                guard !Task.isCancelled else { return }
                localError = error.localizedDescription
            }
        case .start, .cancel:
            do {
                let value: NativeSpeechCacheStatus
                if case .start(let chapters, let online, let configuration) = request {
                    // Privacy authorization and settings validation are part of
                    // the managed command. This flag attests to the explicit
                    // send action only and does not grant privacy permission.
                    var args: [String: Any] = ["chapterIndexes": chapters, "confirmedOnline": online]
                    if let configuration { args["expectedConfigurationId"] = configuration }
                    value = try await store.request("reader.speechCacheStart", args)
                } else {
                    value = try await store.request("reader.speechCacheCancel", timeoutNanoseconds: 10_000_000_000)
                }
                guard !Task.isCancelled else { return }
                apply(value)
            } catch {
                guard !Task.isCancelled else { return }
                localError = error.localizedDescription
            }
        }
    }
}


#if DEBUG
/// Isolated UI fixture; real audio generation and request authorization are
/// tested in the managed layer, with no credentials or external connection.
@MainActor
enum NativeSpeechCachePreview {
    private static var cached: Set<Int> = [0]
    private static var queue: [Int] = []
    private static var polls = 0
    private static let configuration = "offline-speech-preview"

    static func reply(_ command: String, _ args: [String: Any]) throws -> NativeSpeechCacheStatus? {
        guard Bundle.main.bundleIdentifier == "com.kingstacker.libzora.nativepreview",
              ProcessInfo.processInfo.arguments.contains("--libzora-test-speech-cache") else { return nil }
        switch command {
        case "reader.speechCacheStatus":
            if !queue.isEmpty {
                polls += 1
                // Let XCTest inspect and cancel the two-chapter selection;
                // a single-chapter request completes after a few refreshes.
                if polls >= (queue.count == 1 ? 3 : 42) {
                    cached.formUnion(queue)
                    queue.removeAll()
                }
            }
        case "reader.speechCacheStart":
            guard args["expectedConfigurationId"] as? String == configuration,
                  args["confirmedOnline"] as? Bool == true,
                  let chapters = args["chapterIndexes"] as? [Int],
                  (1...2).contains(chapters.count) else {
                throw NativeFailure(message: "Invalid offline cache preview request")
            }
            queue = chapters
            polls = 0
        case "reader.speechCacheCancel":
            queue.removeAll()
        default:
            return nil
        }
        return NativeSpeechCacheStatus(
            available: true, canStart: true, onlineEngine: true, currentChapterId: 1,
            workingChapterId: queue.first, playbackActive: false, maxChapters: 2, configurationId: configuration, engineName: "Fish Audio",
            modelName: "S2 Pro", voiceName: "Fixture Voice",
            chapters: (0..<4).map {
                NativeSpeechCacheChapter(id: $0, title: L("测试章节 {0}", $0 + 1), cached: cached.contains($0))
            },
            running: !queue.isEmpty, completed: 0, total: queue.count,
            error: nil, notice: nil
        )
    }
}
#endif
