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

    func body(content: Content) -> some View {
        let activeID = suspended ? nil : pendingID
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
        ZStack(alignment: .bottomLeading) {
            if dockPolicy == .edge {
                edgeButton
                    .transition(reduceMotion ? .opacity : .move(edge: .leading).combined(with: .opacity))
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
        .frame(maxWidth: .infinity, alignment: .leading)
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
        VStack(spacing: 14) {
            bookSummary
            progressControl
            transport
            Divider()
            tools
            if let offline { cacheButton(offline) }
        }
        .padding(.horizontal, 20)
        .padding(.top, 6)
        .padding(.bottom, 18)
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
                    .frame(maxHeight: typeSize.isAccessibilitySize ? nil : 480)
            }
        }
        .modifier(NativeLiquidGlassSurface.readerToolbar(
            shape: RoundedRectangle(cornerRadius: 30, style: .continuous), compact: true))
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

    private var header: some View {
        ZStack(alignment: .top) {
            Capsule().fill(NativeTheme.ink.opacity(0.22)).frame(width: 36, height: 5)
                .accessibilityHidden(true)
            HStack(spacing: 0) {
                iconButton("chevron.down", L("收起朗读控制"), "reader.speech.collapse", action: collapse)
                Text(L("听书"))
                    .font(NativeTheme.font(18, relativeTo: .headline).weight(.semibold))
                    .accessibilityAddTraits(.isHeader)
                Spacer(minLength: 0)
                if reader.speechActive { stopButton }
                iconButton("slider.horizontal.3", L("朗读设置"), "reader.speech.settings", action: settings)
            }
            .padding(.top, 4)
        }
        .padding(.horizontal, 10)
        .padding(.top, 9)
        .contentShape(Rectangle())
        .simultaneousGesture(DragGesture(minimumDistance: 8, coordinateSpace: .global)
            .updating($dragOffset) { value, offset, _ in offset = max(0, value.translation.height) }
            .onEnded { value in
                if value.translation.height > 64 || value.predictedEndTranslation.height > 145 { collapse() }
            })
    }

    private var bookSummary: some View {
        HStack(spacing: 16) {
            BookCover(book: book, width: typeSize.isAccessibilitySize ? 54 : 76)
            VStack(alignment: .leading, spacing: 6) {
                Text(book.title)
                    .font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
                    .lineLimit(2)
                if !reader.chapter.isEmpty {
                    Text(reader.chapter)
                        .font(NativeTheme.font(16, relativeTo: .body))
                        .lineLimit(2)
                        .accessibilityIdentifier("reader.speech.chapter")
                }
                if !book.authors.isEmpty {
                    Text(book.authors)
                        .font(NativeTheme.font(13, relativeTo: .footnote))
                        .foregroundStyle(NativeTheme.secondary)
                        .lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var progressControl: some View {
        VStack(spacing: 0) {
            Slider(value: Binding(get: { progress }, set: { previewProgress = $0 }), in: 0...100, onEditingChanged: { editing in
                guard !editing, let target = previewProgress else { return }
                previewProgress = nil
                run("seek", ["progress": target])
            })
            .accessibilityLabel(L("阅读进度"))
            .accessibilityIdentifier("reader.speech.progress")
            HStack(spacing: 8) {
                Text(reader.speechActive ? reader.speechStatus : (voiceName.isEmpty ? L("阅读进度") : voiceName))
                    .lineLimit(1)
                    .accessibilityIdentifier("reader.speech.status")
                Spacer(minLength: 0)
                Text("\(progress, specifier: "%.1f")%").layoutPriority(1)
            }
            .font(NativeTheme.font(13, relativeTo: .footnote).monospacedDigit())
            .foregroundStyle(NativeTheme.secondary)
        }
    }

    private var transport: some View {
        HStack(spacing: 0) {
            iconButton("backward.end.fill", L("上一章或上一页"), "reader.speech.previousChapter") {
                run("chapter", ["direction": -1])
            }
            Spacer(minLength: 0)
            skipButton(previous: true)
            Spacer(minLength: 0)
            Button(action: togglePlayback) {
                ZStack {
                    Circle().fill(NativeTheme.ink)
                    if starting && !reader.speechActive {
                        ProgressView().tint(NativeTheme.surface)
                    } else {
                        Image(systemName: playbackSymbol)
                            .font(.system(size: 26, weight: .semibold))
                            .foregroundStyle(NativeTheme.surface)
                    }
                }
                .frame(width: 66, height: 66)
                .contentShape(Circle())
            }
            .disabled(starting && !reader.speechActive)
            .accessibilityLabel(playbackLabel)
            .accessibilityIdentifier(reader.speechActive ? "reader.speech.pause" : "reader.speech.play")
            Spacer(minLength: 0)
            skipButton(previous: false)
            Spacer(minLength: 0)
            iconButton("forward.end.fill", L("下一章或下一页"), "reader.speech.nextChapter") {
                run("chapter", ["direction": 1])
            }
        }
        .frame(maxWidth: 380)
    }

    private func skipButton(previous: Bool) -> some View {
        let index = reader.speechSegmentIndex
        let enabled = reader.speechActive && index > 0 && (previous ? index > 1 : index < reader.speechSegmentCount)
        return iconButton(previous ? "gobackward" : "goforward", previous ? L("上一段") : L("下一段"),
                          previous ? "reader.speech.previous" : "reader.speech.next", size: 23) {
            run("speechSkip", ["direction": previous ? -1 : 1])
        }
        .disabled(!enabled)
        .opacity(enabled ? 1 : 0.3)
    }

    private var tools: some View {
        let columns = Array(repeating: GridItem(.flexible(), spacing: 4), count: typeSize.isAccessibilitySize ? 2 : 4)
        return LazyVGrid(columns: columns, spacing: 10) {
            Button(action: contents) {
                toolLabel(L("目录")) { Image(systemName: "list.bullet") }
            }
            .accessibilityIdentifier("reader.speech.contents")
            Button(action: settings) {
                toolLabel(L("音色")) { Image(systemName: "waveform") }
            }
            .accessibilityValue(voiceName)
            .accessibilityIdentifier("reader.speech.voice")
            Button { showingSpeeds = true } label: {
                toolLabel(L("倍速")) {
                    Text("\(speed, specifier: "%.1f")×").monospacedDigit().minimumScaleFactor(0.7)
                }
            }
            .accessibilityLabel(L("切换朗读倍速"))
            .accessibilityValue(Text("\(speed, specifier: "%.1f")×"))
            .accessibilityIdentifier("reader.speech.speed")
            .modifier(NativeSpeechPicker(isPresented: $showingSpeeds, title: L("朗读语速"), options: speedOptions))
            Button { showingTimer = true } label: {
                toolLabel(timerBadge ?? L("定时")) {
                    Image(systemName: timerBadge == nil ? "moon.zzz" : "moon.zzz.fill")
                }
            }
            .accessibilityLabel(L("睡眠定时"))
            .accessibilityValue(timerBadge ?? "")
            .accessibilityIdentifier("reader.speech.sleep")
            .modifier(NativeSpeechPicker(isPresented: $showingTimer, title: L("睡眠定时"), options: timerOptions))
        }
    }

    private func toolLabel<Icon: View>(_ title: String, @ViewBuilder icon: () -> Icon) -> some View {
        VStack(spacing: 4) {
            icon().font(.system(size: 19, weight: .medium)).frame(height: 24)
            Text(title).font(NativeTheme.font(13, relativeTo: .footnote))
                .foregroundStyle(NativeTheme.secondary).lineLimit(2).minimumScaleFactor(0.8)
        }
        .frame(maxWidth: .infinity, minHeight: 48)
        .contentShape(Rectangle())
    }

    private func cacheButton(_ open: @escaping () -> Void) -> some View {
        Button(action: open) {
            HStack(spacing: 10) {
                Image(systemName: "arrow.down.circle").font(.system(size: 21))
                Text(L("离线缓存")).font(NativeTheme.font(16).weight(.medium))
                Spacer(minLength: 0)
                if let cacheJob { cacheProgress(cacheJob) }
                Image(systemName: "chevron.right").font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(NativeTheme.secondary)
            }
            .padding(.horizontal, 15)
            .padding(.vertical, 10)
            .frame(minHeight: 50)
            .background(NativeTheme.ink.opacity(0.065), in: RoundedRectangle(cornerRadius: 17, style: .continuous))
            .contentShape(Rectangle())
        }
        .accessibilityIdentifier("reader.speech.cache")
    }

    private var miniBar: some View {
        HStack(spacing: 0) {
            Button(action: expand) {
                HStack(spacing: 10) {
                    BookCover(book: book, width: 25, height: 34)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(reader.chapter.isEmpty ? book.title : reader.chapter)
                            .font(NativeTheme.font(14, relativeTo: .subheadline).weight(.medium))
                        Text(reader.speechActive ? reader.speechStatus : cacheJob?.status ?? "")
                            .font(NativeTheme.font(11, relativeTo: .caption2).monospacedDigit())
                            .foregroundStyle(NativeTheme.secondary)
                            .accessibilityIdentifier("reader.speech.status")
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
            Image(systemName: "waveform")
                .font(.system(size: 15, weight: .medium))
                .frame(width: 26, height: 42)
                .modifier(NativeLiquidGlassSurface.readerToolbar(shape: NativeSpeechDockShape(), compact: true))
                .frame(width: 44, height: 48, alignment: .leading)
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
        Path(UIBezierPath(roundedRect: rect, byRoundingCorners: [.topRight, .bottomRight],
                          cornerRadii: CGSize(width: 14, height: 14)).cgPath)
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
