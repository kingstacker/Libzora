import Combine
import SwiftUI

/// The managed reader owns the job. Closing this sheet stops polling, not
/// downloading; returning to it observes the same request and cache entries.
@MainActor
struct NativeReaderSpeechCache: View {
    let store: NativeStore
    let onVoice: (() -> Void)?
    let onStarted: (String) -> Void
    @Environment(\.locale) private var locale
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.dynamicTypeSize) private var typeSize
    @Environment(\.verticalSizeClass) private var verticalSize
    @State private var snapshot: NativeSpeechCacheStatus?
    @State private var lastProgress: NativeSpeechCacheProgress?
    @State private var quickSelectionTarget: Int?
    @State private var showCacheList = false
    @State private var managingAudio = false
    @State private var batchIDs = Set<Int>()
    @State private var selected = Set<Int>()
    @State private var action: Action?
    @State private var confirmation: Action?
    @State private var localError: String?
    @State private var revision = 0

    init(store: NativeStore, onVoice: (() -> Void)? = nil, onStarted: @escaping (String) -> Void) {
        self.store = store
        self.onVoice = onVoice
        self.onStarted = onStarted
    }

    private enum Action: Equatable {
        case start([Int], online: Bool, configuration: String, stopPlayback: Bool)
        case deleteChapter(Int, title: String, configuration: String)
        case clearBook(configuration: String)
        case cancel, refresh
    }

    private var running: Bool { snapshot?.running == true }
    private var busy: Bool { running || action != nil }
    private var showsSelectionBar: Bool {
        !selected.isEmpty && !showCacheList && !running && snapshot?.available == true
    }
    private var inlineDisclosure: Bool { typeSize.isAccessibilitySize || verticalSize == .compact }

    private func canSelect(_ status: NativeSpeechCacheStatus) -> Bool {
        status.available && !busy && status.canSelect != false && status.limit > 0
    }

    private func canStart(_ status: NativeSpeechCacheStatus) -> Bool {
        canSelect(status) && status.canStart != false && status.configurationId?.isEmpty == false && localError == nil
    }

    private func canDelete(_ status: NativeSpeechCacheStatus) -> Bool {
        !busy && localError == nil && status.playbackActive != true && status.requiresStop != true
            && status.configurationId?.isEmpty == false
    }

    private var page: some View {
        ScrollViewReader { proxy in
            ScrollView {
                if let snapshot {
                    content(snapshot)
                } else if let localError {
                    errorRow(localError).padding()
                } else {
                    ProgressView(L("正在读取离线缓存…"))
                        .padding(.top, 60)
                        .accessibilityIdentifier("reader.speech.cache.loading")
                }
            }
            // A new list must not inherit a deep scroll offset from chapter selection.
            .id(showCacheList)
            .onChange(of: quickSelectionTarget) { target in
                guard let target else { return }
                withAnimation { proxy.scrollTo(target, anchor: .center) }
                quickSelectionTarget = nil
            }
        }
        .frame(maxWidth: .infinity)
        .background {
            if store.isColorfulModeActive {
                GeometryReader { geometry in
                    NativeBookDetailBackground(
                        cover: store.readerBook.flatMap { NativeVisibleCover($0) },
                        wide: NativeAdaptiveLayout.isWideBookDetail(viewportSize: geometry.size))
                }
            } else {
                Color(uiColor: .systemGroupedBackground).ignoresSafeArea()
            }
        }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if showsSelectionBar, let snapshot {
                selectionBar(snapshot)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: showsSelectionBar)
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                if let snapshot { managementMenu(snapshot) }
            }
        }
    }

    var body: some View {
        let _ = locale
        page.alert(confirmationTitle, isPresented: Binding(
            get: { confirmation != nil }, set: { if !$0 { confirmation = nil } }
        ), presenting: confirmation) { request in
            confirmationButtons(request)
            Button(L("取消"), role: .cancel) {}
        } message: { request in
            confirmationMessage(request)
        }
        .sheet(isPresented: $managingAudio, onDismiss: { action = .refresh }) {
            if let configuration = snapshot?.configurationId {
                NativeAudioStorage(store: store, configuration: configuration)
            }
        }
        .task { await refresh() }
        .onReceive(store.session.$state.map { $0.speechState != 0 && $0.speechState != 4 }
            .removeDuplicates().dropFirst()) { _ in
            // Headphone controls and sleep timers can end playback with this sheet open.
            guard !busy, snapshot != nil else { return }
            confirmation = nil
            action = .refresh
        }
        .task(id: running) {
            guard running else { return }
            while !Task.isCancelled && running {
                do { try await Task.sleep(nanoseconds: 750_000_000) }
                catch { return }
                guard action == nil, running else { continue }
                await refreshProgress()
            }
        }
        .task(id: action) {
            guard let action else { return }
            await perform(action)
        }
    }

    private func content(_ status: NativeSpeechCacheStatus) -> some View {
        let cachedCount = status.chapters.lazy.filter(\.cached).count
        return VStack(alignment: .leading, spacing: 16) {
            VStack(spacing: 0) {
                bookSummary(status, count: cachedCount)
                Divider()
                voiceRow(status)
            }
            .padding(.horizontal, 16)
            .background(card)
            if let notice = status.notice, !notice.isEmpty {
                noticeRow(notice)
            } else if !status.available {
                noticeRow(L("当前朗读引擎不支持章节缓存。"))
            }
            if !showsSelectionBar, let message = errorMessage { errorRow(message) }
            if status.running { jobControls(status) }
            if status.available {
                if inlineDisclosure && showsSelectionBar { disclosure(status) }
                VStack(spacing: 6) {
                    NativeFilterPicker(selection: $showCacheList, options: [
                        (false, L("全部"), "list.bullet"), (true, L("缓存列表"), "arrow.down.circle")
                    ])
                    .accessibilityIdentifier("reader.speech.cache.filter")
                    if !showCacheList && !running && cachedCount < status.chapters.count {
                        quickSelection(status)
                    } else if showCacheList && status.playbackActive == true && status.hasAudio {
                        Text(L("请先停止听书，再管理缓存。"))
                            .font(NativeTheme.font(13, relativeTo: .footnote))
                            .foregroundStyle(NativeTheme.secondary)
                            .padding(.top, 6)
                    }
                }
                if showCacheList && !running && status.onlineEngine != true && status.chapters.contains(where: \.retryable) {
                    disclosure(status)
                }
                if showCacheList, case .start = action, !status.running {
                    ProgressView(L("正在准备章节缓存…")).frame(maxWidth: .infinity)
                } else {
                    chapterList(status, chapters: showCacheList ? cacheEntries(status) : status.chapters)
                }
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    private var card: some View {
        NativeGroupedRowBackground(colorfulMode: store.isColorfulModeActive)
            .clipShape(RoundedRectangle(cornerRadius: 20, style: .continuous))
    }

    private func bookSummary(_ status: NativeSpeechCacheStatus, count: Int) -> some View {
        HStack(spacing: 14) {
            if let book = store.readerBook { BookCover(book: book, width: 54, height: 78) }
            VStack(alignment: .leading, spacing: 6) {
                Text(store.readerBook?.title ?? store.session.state.title)
                    .font(NativeTheme.font(18, relativeTo: .headline).weight(.semibold))
                    .lineLimit(2)
                if status.available {
                    Label(L("当前音色已缓存 {0} / {1} 章", count, status.chapters.count), systemImage: "arrow.down.circle")
                        .foregroundStyle(count > 0 ? NativeTheme.success : NativeTheme.secondary)
                }
                if let bytes = status.cachedBytes, bytes > 0 {
                    Text(L("本书听书缓存共 {0}", ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)))
                        .foregroundStyle(NativeTheme.secondary)
                }
            }
            .font(NativeTheme.font(13, relativeTo: .footnote))
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.vertical, 16)
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("reader.speech.cache.summary")
    }

    private func voiceRow(_ status: NativeSpeechCacheStatus) -> some View {
        let details = [status.engineName, status.modelName].filter { !$0.isEmpty }
        let voice = status.voiceName.isEmpty ? L("语音") : status.voiceName
        return Button { onVoice?() } label: {
            HStack(spacing: 12) {
                Image(systemName: "waveform")
                    .font(.system(size: 16, weight: .medium))
                    .frame(width: 34, height: 34)
                    .background(NativeTheme.ink.opacity(0.065), in: Circle())
                VStack(alignment: .leading, spacing: 3) {
                    Text(voice).font(NativeTheme.font(15).weight(.medium)).lineLimit(2)
                    if !details.isEmpty {
                        Text(details.joined(separator: " · "))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
                if onVoice != nil && !busy {
                    Image(systemName: "chevron.right").font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(NativeTheme.muted)
                }
            }
            .padding(.vertical, 11)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(onVoice == nil || busy)
        .accessibilityLabel(Text(([L("当前朗读配置"), voice] + details).joined(separator: " · ")))
        .accessibilityIdentifier("reader.speech.cache.voice")
    }

    private func noticeRow(_ message: String) -> some View {
        HStack(spacing: 12) {
            Label(message, systemImage: "info.circle").frame(maxWidth: .infinity, alignment: .leading)
            if !running {
                Button(L("刷新")) { action = .refresh }
                    .disabled(busy)
                    .accessibilityIdentifier("reader.speech.cache.refresh")
            }
        }
        .font(NativeTheme.font(13, relativeTo: .footnote))
        .foregroundStyle(NativeTheme.secondary)
    }

    private func quickSelection(_ status: NativeSpeechCacheStatus) -> some View {
        let pending = status.chapters.filter { !$0.cached }
        let start = status.chapters.firstIndex { $0.id == status.currentChapterId } ?? 0
        let remaining = status.chapters[start...].filter { !$0.cached }
        let limited = pending.count > status.limit
        return ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 8) {
                Text(L("从本章起")).foregroundStyle(NativeTheme.secondary)
                ForEach([5, 10], id: \.self) { count in
                    quickButton(L("{0} 章", count), id: String(count)) {
                        selected = Set(remaining.prefix(min(count, status.limit)).map(\.id))
                        quickSelectionTarget = remaining.first?.id
                    }
                    .disabled(remaining.isEmpty)
                }
                Divider().frame(height: 16)
                quickButton(limited ? L("全选（最多 {0} 章）", status.limit) : L("全选"), id: "all") {
                    selected = Set(pending.prefix(status.limit).map(\.id))
                }
            }
            .font(NativeTheme.font(13, relativeTo: .footnote))
        }
        .disabled(!canSelect(status))
    }

    private func quickButton(_ title: String, id: String, perform: @escaping () -> Void) -> some View {
        Button(action: perform) {
            Text(title)
                .padding(.horizontal, 12)
                .frame(minHeight: 31)
                .background(NativeTheme.ink.opacity(0.065), in: Capsule())
                .frame(minWidth: 44, minHeight: 44)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityIdentifier("reader.speech.cache.quick.\(id)")
    }

    private func cacheEntries(_ status: NativeSpeechCacheStatus) -> [NativeSpeechCacheChapter] {
        // Pin the batch, not the working chapter: finishing a chapter must not
        // move rows beneath the user's finger or bury the job under old audio.
        let entries = status.chapters.filter(\.inCacheList)
        return entries.filter { batchIDs.contains($0.id) } + entries.filter { !batchIDs.contains($0.id) }
    }

    @ViewBuilder private func chapterList(_ status: NativeSpeechCacheStatus, chapters: [NativeSpeechCacheChapter]) -> some View {
        if chapters.isEmpty {
            VStack(spacing: 12) {
                Image(systemName: "headphones").font(.system(size: 30, weight: .light))
                if showCacheList && status.hasAudio {
                    Text(L("当前朗读设置下暂无完整缓存"))
                    Text(L("本书还有其他音色、其他朗读设置或未缓存成整章的音频。"))
                        .font(NativeTheme.font(13, relativeTo: .footnote))
                        .multilineTextAlignment(.center)
                    Button(L("管理听书缓存")) { managingAudio = true }
                        .buttonStyle(.bordered).disabled(!canDelete(status))
                        .accessibilityIdentifier("reader.speech.cache.manageAudio")
                } else {
                    Text(showCacheList ? L("当前音色暂无缓存") : L("本书没有可缓存的章节。"))
                }
            }
            .foregroundStyle(NativeTheme.secondary)
            .frame(maxWidth: .infinity)
            .padding(.vertical, 42)
        } else {
            LazyVStack(spacing: 0) {
                ForEach(chapters) { chapter in
                    Group {
                        if showCacheList { cacheRow(status, chapter: chapter) }
                        else { chapterRow(status, chapter: chapter) }
                    }.id(chapter.id)
                    if chapter.id != chapters.last?.id { Divider().padding(.leading, 48) }
                }
            }
            .background(card)
        }
    }

    private func chapterRow(_ status: NativeSpeechCacheStatus, chapter: NativeSpeechCacheChapter) -> some View {
        let checked = selected.contains(chapter.id)
        let current = status.currentChapterId == chapter.id
        let working = status.running && status.workingChapterId == chapter.id
        let detail = [chapter.stateTitle, chapter.paragraphProgress ?? ""].filter { !$0.isEmpty }.joined(separator: " · ")
        let value = chapter.cached ? L("已可离线播放") : (detail.isEmpty && working ? L("正在缓存") : detail)
        return Button {
            if checked { selected.remove(chapter.id) }
            else { selected.insert(chapter.id) }
        } label: {
            HStack(spacing: 12) {
                Group {
                    if chapter.cached {
                        Image(systemName: "arrow.down.circle.fill").foregroundStyle(NativeTheme.success)
                    } else if working {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                            .foregroundStyle(checked ? NativeTheme.ink : NativeTheme.faint)
                    }
                }
                .font(.system(size: 20))
                .frame(width: 22)
                VStack(alignment: .leading, spacing: 4) {
                    Text(chapter.title).font(NativeTheme.font(15).weight(current ? .semibold : .regular))
                    if !chapter.cached && !detail.isEmpty {
                        Text(detail).font(NativeTheme.font(12, relativeTo: .caption)).monospacedDigit()
                            .foregroundStyle(chapter.state == "failed" ? NativeTheme.warning : NativeTheme.secondary)
                    }
                }
                .multilineTextAlignment(.leading)
                .frame(maxWidth: .infinity, alignment: .leading)
                if current {
                    Text(L("本章"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                        .padding(.horizontal, 8).padding(.vertical, 4)
                        .background(NativeTheme.ink.opacity(0.065), in: Capsule())
                        .fixedSize()
                }
            }
            .padding(.vertical, 10)
            .frame(minHeight: 52)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(chapter.cached || !canSelect(status) || (!checked && selected.count >= status.limit))
        .accessibilityLabel(Text(chapter.title))
        .accessibilityValue(Text([current ? L("本章") : "", value, checked ? L("已选择") : ""]
            .filter { !$0.isEmpty }.joined(separator: " · ")))
        .accessibilityAddTraits(checked ? .isSelected : [])
        .accessibilityIdentifier("reader.speech.cache.chapter.\(chapter.id)")
        .padding(.leading, 14).padding(.trailing, 16)
    }

    @ViewBuilder private func cacheIcon(_ chapter: NativeSpeechCacheChapter) -> some View {
        if chapter.cached {
            Image(systemName: "checkmark.circle.fill").foregroundStyle(NativeTheme.success)
        } else if chapter.state == "failed" {
            Image(systemName: "exclamationmark.circle").foregroundStyle(NativeTheme.warning)
        } else if chapter.state == "cancelled" {
            Image(systemName: "xmark.circle").foregroundStyle(NativeTheme.secondary)
        } else if chapter.state == "queued" {
            Image(systemName: "clock").foregroundStyle(NativeTheme.secondary)
        } else {
            ProgressView().controlSize(.small)
        }
    }

    private func cacheRow(_ status: NativeSpeechCacheStatus, chapter: NativeSpeechCacheChapter) -> some View {
        HStack(spacing: 12) {
            cacheIcon(chapter).font(.system(size: 19)).frame(width: 22).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 5) {
                Text(chapter.title).font(NativeTheme.font(15).weight(.medium))
                Text(chapter.stateTitle)
                    .foregroundStyle(chapter.state == "failed" ? NativeTheme.warning : NativeTheme.secondary)
                    .accessibilityIdentifier("reader.speech.cache.state.\(chapter.id)")
                if let progress = chapter.paragraphProgress {
                    Text(progress).monospacedDigit()
                        .accessibilityIdentifier("reader.speech.cache.paragraphs.\(chapter.id)")
                }
                if chapter.retryable, let message = chapter.error, !message.isEmpty {
                    Text(message).foregroundStyle(NativeTheme.warning)
                        .accessibilityIdentifier("reader.speech.cache.error.\(chapter.id)")
                }
            }
            .font(NativeTheme.font(13, relativeTo: .footnote))
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            if chapter.cached {
                Button {
                    if let id = status.configurationId {
                        confirmation = .deleteChapter(chapter.id, title: chapter.title, configuration: id)
                    }
                } label: {
                    Image(systemName: "trash").font(.system(size: 16))
                        .foregroundStyle(NativeTheme.secondary)
                        .frame(width: 44, height: 44).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(!canDelete(status))
                .accessibilityLabel(Text(L("删除") + " · " + chapter.title))
                .accessibilityIdentifier("reader.speech.cache.delete.\(chapter.id)")
            } else if chapter.retryable {
                Button {
                    start([chapter.id], status: status, retry: true)
                } label: {
                    Text(L("重试")).font(NativeTheme.font(14).weight(.semibold))
                        .frame(minWidth: 44, minHeight: 44).contentShape(Rectangle())
                }
                .disabled(!canStart(status))
                .accessibilityLabel(Text(L("重试") + " · " + chapter.title))
                .accessibilityIdentifier("reader.speech.cache.retry.\(chapter.id)")
            }
        }
        .padding(.vertical, 11).padding(.leading, 14).padding(.trailing, 8)
    }

    private func managementMenu(_ status: NativeSpeechCacheStatus) -> some View {
        Menu {
            Button { managingAudio = true } label: {
                Label(L("管理听书缓存"), systemImage: "headphones")
            }
            Button(role: .destructive) {
                if let id = status.configurationId { confirmation = .clearBook(configuration: id) }
            } label: {
                Label(L("清空本书所有音色缓存"), systemImage: "trash")
            }
            .disabled(!canDelete(status) || !status.hasAudio)
            .accessibilityIdentifier("reader.speech.cache.clear")
        } label: {
            Image(systemName: "ellipsis.circle")
        }
        .disabled(!canDelete(status) || !status.hasAudio)
        .accessibilityLabel(L("管理缓存"))
        .accessibilityIdentifier("reader.speech.cache.manage")
    }

    private var errorMessage: String? {
        if let localError { return localError }
        guard let snapshot, let message = snapshot.error, !message.isEmpty else { return nil }
        if showCacheList && snapshot.chapters.contains(where: { $0.retryable && $0.error == message }) { return nil }
        return message
    }

    private func errorRow(_ message: String) -> some View {
        HStack {
            Label(message, systemImage: "exclamationmark.circle")
                .foregroundStyle(NativeTheme.warning)
                .accessibilityIdentifier("reader.speech.cache.error")
            if localError != nil {
                Spacer(minLength: 0)
                Button(L("重试")) { action = .refresh }.disabled(action != nil)
            }
        }
        .font(NativeTheme.font(13, relativeTo: .footnote))
    }

    private func selectionBar(_ status: NativeSpeechCacheStatus) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            if let message = errorMessage { errorRow(message) }
            if !inlineDisclosure { disclosure(status) }
            startControls(status)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .modifier(NativeLiquidGlassSurface.readerToolbar(
            shape: RoundedRectangle(cornerRadius: 26, style: .continuous), compact: true))
        .padding(.horizontal, 12).padding(.vertical, 8)
    }

    private var onlineDisclosure: String {
        L("缓存仅保存在此设备，并对应当前模型与音色。生成时，所选章节的文字会发送给 Fish Audio，可能消耗供应商配额或产生费用。")
    }

    private func disclosure(_ status: NativeSpeechCacheStatus) -> some View {
        Text(status.onlineEngine == true
             ? onlineDisclosure
             : L("系统语音在设备上生成音频，不上传书籍文字。离线播放使用本机缓存。"))
            .font(NativeTheme.font(12, relativeTo: .caption))
            .foregroundStyle(NativeTheme.secondary)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func jobControls(_ status: NativeSpeechCacheStatus) -> some View {
        HStack(spacing: 14) {
            VStack(alignment: .leading, spacing: 8) {
                if status.total > 0, let fraction = status.meter.fraction {
                    ProgressView(value: fraction) {
                        HStack {
                            Text(L("正在缓存：{0} / {1} 章", status.completed, status.total))
                            Spacer(minLength: 4)
                            Text(status.meter.label).monospacedDigit()
                        }
                    }
                } else { ProgressView(L("正在准备章节缓存…")) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityIdentifier("reader.speech.cache.progress")
            Button(L("取消缓存"), role: .cancel) { action = .cancel }
                .frame(minHeight: 44)
                .disabled(action != nil)
                .accessibilityIdentifier("reader.speech.cache.cancel")
        }
    }

    private func start(_ chapters: [Int], status: NativeSpeechCacheStatus, retry: Bool = false) {
        guard canStart(status), let id = status.configurationId, !chapters.isEmpty, chapters.count <= status.limit else { return }
        let online = status.onlineEngine == true
        let request = Action.start(chapters, online: online, configuration: id,
                                   stopPlayback: status.requiresStop == true)
        // A row's Retry button is not itself consent to send text to a provider.
        if status.requiresStop == true || (retry && online) { confirmation = request }
        else { action = request }
    }

    private func startControls(_ status: NativeSpeechCacheStatus) -> some View {
        let online = status.onlineEngine == true
        let retry = status.chapters.contains { $0.retryable && selected.contains($0.id) }
        let disabled = !canStart(status)
        return HStack(spacing: 8) {
            Button { selected.removeAll() } label: {
                Image(systemName: "xmark.circle").font(.system(size: 21))
                    .frame(width: 44, height: 44).contentShape(Rectangle())
            }
            .disabled(busy)
            .accessibilityLabel(L("取消全选"))
            .accessibilityIdentifier("reader.speech.cache.quick.clear")
            Button {
                start(selected.sorted(), status: status)
            } label: {
                HStack(spacing: 8) {
                    if case .start = action {
                        ProgressView().controlSize(.small)
                        Text(L("正在准备章节缓存…"))
                    } else {
                        Image(systemName: retry ? "arrow.clockwise" : "arrow.down.to.line")
                        Text((retry ? L("重试") + " · " : "") + startTitle(online: online))
                    }
                }
                .font(NativeTheme.font(15).weight(.semibold))
                .multilineTextAlignment(.center)
                .padding(.horizontal, 10).padding(.vertical, 10)
                .frame(maxWidth: .infinity, minHeight: 46)
                .foregroundStyle(disabled ? NativeTheme.muted : NativeTheme.page)
                .background(disabled ? NativeTheme.ink.opacity(0.08) : NativeTheme.ink, in: Capsule())
            }
            .buttonStyle(.plain)
            .disabled(disabled)
            .accessibilityIdentifier("reader.speech.cache.start")
        }
    }

    private func startTitle(online: Bool) -> String {
        online ? L("发送并缓存所选章节（{0} 章）", selected.count) : L("缓存所选章节（{0} 章）", selected.count)
    }

    private var confirmationTitle: String {
        switch confirmation {
        case .start(_, _, _, let stop): return stop ? L("停止听书并缓存？") : L("重新发送并缓存？")
        case .deleteChapter: return L("删除本章缓存？")
        case .clearBook: return L("清空本书所有音色缓存？")
        default: return ""
        }
    }

    @ViewBuilder private func confirmationMessage(_ request: Action) -> some View {
        switch request {
        case .start(let ids, let online, _, let stop):
            let title = ids.count == 1 ? snapshot?.chapters.first(where: { $0.id == ids.first })?.title : nil
            Text([title, stop ? L("开始缓存所选章节将停止当前播放。") : nil, online ? onlineDisclosure : nil]
                .compactMap { $0 }.joined(separator: "\n\n"))
        case .deleteChapter(_, let title, _):
            if snapshot?.onlineEngine == true {
                Text(L("仅删除「{0}」在当前音色下的离线音频。重新生成在线语音可能产生费用。", title))
            } else {
                Text(L("仅删除「{0}」在当前音色下的离线音频。", title))
            }
        case .clearBook:
            Text(L("将删除本书所有音色的听书缓存，保留书籍和阅读进度。重新生成在线语音可能产生费用。"))
        default: EmptyView()
        }
    }

    private var confirmationDeleteTitle: String {
        if case .clearBook = confirmation { return L("清空") }
        return L("删除")
    }

    @ViewBuilder private func confirmationButtons(_ request: Action) -> some View {
        switch request {
        case .start(_, let online, let configuration, let stop):
            Button(stop ? L("停止并缓存") : L("发送并缓存")) {
                guard let snapshot, canStart(snapshot), snapshot.configurationId == configuration,
                      (snapshot.requiresStop == true) == stop, (snapshot.onlineEngine == true) == online else { return }
                action = request
            }
            .accessibilityIdentifier(stop ? "reader.speech.cache.stopPlayback" : "reader.speech.cache.confirmRetry")
        case .deleteChapter(_, _, let configuration), .clearBook(let configuration):
            Button(confirmationDeleteTitle, role: .destructive) {
                guard let snapshot, canDelete(snapshot), snapshot.configurationId == configuration else { return }
                action = request
            }
        default: EmptyView()
        }
    }

    private func apply(_ value: NativeSpeechCacheStatus) {
        // Never carry consent or selection across a reader, model or voice change.
        if let previous = snapshot,
           [previous.configurationId, previous.engineName, previous.modelName, previous.voiceName] !=
            [value.configurationId, value.engineName, value.modelName, value.voiceName] {
            selected.removeAll()
            batchIDs.removeAll()
            confirmation = nil
        }
        lastProgress = nil
        if value.running {
            if snapshot == nil { showCacheList = true }
            batchIDs = Set(value.chapters.lazy.filter(\.active).map(\.id))
        } else if batchIDs.isEmpty {
            batchIDs = Set(value.chapters.lazy.filter(\.retryable).map(\.id))
        }
        if value.running || value.playbackActive != snapshot?.playbackActive { confirmation = nil }
        selected.formIntersection(value.chapters.lazy.filter { !$0.cached }.map(\.id))
        if selected.count > value.limit { selected.removeAll() }
        snapshot = value
    }

    private func refreshProgress() async {
        guard let configuration = snapshot?.configurationId else { await refresh(); return }
        let expected = revision
        do {
            let progress: NativeSpeechCacheProgress = try await store.request(
                "reader.speechCacheProgress", ["expectedConfigurationId": configuration], timeoutNanoseconds: 10_000_000_000)
            guard !Task.isCancelled, revision == expected, action == nil, running else { return }
            // Revalidate manifests and controls once at the end. Until that
            // snapshot arrives, never enable a retry or deletion on stale data.
            guard progress.running, progress.configurationId == configuration else { await refresh(); return }
            if localError != nil { localError = nil }
            guard lastProgress != progress else { return }
            lastProgress = progress
            snapshot?.mergeRunningBatch(progress)
        } catch {
            guard !Task.isCancelled, revision == expected else { return }
            localError = error.localizedDescription
        }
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
        do {
            let value: NativeSpeechCacheStatus
            switch request {
            case .refresh:
                await refresh()
                return
            case .start(let chapters, let online, let configuration, let stopPlayback):
                // This flag records the explicit send action, not privacy permission.
                // The reader authorizes, validates and (only if confirmed) stops playback.
                var args: [String: Any] = ["chapterIndexes": chapters, "confirmedOnline": online,
                                           "expectedConfigurationId": configuration]
                if stopPlayback { args["stopPlayback"] = true }
                let result: NativeSpeechCacheStart = try await store.request("reader.speechCacheStart", args)
                guard !Task.isCancelled, let id = result.startedJobId, !id.isEmpty else { return }
                selected.removeAll()
                batchIDs = Set(chapters)
                showCacheList = true
                onStarted(id)
                await refresh()
                return
            case .cancel:
                value = try await store.request("reader.speechCacheCancel", timeoutNanoseconds: 10_000_000_000)
            case .deleteChapter(let chapter, _, let configuration):
                value = try await store.request("reader.speechCacheDelete", [
                    "expectedConfigurationId": configuration, "confirmed": true, "chapterIndex": chapter
                ])
            case .clearBook(let configuration):
                value = try await store.request("reader.speechCacheDelete", [
                    "expectedConfigurationId": configuration, "confirmed": true, "allVoices": true
                ])
            }
            guard !Task.isCancelled else { return }
            apply(value)
        } catch {
            guard !Task.isCancelled else { return }
            localError = error.localizedDescription
        }
    }
}
