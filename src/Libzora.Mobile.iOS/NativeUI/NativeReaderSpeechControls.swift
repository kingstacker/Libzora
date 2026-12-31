import SwiftUI

extension ReaderSnapshot {
    var speechActive: Bool { speechState != 0 && speechState != 4 }
    var speechPaused: Bool { speechState == 3 }
}

/// The picker owns detailed progress. While reading, follow just the accepted
/// batch, including jobs that finished before the sheet dismissed.
struct NativeSpeechCacheObserver: ViewModifier {
    let store: NativeStore
    let sessionID: String
    let suspended: Bool
    @Binding var pendingID: String?
    @Binding var job: NativeSpeechCacheJob?
    // Like the speech dock, use UIKit activity: the hosted reader's SwiftUI
    // scenePhase can remain inactive even after a sheet has been dismissed.
    @State private var appActive = UIApplication.shared.applicationState == .active

    func body(content: Content) -> some View {
        let activeID = suspended || !appActive ? nil : pendingID
        return content.task(id: activeID) {
            guard let id = activeID else { return }
            // Allow the dismissal animation to reveal the reader's toast layer.
            try? await Task.sleep(nanoseconds: 400_000_000)
            while !Task.isCancelled, pendingID == id, store.session.appearanceSessionId == sessionID {
                do {
                    let current: NativeSpeechCacheJob = try await store.request(
                        "reader.speechCacheJob", ["sessionId": sessionID], timeoutNanoseconds: 10_000_000_000)
                    guard !Task.isCancelled, pendingID == id, store.session.appearanceSessionId == sessionID else { return }
                    let outcome = current.outcome(for: id)
                    if outcome != .running {
                        job = nil
                        pendingID = nil
                        if outcome == .completed {
                            store.showToast(L("听书缓存完成，共 {0} 章", current.total), success: true)
                        } else if outcome == .failed {
                            store.showToast(L("听书缓存未完成，请查看缓存列表。"))
                        }
                        return
                    }
                    if job != current { job = current }
                } catch {
                    // A transient bridge timeout does not mean the reader's job failed.
                    if Task.isCancelled { return }
                }
                try? await Task.sleep(nanoseconds: 1_000_000_000)
            }
        }
        .onAppear { appActive = UIApplication.shared.applicationState == .active }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            appActive = true
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
            appActive = false
        }
    }
}

/// Presentation is independent of playback. Only the central play button can
/// start a session; collapsing the player never changes the audio state.
struct NativeReaderSpeechControls: View {
    let store: NativeStore
    let reader: ReaderSnapshot
    let book: LibraryBook
    let cacheJob: NativeSpeechCacheJob?
    let presented: Bool
    let showingSettings: Bool
    let suspended: Bool
    let expand: () -> Void
    let collapse: () -> Void
    let contents: () -> Void
    let settings: () -> Void
    let offline: (() -> Void)?
    @Environment(\.locale) private var uiLocale
    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver
    @Environment(\.accessibilitySwitchControlEnabled) private var switchControl
    @Environment(\.dynamicTypeSize) private var typeSize
    @GestureState private var dragOffset: CGFloat = 0
    @GestureState private var touchingBar = false
    @State private var docked = false
    // This UIKit-hosted reader's SwiftUI scenePhase can remain inactive while visible.
    @State private var appActive = UIApplication.shared.applicationState == .active
    @State private var previewProgress: Double?
    @State private var starting = false
    @State private var idleSpeed: Double?
    @State private var voiceName = ""
    @State private var showingSpeeds = false
    @State private var showingTimer = false

    private var speed: Double { reader.speechActive ? reader.speechSpeed : idleSpeed ?? reader.speechSpeed }
    private var progress: Double { previewProgress ?? min(100, max(0, reader.progress)) }
    private var isSpeaking: Bool { reader.speechActive && !reader.speechPaused }
    private var speedModified: Bool { abs(speed - 1.0) >= 0.05 }
    private var shortVoiceLabel: String {
        let short = NativeReaderSpeechFormatting.compactVoiceLabel(voiceName)
        return short.isEmpty ? L("音色") : short
    }
    private var subtitleLine: String {
        if reader.chapter.isEmpty { return book.authors }
        return book.authors.isEmpty ? book.title : "\(book.title) · \(book.authors)"
    }
    private var timerBadge: String? {
        if reader.speechSleepAfterChapter { return L("本章") }
        if reader.speechSleepMinutesRemaining > 0 { return L("{0} 分钟", reader.speechSleepMinutesRemaining) }
        return nil
    }

    var body: some View {
        let _ = uiLocale
        let dockPolicy = NativeReaderSpeechDockPolicy(
            speechState: reader.speechState, presented: presented, hasCacheJob: cacheJob != nil,
            needsPersistentControls: voiceOver || switchControl,
            suspended: suspended || !appActive || touchingBar, docked: docked)
        ZStack(alignment: .bottomTrailing) {
            if dockPolicy == .edge {
                edgeButton
                    .transition(reduceMotion ? .opacity : .move(edge: .trailing).combined(with: .opacity))
            } else {
                Group {
                    if presented {
                        player
                            .offset(y: reduceMotion ? 0 : dragOffset)
                            .transition(reduceMotion ? .opacity : .move(edge: .bottom).combined(with: .opacity))
                    } else {
                        miniBar.transition(.opacity)
                    }
                }
                .padding(.horizontal, 8)
                .frame(maxWidth: 540)
                .frame(maxWidth: .infinity)
            }
        }
        .frame(maxWidth: .infinity, alignment: .trailing)
        .buttonStyle(NativeGlassToolbarButtonStyle())
        .padding(.bottom, 8)
        .animation(reduceMotion ? nil : .easeInOut(duration: 0.25), value: dockPolicy == .edge)
        .onAppear { appActive = UIApplication.shared.applicationState == .active }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            appActive = true
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
            appActive = false
        }
        .onChange(of: dockPolicy) { if $0 == .pinned { docked = false } }
        .task(id: dockPolicy) {
            guard dockPolicy == .countdown else { return }
            do { try await Task.sleep(nanoseconds: NativeReaderSpeechDockPolicy.delayNanoseconds) }
            catch { return }
            guard !Task.isCancelled else { return }
            docked = true
        }
    }

    private var playerBody: some View {
        VStack(spacing: 12) {
            bookSummary
            progressControl
            transport
            tools
        }
        .padding(.horizontal, 18)
        .padding(.top, 2)
        .padding(.bottom, 14)
    }

    private var player: some View {
        VStack(spacing: 0) {
            header
            if #available(iOS 16.0, *) {
                ViewThatFits(in: .vertical) {
                    playerBody.fixedSize(horizontal: false, vertical: true)
                    ScrollView(showsIndicators: false) { playerBody }
                }
            } else {
                ScrollView(showsIndicators: false) { playerBody }
                    .frame(maxHeight: typeSize.isAccessibilitySize ? nil : 380)
            }
        }
        .modifier(NativeLiquidGlassSurface.readerToolbar(
            shape: RoundedRectangle(cornerRadius: 28, style: .continuous), compact: true))
        .accessibilityElement(children: .contain)
        .accessibilityAddTraits(.isModal)
        .accessibilityAction(.escape, collapse)
        .accessibilityIdentifier("reader.speech.player")
        .task(id: showingSettings) {
            guard !showingSettings else { return }
            // The reader snapshot only loads saved speed on first playback.
            // Reading settings does not preview a voice or synthesize text.
            guard let snapshot: SpeechSnapshot = try? await store.request("settings.speech.get"),
                  !Task.isCancelled else { return }
            idleSpeed = snapshot.settings.speed
            if snapshot.provider == "fish-audio" {
                voiceName = (snapshot.fishVoices + snapshot.customVoices)
                    .first(where: { $0.id == snapshot.fishVoice }).map { L($0.name) } ?? "Fish Audio"
            } else {
                voiceName = snapshot.voices.first(where: { $0.id == snapshot.systemVoice })?.name
                    ?? (snapshot.detectedLanguage == "en" ? L("系统默认（英文）") : L("系统默认（中文）"))
            }
        }
        .onChange(of: reader.speechSpeed) { idleSpeed = $0 }
        .onDisappear { previewProgress = nil }
    }

    private var collapseDragGesture: some Gesture {
        DragGesture(minimumDistance: 10, coordinateSpace: .global)
            .updating($dragOffset) { value, offset, _ in offset = max(0, value.translation.height) }
            .onEnded { value in
                if value.translation.height > 64 || value.predictedEndTranslation.height > 145 { collapse() }
            }
    }

    private var header: some View {
        Button(action: collapse) {
            Capsule()
                .fill(NativeTheme.ink.opacity(0.24))
                .frame(width: 36, height: 4.5)
                .frame(maxWidth: .infinity)
                .frame(height: 24)
                .contentShape(Rectangle())
        }
        .accessibilityLabel(L("收起朗读控制"))
        .accessibilityIdentifier("reader.speech.collapse")
        .simultaneousGesture(collapseDragGesture)
    }

    private var bookSummary: some View {
        HStack(alignment: .center, spacing: 12) {
            BookCover(book: book,
                      width: typeSize.isAccessibilitySize ? 38 : 42,
                      height: typeSize.isAccessibilitySize ? 52 : 58)
            VStack(alignment: .leading, spacing: 3) {
                Text(reader.chapter.isEmpty ? book.title : reader.chapter)
                    .font(NativeTheme.font(16, relativeTo: .headline).weight(.semibold))
                    .foregroundStyle(NativeTheme.ink)
                    .lineLimit(typeSize.isAccessibilitySize ? 2 : 1)
                    .accessibilityIdentifier("reader.speech.chapter")
                if !subtitleLine.isEmpty {
                    Text(subtitleLine)
                        .font(NativeTheme.font(12.5, relativeTo: .footnote))
                        .foregroundStyle(NativeTheme.secondary)
                        .lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            HStack(spacing: 6) {
                voiceChip
                if reader.speechActive { compactStopButton }
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(collapseDragGesture)
    }

    private var voiceChip: some View {
        Button(action: settings) {
            HStack(spacing: 4) {
                NativeSpeechWaveformIcon(active: isSpeaking, size: 11, weight: .semibold, reduceMotion: reduceMotion)
                Text(shortVoiceLabel)
                    .font(NativeTheme.font(12.5, relativeTo: .footnote).weight(.medium))
                    .lineLimit(1)
                Image(systemName: "chevron.down")
                    .font(.system(size: 8.5, weight: .bold))
                    .foregroundStyle(NativeTheme.secondary)
            }
            .foregroundStyle(NativeTheme.ink)
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .frame(minHeight: 32)
            .background(NativeTheme.ink.opacity(0.065), in: Capsule())
            .frame(maxWidth: typeSize.isAccessibilitySize ? 140 : 112)
            .contentShape(Capsule())
        }
        .accessibilityLabel(L("朗读设置"))
        .accessibilityValue(voiceName)
        .accessibilityIdentifier("reader.speech.settings")
    }

    private var compactStopButton: some View {
        Button { run("speechStop") } label: {
            Image(systemName: "stop.fill")
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundStyle(NativeTheme.ink)
                .frame(width: 32, height: 32)
                .background(NativeTheme.ink.opacity(0.065), in: Circle())
                .contentShape(Circle())
        }
        .accessibilityLabel(L("停止朗读"))
        .accessibilityIdentifier("reader.speech.stop")
    }

    private var progressControl: some View {
        VStack(spacing: 1) {
            NativeSpeechScrubber(
                progress: progress,
                reduceMotion: reduceMotion,
                onPreview: { previewProgress = $0 },
                onCommit: { target in
                    previewProgress = nil
                    run("seek", ["progress": target])
                }
            )
            HStack(spacing: 8) {
                Text(reader.speechActive ? reader.speechStatus : (voiceName.isEmpty ? L("阅读进度") : voiceName))
                    .lineLimit(1)
                    .accessibilityIdentifier("reader.speech.status")
                Spacer(minLength: 0)
                Text("\(progress, specifier: "%.1f")%").layoutPriority(1)
            }
            .font(NativeTheme.font(12, relativeTo: .caption).monospacedDigit())
            .foregroundStyle(NativeTheme.secondary)
        }
    }

    private var transport: some View {
        HStack(spacing: 0) {
            iconButton("backward.end.fill", L("上一章或上一页"), "reader.speech.previousChapter", size: 17) {
                run("chapter", ["direction": -1])
            }
            Spacer(minLength: 0)
            skipButton(previous: true)
            Spacer(minLength: 0)
            Button(action: togglePlayback) {
                ZStack {
                    Circle()
                        .fill(NativeTheme.ink)
                        .shadow(color: .black.opacity(colorScheme == .dark ? 0.28 : 0.14), radius: 8, y: 3)
                    if starting && !reader.speechActive {
                        ProgressView().tint(NativeTheme.surface)
                    } else {
                        Image(systemName: playbackSymbol)
                            .font(.system(size: 21, weight: .semibold))
                            .foregroundStyle(NativeTheme.surface)
                            .offset(x: playbackSymbol == "play.fill" ? 1.5 : 0)
                    }
                }
                .frame(width: 54, height: 54)
                .contentShape(Circle())
            }
            .disabled(starting && !reader.speechActive)
            .accessibilityLabel(playbackLabel)
            .accessibilityIdentifier(reader.speechActive ? "reader.speech.pause" : "reader.speech.play")
            Spacer(minLength: 0)
            skipButton(previous: false)
            Spacer(minLength: 0)
            iconButton("forward.end.fill", L("下一章或下一页"), "reader.speech.nextChapter", size: 17) {
                run("chapter", ["direction": 1])
            }
        }
        .frame(maxWidth: 340)
    }

    private func skipButton(previous: Bool) -> some View {
        let index = reader.speechSegmentIndex
        let enabled = reader.speechActive && index > 0 && (previous ? index > 1 : index < reader.speechSegmentCount)
        return iconButton(previous ? "gobackward" : "goforward", previous ? L("上一段") : L("下一段"),
                          previous ? "reader.speech.previous" : "reader.speech.next", size: 20) {
            run("speechSkip", ["direction": previous ? -1 : 1])
        }
        .disabled(!enabled)
        .opacity(enabled ? 1 : 0.36)
    }

    private var tools: some View {
        let slotCount = offline == nil ? 3 : 4
        let columns = Array(repeating: GridItem(.flexible(), spacing: 6),
                            count: typeSize.isAccessibilitySize ? 2 : slotCount)
        return LazyVGrid(columns: columns, spacing: 8) {
            Button(action: contents) {
                toolLabel(L("目录")) { Image(systemName: "list.bullet") }
            }
            .accessibilityIdentifier("reader.speech.contents")
            Button { showingSpeeds = true } label: {
                toolLabel(L("倍速"), highlighted: speedModified) {
                    Text("\(speed, specifier: "%.1f")×")
                        .font(.system(size: 16, weight: .semibold))
                        .monospacedDigit()
                        .minimumScaleFactor(0.7)
                }
            }
            .accessibilityLabel(L("切换朗读倍速"))
            .accessibilityValue(Text("\(speed, specifier: "%.1f")×"))
            .accessibilityIdentifier("reader.speech.speed")
            .modifier(NativeSpeechPicker(isPresented: $showingSpeeds, title: L("朗读语速"), options: speedOptions))
            Button { showingTimer = true } label: {
                toolLabel(timerBadge ?? L("定时"), highlighted: timerBadge != nil) {
                    Image(systemName: timerBadge == nil ? "moon.zzz" : "moon.zzz.fill")
                }
            }
            .accessibilityLabel(L("睡眠定时"))
            .accessibilityValue(timerBadge ?? "")
            .accessibilityIdentifier("reader.speech.sleep")
            .modifier(NativeSpeechPicker(isPresented: $showingTimer, title: L("睡眠定时"), options: timerOptions))
            if let offline {
                Button(action: offline) {
                    toolLabel(cacheJob.map { "\($0.completed)/\($0.total)" } ?? L("缓存"),
                              highlighted: cacheJob != nil) {
                        if let cacheJob {
                            NativeSpeechCacheRingIcon(fraction: NativeReaderSpeechFormatting.cacheFraction(
                                completed: cacheJob.completed, total: cacheJob.total))
                        } else {
                            Image(systemName: "arrow.down.circle")
                        }
                    }
                }
                .accessibilityLabel(L("离线缓存"))
                .accessibilityValue(cacheJob?.status ?? "")
                .accessibilityIdentifier("reader.speech.cache")
            }
        }
    }

    private func toolLabel<Icon: View>(_ title: String, highlighted: Bool = false, @ViewBuilder icon: () -> Icon) -> some View {
        VStack(spacing: 3) {
            icon().font(.system(size: 18, weight: .medium)).frame(height: 22)
            Text(title).font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary).lineLimit(1).minimumScaleFactor(0.75)
        }
        .padding(.vertical, 6)
        .padding(.horizontal, 4)
        .frame(maxWidth: .infinity, minHeight: 48)
        .background(highlighted ? NativeTheme.ink.opacity(0.065) : .clear,
                    in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .contentShape(Rectangle())
    }

    private var miniBar: some View {
        HStack(spacing: 0) {
            Button(action: expand) {
                HStack(spacing: 10) {
                    BookCover(book: book, width: 25, height: 34)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(reader.chapter.isEmpty ? book.title : reader.chapter)
                            .font(NativeTheme.font(14, relativeTo: .subheadline).weight(.medium))
                        HStack(spacing: 4) {
                            if isSpeaking {
                                NativeSpeechWaveformIcon(active: true, size: 10, weight: .medium, reduceMotion: reduceMotion)
                                    .accessibilityHidden(true)
                            }
                            Text(reader.speechActive ? reader.speechStatus : cacheJob?.status ?? "")
                                .font(NativeTheme.font(11, relativeTo: .caption2).monospacedDigit())
                                .accessibilityIdentifier("reader.speech.status")
                        }
                        .foregroundStyle(NativeTheme.secondary)
                    }
                    .lineLimit(1)
                }
                .frame(maxWidth: .infinity, minHeight: 48, alignment: .leading)
                .contentShape(Rectangle())
            }
            .accessibilityLabel(L("展开朗读控制"))
            .accessibilityValue(reader.speechActive ? reader.speechStatus : cacheJob?.status ?? "")
            .accessibilityHint(reader.chapter)
            .accessibilityIdentifier("reader.speech.dock")
            if let cacheJob, let offline {
                Button(action: offline) {
                    cacheProgress(cacheJob).frame(minWidth: 44, minHeight: 44).contentShape(Rectangle())
                }
                .accessibilityLabel(L("离线缓存"))
                .accessibilityValue(cacheJob.status)
                .accessibilityIdentifier("reader.speech.cache")
            }
            if reader.speechActive {
                iconButton(playbackSymbol, playbackLabel, "reader.speech.dock.pause", action: togglePlayback)
                stopButton
            }
        }
        .padding(.leading, 15)
        .padding(.trailing, 6)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: Capsule(), compact: true))
        .contentShape(Capsule())
        .simultaneousGesture(DragGesture(minimumDistance: 0)
            .updating($touchingBar) { _, touching, _ in touching = true })
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("reader.speech.bar")
    }

    private var edgeButton: some View {
        Button { docked = false } label: {
            NativeSpeechWaveformIcon(active: isSpeaking, size: 15, weight: .medium, reduceMotion: reduceMotion)
                .frame(width: 26, height: 42)
                .modifier(NativeLiquidGlassSurface.readerToolbar(shape: NativeSpeechDockShape(), compact: true))
                .frame(width: 44, height: 48, alignment: .trailing)
                .contentShape(Rectangle())
        }
        .accessibilityLabel(L("展开朗读控制"))
        .accessibilityValue(reader.speechStatus)
        .accessibilityIdentifier("reader.speech.edge")
    }

    private func cacheProgress(_ job: NativeSpeechCacheJob) -> some View {
        HStack(spacing: 4) {
            Image(systemName: "arrow.down").font(.system(size: 12, weight: .semibold))
            Text("\(job.completed)/\(job.total)")
                .font(NativeTheme.font(12, relativeTo: .caption).monospacedDigit())
                .lineLimit(1).minimumScaleFactor(0.75)
        }
        .foregroundStyle(NativeTheme.secondary)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(job.status)
    }

    private func iconButton(_ symbol: String, _ label: String, _ id: String, size: CGFloat = 18,
                            action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol).font(.system(size: size, weight: .medium))
                .frame(width: 44, height: 44).contentShape(Rectangle())
        }
        .accessibilityLabel(label)
        .accessibilityIdentifier(id)
    }

    private var stopButton: some View {
        iconButton("stop.fill", L("停止朗读"), "reader.speech.stop", size: 16) { run("speechStop") }
    }

    private var playbackSymbol: String { reader.speechActive && !reader.speechPaused ? "pause.fill" : "play.fill" }
    private var playbackLabel: String {
        if !reader.speechActive { return L("开始朗读") }
        return reader.speechPaused ? L("继续朗读") : L("暂停朗读")
    }

    private func togglePlayback() {
        if reader.speechActive { run("speechPause"); return }
        guard !starting else { return }
        starting = true
        store.perform {
            defer { starting = false }
            try await store.command("reader.speech")
        }
    }

    private func run(_ command: String, _ args: [String: Any] = [:]) {
        store.perform { try await store.command("reader.\(command)", args) }
    }

    private var speedOptions: [NativeSpeechOption] {
        [0.8, 1.0, 1.2, 1.5, 1.8, 2.0].map { rate in
            NativeSpeechOption(title: String(format: "%.1f×", rate), selected: abs(speed - rate) < 0.05) {
                store.perform {
                    try await store.command("reader.speechSpeed", ["speed": rate])
                    idleSpeed = rate
                }
            }
        }
    }

    private var timerOptions: [NativeSpeechOption] {
        var options = [15, 30, 60].map { minutes in
            NativeSpeechOption(title: L("{0} 分钟", minutes)) {
                run("speechSleep", ["minutes": minutes, "afterChapter": false])
            }
        }
        options.append(NativeSpeechOption(title: L("播完本章"), selected: reader.speechSleepAfterChapter) {
            run("speechSleep", ["minutes": 0, "afterChapter": true])
        })
        if timerBadge != nil {
            options.append(NativeSpeechOption(title: L("关闭定时"), destructive: true) {
                run("speechSleep", ["minutes": 0, "afterChapter": false])
            })
        }
        return options
    }
}

private struct NativeSpeechDockShape: Shape {
    func path(in rect: CGRect) -> Path {
        Path(UIBezierPath(roundedRect: rect, byRoundingCorners: [.topLeft, .bottomLeft],
                          cornerRadii: CGSize(width: 14, height: 14)).cgPath)
    }
}

private struct NativeSpeechWaveformIcon: View {
    let active: Bool
    let size: CGFloat
    let weight: Font.Weight
    let reduceMotion: Bool

    var body: some View {
        let icon = Image(systemName: "waveform")
            .font(.system(size: size, weight: weight))
        if #available(iOS 17.0, *), active, !reduceMotion {
            icon.symbolEffect(.variableColor.iterative.dimInactiveLayers, options: .repeating)
        } else {
            icon
        }
    }
}

private struct NativeSpeechScrubber: View {
    let progress: Double
    let reduceMotion: Bool
    let onPreview: (Double) -> Void
    let onCommit: (Double) -> Void
    @State private var scrubbing = false

    private var fraction: CGFloat { CGFloat(min(1, max(0, progress / 100))) }

    var body: some View {
        GeometryReader { proxy in
            let width = max(1, proxy.size.width)
            let trackHeight: CGFloat = scrubbing ? 6 : 3.5
            let knobSize: CGFloat = scrubbing ? 13 : 9
            let fillWidth = max(trackHeight, width * fraction)
            let knobCenter = min(width - knobSize / 2, max(knobSize / 2, width * fraction))

            ZStack(alignment: .leading) {
                Capsule()
                    .fill(NativeTheme.ink.opacity(0.14))
                    .frame(height: trackHeight)
                Capsule()
                    .fill(NativeTheme.ink)
                    .frame(width: fillWidth, height: trackHeight)
                Circle()
                    .fill(NativeTheme.ink)
                    .frame(width: knobSize, height: knobSize)
                    .shadow(color: .black.opacity(scrubbing ? 0.24 : 0.14), radius: scrubbing ? 4 : 2, y: 1)
                    .position(x: knobCenter, y: proxy.size.height / 2)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .contentShape(Rectangle())
            .animation(reduceMotion ? nil : .easeOut(duration: 0.14), value: scrubbing)
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { value in
                        if !scrubbing {
                            scrubbing = true
                            UIImpactFeedbackGenerator(style: .light).impactOccurred()
                        }
                        onPreview(NativeReaderSpeechFormatting.scrubberProgress(
                            locationX: Double(value.location.x), width: Double(width)))
                    }
                    .onEnded { value in
                        let target = NativeReaderSpeechFormatting.scrubberProgress(
                            locationX: Double(value.location.x), width: Double(width))
                        scrubbing = false
                        onCommit(target)
                    }
            )
        }
        .frame(height: 26)
        .accessibilityElement()
        .accessibilityLabel(L("阅读进度"))
        .accessibilityValue(Text("\(progress, specifier: "%.1f")%"))
        .accessibilityIdentifier("reader.speech.progress")
        .accessibilityAdjustableAction { direction in
            switch direction {
            case .increment:
                onCommit(NativeReaderSpeechFormatting.adjustedProgress(progress, delta: 5))
            case .decrement:
                onCommit(NativeReaderSpeechFormatting.adjustedProgress(progress, delta: -5))
            @unknown default:
                break
            }
        }
    }
}

private struct NativeSpeechCacheRingIcon: View {
    let fraction: Double

    var body: some View {
        ZStack {
            Circle()
                .stroke(NativeTheme.ink.opacity(0.16), lineWidth: 2)
            Circle()
                .trim(from: 0, to: CGFloat(max(0.06, fraction)))
                .stroke(NativeTheme.ink, style: StrokeStyle(lineWidth: 2, lineCap: .round))
                .rotationEffect(.degrees(-90))
            Image(systemName: "arrow.down")
                .font(.system(size: 8.5, weight: .bold))
        }
        .frame(width: 20, height: 20)
    }
}

private struct NativeSpeechOption {
    let title: String
    var selected = false
    var destructive = false
    let action: () -> Void
}

private struct NativeSpeechPicker: ViewModifier {
    @Binding var isPresented: Bool
    let title: String
    let options: [NativeSpeechOption]

    func body(content: Content) -> some View {
        if #available(iOS 16.4, *) {
            content.popover(isPresented: $isPresented, arrowEdge: .bottom) {
                VStack(spacing: 0) {
                    ForEach(options, id: \.title) { option in
                        if option.destructive { Divider() }
                        Button {
                            isPresented = false
                            option.action()
                        } label: {
                            HStack(spacing: 8) {
                                Text(option.title).font(NativeTheme.font(15).monospacedDigit())
                                Spacer(minLength: 8)
                                if option.selected { Image(systemName: "checkmark") }
                            }
                            .foregroundStyle(option.destructive ? Color.red : NativeTheme.ink)
                            .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                            .padding(.horizontal, 16)
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(option.selected ? .isSelected : [])
                    }
                }
                .padding(.vertical, 6)
                .frame(minWidth: 168)
                .presentationCompactAdaptation(.popover)
            }
        } else {
            content.confirmationDialog(title, isPresented: $isPresented, titleVisibility: .visible) {
                ForEach(options, id: \.title) { option in
                    Button(option.title, role: option.destructive ? .destructive : nil, action: option.action)
                }
            }
        }
    }
}
