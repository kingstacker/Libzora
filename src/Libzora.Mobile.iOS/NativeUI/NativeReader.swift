import SwiftUI
import UIKit
import CoreText

private extension ReaderPanel {
    var title: String {
        switch self {
        case .toc: return L("目录"); case .typography: return L("阅读设置")
        case .speech: return L("朗读设置"); case .assistant: return L("AI 助手")
        case .speechCache: return L("离线听书")
        case .translation: return L("翻译"); case .info: return L("注释")
        }
    }
}

private struct ReaderInsetsTask: Equatable {
    let viewport: NativeAdaptiveLayout.ReaderViewport
    let ready: Bool
}

/// A note being written or edited in the reader's floating card.
private struct ReaderNoteRequest: Identifiable, Equatable {
    let id = UUID()
    let quote: String
    let annotationId: String?
    let pageDraftId: String?
    let isPageNote: Bool
    let initialNote: String
    let initialStyle: String
    let initialColor: String
}

struct NativeReaderPage: View {
    @ObservedObject var store: NativeStore
    @ObservedObject var session: NativeReaderSession
    let book: LibraryBook
    let appColorScheme: ColorScheme
    let appearanceSessionId: String
    let openAnimation: NativeBookOpenAnimation
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @State private var panel: ReaderPanel?
    @State private var assistantOpen = false
    @State private var openingAssistant = false
    @State private var dialog: ReaderDialog?
    @State private var noteRequest: ReaderNoteRequest?
    @State private var pageTabRequest: NativePageTabRequest?
    @State private var jumpingToPageTab = false
    @State private var dictionaryTerm: String?
    @State private var keyboardHeight: CGFloat = 0
    @State private var selectedText = ""
    @State private var seekProgress = 0.0
    @State private var dragging = false
    @State private var closing = false
    @State private var returningFromFootnote = false
    @State private var loadingChromeVisible = false
    @State private var searching = false
    @FocusState private var searchFocused: Bool
    @State private var searchQuery = ""
    @State private var searchResults = NativeReaderSearchAccumulator()
    @State private var searchGeneration = 0
    @State private var showingSearchResults = false
    @State private var jumpingToSearch = false
    @State private var searchComposing = false
    @State private var pendingSearch: Task<Void, Never>?
    @State private var searchCursor = NativeReaderSearchCursor()
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var speechPlayerPresented = false
    @State private var speechControlsHeight: CGFloat = 0
    @State private var speechCacheJob: NativeSpeechCacheJob?
    @State private var pendingCacheJobID: String?
    @State private var footnoteCardHeight: CGFloat = 140
    @State private var showingHighlightPalette = false
    @State private var suppressNextHighlightTap = false
    /// PostScript name of the body font, so the reading footer matches the page.
    @State private var bodyFontName = "KingHwaOldSong"
    @State private var systemLowPowerMode = ProcessInfo.processInfo.isLowPowerModeEnabled
    @State private var acknowledgedFrameRevision: Int64?
    @State private var acknowledgedInsetGeometryKey: NativeAdaptiveLayout.ReaderViewport?
    @State private var readerEntryPrepared = false
    @State private var surfaceHasRenderedOnce = false
    private var entryInteractive: Bool { readerEntryPrepared || openAnimation == .cover }
    /// Keep the live Metal surface hidden over clean paper until the current
    /// session has actually drawn its first complete frame (including images),
    /// preventing stale or half-drawn color blocks from flashing during 3D open.
    /// Once the first frame is on screen, stay visible across subsequent
    /// layout or chapter updates so continuous scroll never flickers.
    private var surfaceFrameVisible: Bool {
        surfaceHasRenderedOnce || (reader.ready && reader.presentationFrameReady && reader.presentationFrameRevision > 0)
    }

    private var isDownloadingBook: Bool {
        !reader.ready && (reader.isDownloading == true
            || reader.downloadProgress != nil
            || store.transferProgress(for: book.id)?.direction == "download"
            || book.syncStatus == 2)
    }

    private func effectiveAcknowledgedRevision(for insetGeometryKey: NativeAdaptiveLayout.ReaderViewport) -> Int64? {
        guard acknowledgedInsetGeometryKey == insetGeometryKey,
              let ack = acknowledgedFrameRevision else { return nil }
        return reader.presentationFrameRevision >= ack ? reader.presentationFrameRevision : ack
    }

    private func isReaderCoverFrameReady(acknowledgedRevision: Int64?) -> Bool {
        NativeBookOpenTransitionPolicy.canStartReaderCoverOpen(
            ready: reader.ready, frameReady: reader.presentationFrameReady,
            frameRevision: reader.presentationFrameRevision, acknowledgedRevision: acknowledgedRevision,
            hasError: reader.error != nil,
            isDownloading: isDownloadingBook)
    }

    @StateObject private var openTransitionDriver = NativeBookTransitionDriver(initialProgress: 0)
    private var activeOpenTransition: NativeBookOpenTransition? {
        guard let transition = store.openingBookTransition, transition.book.id == book.id else { return nil }
        return transition
    }
    private var powerSavingActive: Bool {
        store.preferences.isPowerSaving(systemLowPower: systemLowPowerMode)
    }
    private let chromeSideInset: CGFloat = 8
    private let footerHeight: CGFloat = 24
    private var reader: ReaderSnapshot { session.state }
    private var supportsSpeechCache: Bool { reader.ready && !reader.isPdf && !reader.isManga }
    private var speechPresentation: NativeReaderSpeechDockPolicy {
        NativeReaderSpeechDockPolicy(speechState: reader.speechState, presented: speechPlayerPresented)
    }
    private var speechBarVisible: Bool { speechPresentation == .edge }
    private var footerFont: Font {
        reader.isPdf
            ? NativeTheme.font(11.5, relativeTo: .caption2)
            : .custom(bodyFontName, size: 11.5, relativeTo: .caption2)
    }
    private var footerVisible: Bool { !reader.isManga && store.preferences.readerProgressDisplay != 4 }
    /// The footer is drawn over the bottom of the reader surface. The page
    /// already keeps its own bottom margin, so only the part of the footer
    /// strip that the margin does not cover has to be reserved. Reserving the
    /// whole footer height again left a blank band under the last line and
    /// pushed lines that would otherwise fit onto the next page.
    private var isContinuousScrollMode: Bool {
        !reader.isPdf && !reader.isManga
            && store.preferences.readerFlowMode == 0
            && reader.verticalWriting != true
    }
    private var isWebtoonMode: Bool {
        reader.isManga && store.preferences.mangaDirection == 2
    }
    private var readerBottomInset: CGFloat {
        guard footerVisible else { return 0 }
        if reader.isPdf || isContinuousScrollMode { return footerHeight }
        let bodyInset = min(64, max(16, store.preferences.readerBodyPadding))
        return max(0, footerHeight - CGFloat(bodyInset))
    }
    /// The app's effective appearance, which is what "follow" means. The
    /// reader's own environment is not a safe source: the ink paper forces the
    /// reader presentation dark, and that forced scheme can outlive the paper
    /// choice, which would keep "follow" on the dark paper.
    private var effectiveReaderTheme: Int {
        if (reader.isManga && store.preferences.mangaBlackBackground) || powerSavingActive { return 5 }
        return store.preferences.readerThemeFollowsAppearance
            ? (appColorScheme == .dark ? 5 : 0)
            : store.preferences.readerTheme
    }
    /// Resolve a concrete scheme even when the app follows the system. Passing
    /// nil can let the presentation retain its previous dark override after the
    /// ink paper, so switching back to "follow" could stay dark.
    private var readerColorScheme: ColorScheme {
        if (reader.isManga && store.preferences.mangaBlackBackground) || powerSavingActive { return .dark }
        return store.preferences.readerThemeFollowsAppearance
            ? appColorScheme
            : (store.preferences.readerTheme == 5 ? .dark : .light)
    }
    private var paper: Color {
        if (reader.isManga && store.preferences.mangaBlackBackground) || powerSavingActive { return .black }
        return store.preferences.paper(for: effectiveReaderTheme, pureBlackOled: powerSavingActive)
    }
    // Compact screens present the assistant in a resizable sheet; regular wide
    // windows dock it as a side rail beside the reading surface.
    @State private var viewportWidth: CGFloat = 0
    @State private var viewportHeight: CGFloat = 0
    @State private var cachedTopInsetByOrientation: [Bool: CGFloat] = [:]
    @AppStorage("libzora.assistantSidebarWidth") private var savedAssistantSidebarWidth: Double = 0
    @State private var assistantSidebarDragWidth: CGFloat?
    @State private var assistantSidebarDragOrigin: CGFloat?
    @State private var assistantInputFocused = false
    private var docksAssistantSidebar: Bool {
        horizontalSizeClass == .regular && viewportWidth >= 760
    }
    private var toolBlocksSearch: Bool {
        NativeReaderPresentationPolicy.blocksSearch(
            panel: panel, speechPlayerPresented: speechPlayerPresented,
            openingAssistant: openingAssistant, assistantOpen: assistantOpen)
    }
    private var usesTypographyPopover: Bool {
        horizontalSizeClass == .regular
    }
    private var typographyPopover: Binding<Bool> {
        Binding(
            get: { panel == .typography && usesTypographyPopover },
            set: { open in
                if !open && panel == .typography { panel = nil }
            }
        )
    }
    private var sheetPanel: Binding<ReaderPanel?> {
        Binding(
            get: {
                if let panel, !(panel == .typography && usesTypographyPopover) {
                    return panel
                }
                if assistantOpen && !docksAssistantSidebar {
                    return .assistant
                }
                return nil
            },
            set: { updated in
                if updated == nil {
                    if let panel, !(panel == .typography && usesTypographyPopover) {
                        self.panel = nil
                    } else if assistantOpen && !docksAssistantSidebar {
                        assistantOpen = false
                    }
                } else if updated == .assistant {
                    assistantOpen = true
                } else {
                    panel = updated
                }
            })
    }

    private func isSidebarOpen(contentWidth: CGFloat) -> Bool {
        assistantOpen && horizontalSizeClass == .regular && contentWidth >= 760
    }

    private func assistantSidebarWidth(contentWidth: CGFloat, preferredWidth: CGFloat? = nil) -> CGFloat {
        guard isSidebarOpen(contentWidth: contentWidth) else { return 0 }
        let saved = savedAssistantSidebarWidth > 0 ? CGFloat(savedAssistantSidebarWidth) : nil
        return NativeAdaptiveLayout.assistantSidebarWidth(contentWidth: contentWidth, preferredWidth: preferredWidth ?? saved)
    }

    private func resolvedSafeInsets(isLandscape: Bool) -> EdgeInsets {
        let base = store.windowSafeAreaInsets
        let live: EdgeInsets
        if let window = store.readerController.viewIfLoaded?.window
            ?? store.rootViewController?.viewIfLoaded?.window {
            let ui = window.safeAreaInsets
            let isRTL = UIView.userInterfaceLayoutDirection(for: window.semanticContentAttribute) == .rightToLeft
            live = EdgeInsets(
                top: ui.top,
                leading: isRTL ? ui.right : ui.left,
                bottom: ui.bottom,
                trailing: isRTL ? ui.left : ui.right
            )
        } else {
            live = base
        }
        let fallbackTop: CGFloat
        if isLandscape && horizontalSizeClass != .regular {
            fallbackTop = 0
        } else {
            fallbackTop = max(
                cachedTopInsetByOrientation[isLandscape] ?? 0,
                isLandscape ? 0 : store.readerInitialTopSafeInset,
                base.top,
                horizontalSizeClass == .regular ? 24 : 0
            )
        }
        return EdgeInsets(
            top: live.top > 0 ? live.top : fallbackTop,
            leading: live.leading > 0 ? live.leading : base.leading,
            bottom: live.bottom > 0 ? live.bottom : base.bottom,
            trailing: live.trailing > 0 ? live.trailing : base.trailing
        )
    }

    var body: some View {
        GeometryReader { fullGeometry in
            let rawContainerFrame = fullGeometry.frame(in: .global)
            let containerFrame = (rawContainerFrame.width > 1 && rawContainerFrame.height > 1)
                ? rawContainerFrame
                : store.viewportRect
            let fullSize = containerFrame.size
            let isLandscape = fullSize.width > fullSize.height
            let safeInsets = resolvedSafeInsets(isLandscape: isLandscape)
            let contentWidth = max(1, fullSize.width - safeInsets.leading - safeInsets.trailing)
            let safeHeight = max(1, fullSize.height - safeInsets.top - safeInsets.bottom)
            let sidebarOpen = isSidebarOpen(contentWidth: contentWidth)
            let layoutSidebarWidth = assistantSidebarWidth(contentWidth: contentWidth)
            let sidebarWidth = assistantSidebarWidth(contentWidth: contentWidth, preferredWidth: assistantSidebarDragWidth)
            let readingViewportWidth = max(1, contentWidth - layoutSidebarWidth)
            let openTransition = activeOpenTransition
            let bodyInset = min(64, max(16, store.preferences.readerBodyPadding))
            let compactSafeTop = isLandscape
                ? 0
                : max(safeInsets.top, cachedTopInsetByOrientation[false] ?? store.readerInitialTopSafeInset)
            let effectiveTopSafe = horizontalSizeClass == .regular ? safeInsets.top : compactSafeTop
            let surfaceTopInset = NativeAdaptiveLayout.readerSurfaceTopInset(
                isContinuousScroll: isContinuousScrollMode || isWebtoonMode,
                isPdfOrManga: reader.isPdf || reader.isManga,
                isRegularWidth: horizontalSizeClass == .regular,
                safeTopInset: effectiveTopSafe,
                bodyInset: CGFloat(bodyInset)
            )
            let statusBarBackdropHeight = NativeAdaptiveLayout.readerStatusBarBackdropHeight(
                statusBarVisible: openTransition == nil && reader.chromeVisible,
                safeTopInset: effectiveTopSafe
            )
            let surfaceBottomInset = NativeAdaptiveLayout.readerSurfaceBottomInset(
                isContinuousScroll: isContinuousScrollMode,
                isPdf: reader.isPdf,
                isManga: reader.isManga,
                footerVisible: footerVisible,
                safeBottomInset: safeInsets.bottom,
                bodyInset: CGFloat(bodyInset),
                footerHeight: footerHeight
            )
            let readingViewportHeight = max(1, fullSize.height - surfaceTopInset - surfaceBottomInset)
            let isLandscapeSpread = NativeAdaptiveLayout.isLandscapeSpread(
                viewportSize: CGSize(width: readingViewportWidth, height: readingViewportHeight),
                isPdf: reader.isPdf,
                isManga: reader.isManga,
                verticalWriting: (reader.verticalWriting == true),
                twoPageInLandscape: store.preferences.readerTwoPageInLandscape && !isContinuousScrollMode
            )
            let readingWidth = NativeAdaptiveLayout.readerWidth(
                viewportWidth: readingViewportWidth,
                isPdf: reader.isPdf || reader.isManga,
                isTwoPage: isLandscapeSpread
            )
            let sideColumnInset = max(0, (readingViewportWidth - readingWidth) / 2)
            let insetGeometryKey = NativeAdaptiveLayout.ReaderViewport(
                session: appearanceSessionId,
                left: safeInsets.leading + sideColumnInset,
                top: surfaceTopInset,
                right: safeInsets.trailing + sideColumnInset + layoutSidebarWidth,
                bottom: surfaceBottomInset,
                viewportLeft: safeInsets.leading,
                size: CGSize(width: readingViewportWidth, height: readingViewportHeight)
            )
            let resolvedAcknowledgedRevision = effectiveAcknowledgedRevision(for: insetGeometryKey)
            let coverFrameReady = isReaderCoverFrameReady(acknowledgedRevision: resolvedAcknowledgedRevision)
            NativeBookOpenTransitionHost(
                transition: openTransition,
                driver: openTransitionDriver,
                containerFrame: containerFrame,
                colorScheme: readerColorScheme,
                paper: paper,
                usesAmbient: !powerSavingActive && store.preferences.readerThemeFollowsAppearance && store.isColorfulModeActive,
                ambientOpacity: appColorScheme == .dark ? 0.14 : 0.10,
                content: ZStack(alignment: .topLeading) {
                    paper
                    ReaderSurface(controller: store.readerController)
                        .frame(width: fullSize.width, height: fullSize.height)
                        .opacity(surfaceFrameVisible ? 1 : 0)
                        .animation(openAnimation == .cover ? nil : .easeOut(duration: 0.14), value: surfaceFrameVisible)
                        .allowsHitTesting(openTransition == nil && !showingSearchResults && !jumpingToSearch)
                    // Keep the paper tint outside the UIKit surface's opacity
                    // group so it spans the entire turning page, even before
                    // the first rendered frame is visible.
                    ambientOverlay(size: fullSize)
                    if entryInteractive, openTransition == nil, surfaceFrameVisible {
                        pageTabs(safeInsets: safeInsets, margin: CGFloat(bodyInset) + sideColumnInset)
                            .frame(width: readingViewportWidth, height: fullSize.height)
                            .padding(.leading, safeInsets.leading)
                    }
                    if session.footnote != nil, panel == nil,
                       !showingSearchResults, reader.selectedText == nil {
                        Color.black.opacity(0.03)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                            .ignoresSafeArea()
                            .contentShape(Rectangle())
                            .onTapGesture { dismissFootnote() }
                            .accessibilityHidden(true)
                    }
                    readerContent(surfaceTop: surfaceTopInset - safeInsets.top, bodyInset: CGFloat(bodyInset))
                        .frame(width: readingWidth)
                        .frame(width: readingViewportWidth)
                        .frame(maxHeight: .infinity)
                        .padding(.top, safeInsets.top)
                        .padding(.bottom, safeInsets.bottom)
                        .padding(.leading, safeInsets.leading)
                        .allowsHitTesting(openTransition == nil && !showingSearchResults && !jumpingToSearch)
                        .accessibilityHidden(showingSearchResults || speechPlayerPresented)
                    if showingSearchResults {
                        Button(action: dismissSearchResults) {
                            Color.black.opacity(0.08)
                                .frame(maxWidth: .infinity, maxHeight: .infinity)
                                .ignoresSafeArea()
                        }
                            .buttonStyle(.plain).accessibilityLabel(L("收起搜索结果"))
                            .accessibilityIdentifier("reader.search.dismiss")
                    }
                    if entryInteractive {
                        statusBarBackdrop(height: statusBarBackdropHeight, width: fullSize.width)
                            .zIndex(9)
                        topChromeOverlay(
                            safeInsets: safeInsets,
                            readingViewportWidth: readingViewportWidth,
                            openTransition: openTransition)
                            .allowsHitTesting(!speechPlayerPresented)
                            .zIndex(10)
                        bottomChromeOverlay(
                            safeInsets: safeInsets,
                            readingViewportWidth: readingViewportWidth,
                            openTransition: openTransition)
                            .zIndex(10)
                        floatingModalOverlay(
                            safeInsets: safeInsets,
                            readingViewportWidth: readingViewportWidth)
                            .zIndex(15)
                    }

                    if sidebarOpen {
                        let sidebarTopInset = max(
                            safeInsets.top,
                            cachedTopInsetByOrientation[isLandscape]
                                ?? cachedTopInsetByOrientation[!isLandscape]
                                ?? store.readerInitialTopSafeInset,
                            24
                        )
                        assistantSidebarOverlay(
                            contentWidth: contentWidth,
                            sidebarWidth: sidebarWidth,
                            topInset: sidebarTopInset,
                            safeInsets: safeInsets,
                            fullSize: fullSize)
                            .zIndex(20)
                    }
                }
                .frame(width: fullSize.width, height: fullSize.height)
                .background { readerKeyboardShortcuts }
                .onAppear {
                    viewportWidth = contentWidth
                    viewportHeight = safeHeight
                    if safeInsets.top > 0 {
                        cachedTopInsetByOrientation[isLandscape] = safeInsets.top
                    }
                }
                .onChange(of: CGSize(width: contentWidth, height: safeHeight)) { _ in
                    viewportWidth = contentWidth
                    viewportHeight = safeHeight
                    if safeInsets.top > 0 {
                        cachedTopInsetByOrientation[isLandscape] = safeInsets.top
                    }
                }
                .task(id: ReaderInsetsTask(viewport: insetGeometryKey, ready: reader.ready)) {
                    if acknowledgedInsetGeometryKey == insetGeometryKey, acknowledgedFrameRevision != nil {
                        return
                    }
                    acknowledgedFrameRevision = nil
                    acknowledgedInsetGeometryKey = nil
                    let reply: NativeReaderInsetsAcknowledgement? = try? await store.request("reader.insets", [
                        "sessionId": appearanceSessionId,
                        "left": Double(insetGeometryKey.left),
                        "top": Double(insetGeometryKey.top),
                        "right": Double(insetGeometryKey.right),
                        "bottom": Double(insetGeometryKey.bottom),
                        "viewportLeft": Double(safeInsets.leading),
                        "viewportWidth": Double(readingViewportWidth),
                        "viewportHeight": Double(readingViewportHeight)
                    ])
                    guard !Task.isCancelled, reply?.accepted == true,
                          session.appearanceSessionId == appearanceSessionId else { return }
                    acknowledgedInsetGeometryKey = insetGeometryKey
                    acknowledgedFrameRevision = reply?.revision
                }
            )
            .modifier(NativeReaderEntryPresentation(store: store, session: session,
                sessionId: appearanceSessionId, animation: openAnimation, paper: paper,
                acknowledgedRevision: resolvedAcknowledgedRevision, prepared: $readerEntryPrepared))
            .task(id: "\(activeOpenTransition?.id.uuidString ?? "")|\(store.openingBookReadyId?.uuidString ?? "")|\(store.readerPresentationActive)|\(coverFrameReady)") {
                guard let transition = activeOpenTransition else {
                    openTransitionDriver.prepare(progress: 0)
                    return
                }
                guard store.openingBookReadyId == transition.id, store.readerPresentationActive,
                      coverFrameReady else { return }
                NativeReaderOpenDiagnostics.mark(reader.error == nil ? "first-frame" : "error-frame", sessionId: appearanceSessionId)
                await NativeDisplayFrame.waitForCommit()
                guard !Task.isCancelled, store.openingBookTransition?.id == transition.id else { return }
                store.refreshOpeningBookTransitionFrame()
                let duration = transition.isCentered
                    ? NativeBookOpenTransitionPolicy.openFromCenterDuration
                    : NativeBookOpenTransitionPolicy.openFromCoverDuration
                let transitionId = transition.id
                NativeReaderOpenDiagnostics.mark("animation-start", sessionId: appearanceSessionId)
                openTransitionDriver.start(id: transitionId, from: 0, to: 1, duration: duration) {
                    NativeReaderOpenDiagnostics.mark("animation-end", sessionId: appearanceSessionId)
                    if store.openingBookTransition?.id == transitionId {
                        store.openingBookTransition = nil
                    }
                    if store.openingBookReadyId == transitionId {
                        store.openingBookReadyId = nil
                    }
                    store.restoringReader = false
                }
            }
        }
        .ignoresSafeArea()
        .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(NativeTheme.ink)
        .environment(\.symbolVariants, .none)
        .statusBarHidden(
            NativeBookOpenTransitionPolicy.shouldHideReaderStatusBar(
                chromeVisible: reader.chromeVisible,
                hasOpenTransition: activeOpenTransition != nil,
                keepsStatusBarDuringCoverOpen: UIDevice.current.userInterfaceIdiom == .pad
            )
        )
        .preferredColorScheme(readerColorScheme)
        .interactiveDismissDisabled(true)
        .sheet(item: $pageTabRequest) { request in
            NativeReaderPageTabSheet(store: store, session: session, sessionId: appearanceSessionId, request: request)
                .preferredColorScheme(readerColorScheme)
        }
        .sheet(item: sheetPanel) { panel in
            Group {
                if panel == .typography {
                    NativeTypographyPanel(
                        store: store,
                        isPdf: reader.isPdf,
                        sessionId: appearanceSessionId,
                        isAutoScrolling: reader.isAutoScrolling == true || reader.isMangaAutoScrolling
                    ) { self.panel = nil }
                } else {
                    Group {
                        if #available(iOS 16.0, *) {
                            NavigationStack {
                                panelContent(panel)
                                    .navigationTitle(panel == .toc ? book.title : panel.title).navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
                                    .toolbar {
                                        ToolbarItem(placement: .cancellationAction) {
                                            Button {
                                                self.panel = nil
                                                self.assistantOpen = false
                                            } label: {
                                                Image(systemName: "xmark")
                                            }
                                            .accessibilityLabel(L("关闭"))
                                        }
                                    }
                            }
                        } else {
                            NavigationView {
                                panelContent(panel)
                                    .navigationTitle(panel == .toc ? book.title : panel.title).navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
                                    .toolbar {
                                        ToolbarItem(placement: .cancellationAction) {
                                            Button {
                                                self.panel = nil
                                                self.assistantOpen = false
                                            } label: {
                                                Image(systemName: "xmark")
                                            }
                                            .accessibilityLabel(L("关闭"))
                                        }
                                    }
                            }.navigationViewStyle(.stack)
                        }
                    }
                        .modifier(NativeReaderTocSheetBackground(
                            enabled: panel == .toc, paper: paper,
                            usesAmbient: store.preferences.readerThemeFollowsAppearance && store.isColorfulModeActive,
                            ambientOpacity: appColorScheme == .dark ? 0.14 : 0.10))
                        .modifier(NativeAssistantSheetDetents(enabled: panel == .assistant))
                }
            }
            .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(NativeTheme.ink)
            .preferredColorScheme(readerColorScheme)
        }
        .onAppear {
            seekProgress = reader.progress
            syncAppAppearance(appColorScheme)
            syncSystemLowPowerMode()
        }
        .task(id: "\(book.id)|\(reader.ready)|\(reader.error != nil)|\(isDownloadingBook)|\(activeOpenTransition != nil)") {
            if reader.ready {
                loadingChromeVisible = false
                return
            }
            if reader.error != nil {
                loadingChromeVisible = true
                return
            }
            if activeOpenTransition != nil {
                loadingChromeVisible = false
                return
            }
            if isDownloadingBook {
                loadingChromeVisible = true
                return
            }
            loadingChromeVisible = false
            try? await Task.sleep(nanoseconds: UInt64(NativeBookOpenTransitionPolicy.readerLoadingChromeGraceSeconds * 1_000_000_000))
            guard !Task.isCancelled, !reader.ready, activeOpenTransition == nil else { return }
            withAnimation(.easeOut(duration: 0.2)) { loadingChromeVisible = true }
        }
        .task(id: store.preferences.readerFontFamily) { await loadBodyFont() }
        // Forward the new value: a transition can invoke the callback on the
        // previous view, whose captured appColorScheme is one change behind.
        .onChange(of: reader.presentationFrameReady) { ready in
            if ready && reader.ready && reader.presentationFrameRevision > 0 {
                surfaceHasRenderedOnce = true
            }
        }
        .onChange(of: reader.ready) { ready in
            if ready && reader.presentationFrameReady && reader.presentationFrameRevision > 0 {
                surfaceHasRenderedOnce = true
            }
        }
        .onChange(of: book.id) { _ in
            surfaceHasRenderedOnce = false
        }
        .onChange(of: appColorScheme) { syncAppAppearance($0) }
        .onChange(of: store.preferences.readerThemeFollowsAppearance) { _ in resyncAppAppearance() }
        .onChange(of: scenePhase) { phase in
            guard phase == .active else { return }
            resyncAppAppearance()
            // Power-state notifications are not delivered while suspended, so
            // re-read the flag when the app becomes active again.
            syncSystemLowPowerMode()
        }
        .onReceive(NotificationCenter.default.publisher(for: UIResponder.keyboardWillChangeFrameNotification)) { note in
            guard let frame = note.userInfo?[UIResponder.keyboardFrameEndUserInfoKey] as? CGRect else { return }
            guard let window = store.readerController.viewIfLoaded?.window else {
                keyboardHeight = 0
                return
            }
            let localFrame = window.convert(frame, from: window.screen.coordinateSpace)
            let overlap = NativeAdaptiveLayout.keyboardOverlap(windowBounds: window.bounds, keyboardFrame: localFrame)
            keyboardHeight = max(0, overlap - window.safeAreaInsets.bottom)
        }
        .onReceive(NotificationCenter.default.publisher(for: UIResponder.keyboardWillHideNotification)) { _ in
            keyboardHeight = 0
        }
        .onChange(of: reader.progress) { if !dragging { seekProgress = $0 } }
        .onChange(of: reader.selectedText == nil) { cleared in
            if cleared {
                showingHighlightPalette = false
                suppressNextHighlightTap = false
            }
        }
        .onChange(of: reader.chromeVisible) { if !$0 && searching && !jumpingToSearch { closeSearch() } }
        .onChange(of: reader.navigationRevision) { revision in
            _ = searchCursor.navigated(to: revision)
        }
        .onChange(of: searchQuery) { _ in
            if searching && !searchComposing { scheduleLiveSearch() }
        }
        .onReceive(NotificationCenter.default.publisher(for: UITextField.textDidChangeNotification)) { note in
            guard searching, searchFocused, let field = note.object as? UITextField, field.isFirstResponder else { return }
            searchComposing = field.markedTextRange != nil
            if searchComposing { pendingSearch?.cancel() }
            else { scheduleLiveSearch() }
        }
        .onDisappear {
            pendingSearch?.cancel()
            openTransitionDriver.cancel()
        }
        .onChange(of: session.dialog) { value in
            guard let value else { return }
            if searching { closeSearch() }
            if ["annotation", "pageNote", "editPageNote"].contains(value.kind) {
                dialog = nil
                panel = nil
                beginNote(
                    value.text,
                    annotationId: value.kind == "pageNote" ? nil : value.annotationId,
                    pageDraftId: value.kind == "pageNote" ? value.annotationId : nil,
                    isPageNote: value.kind != "annotation",
                    initial: value.note ?? "",
                    style: value.underlineStyle ?? store.preferences.readerHighlightStyle,
                    color: value.color ?? store.preferences.readerHighlightColor
                )
            } else {
                dialog = value
                panel = .info
            }
            session.dialog = nil
        }
        .task(id: searchGeneration) {
            let generation = searchGeneration
            let requestId = searchResults.searchId
            let query = searchResults.query
            guard !query.isEmpty, !requestId.isEmpty else { return }
            do {
                let _: Done = try await store.request(
                    "reader.searchStart", ["query": query, "searchId": requestId])
                guard !Task.isCancelled, generation == searchGeneration else {
                    store.perform { try? await store.command("reader.searchCancel", ["searchId": requestId]) }
                    return
                }
            } catch {
                guard !Task.isCancelled, generation == searchGeneration else { return }
                searchResults.failStart(error: error.localizedDescription)
            }
        }
        .onReceive(session.searchBatches) { batch in
            searchResults.apply(batch)
        }
    }
    private func resyncAppAppearance() {
        // Lifecycle and preference callbacks can also hold an older view. Only
        // resend the latest app appearance, never that view's captured scheme.
        guard let colorScheme = session.appearanceColorScheme else { return }
        syncAppAppearance(colorScheme)
    }
    private func syncSystemLowPowerMode() {
        let lowPower = ProcessInfo.processInfo.isLowPowerModeEnabled
        guard lowPower != systemLowPowerMode else { return }
        systemLowPowerMode = lowPower
        run("refreshPowerState")
    }
    private func syncAppAppearance(_ colorScheme: ColorScheme) {
        session.appearanceColorScheme = colorScheme
        session.appearanceRevision += 1
        // Always report the app's appearance. While the paper follows, the
        // renderer must not inherit the dark scheme forced by the ink paper.
        let args: [String: Any] = ["sessionId": appearanceSessionId, "revision": session.appearanceRevision,
                                   "dark": colorScheme == .dark]
        Task { try? await store.command("reader.appearance", args) }
    }
    /// Resolves the reading font to the PostScript name CoreText needs. The
    /// footer sits outside the rendered page, so without this it would always
    /// use the app's default face instead of the book's body font.
    private func loadBodyFont() async {
        guard !reader.isPdf else { return }
        guard let list: ReaderFontList = try? await store.request("reader.fonts") else { return }
        for option in list.fonts where option.kind == "download" && option.installed {
            guard let path = option.path, FileManager.default.fileExists(atPath: path) else { continue }
            CTFontManagerRegisterFontsForURL(URL(fileURLWithPath: path) as CFURL, .process, nil)
        }
        let name = list.fonts.first(where: { $0.key == store.preferences.readerFontFamily })?.previewName ?? ""
        bodyFontName = name.isEmpty ? "KingHwaOldSong" : name
    }
    private func readerContent(surfaceTop: CGFloat, bodyInset: CGFloat) -> some View {
        ZStack {
            if !reader.ready && entryInteractive {
                VStack(spacing: 16) {
                    if (loadingChromeVisible && activeOpenTransition == nil) || reader.error != nil {
                        Text(book.title).font(NativeTheme.font(21, relativeTo: .title2)).multilineTextAlignment(.center)
                        if let error = reader.error {
                            Text(error).foregroundStyle(NativeTheme.secondary).multilineTextAlignment(.center).accessibilityIdentifier("reader.error")
                        } else if isDownloadingBook {
                            NativeReaderDownloadProgressView(
                                message: reader.loadingMessage ?? L("正在加载书籍…"),
                                progress: reader.downloadProgress ?? store.transferProgress(for: book.id)?.progress,
                                completedBytes: reader.downloadCompletedBytes,
                                totalBytes: reader.downloadTotalBytes
                            )
                        } else {
                            ProgressView(L("正在打开书籍…"))
                        }
                    }
                }.padding(32).frame(maxWidth: .infinity, maxHeight: .infinity).background(paper.ignoresSafeArea())
                    .accessibilityElement(children: .contain).accessibilityIdentifier("reader.loading")
                    .transition(.opacity)
            }
            VStack(spacing: 0) {
                Spacer(minLength: 0)
                if !reader.chromeVisible && footerVisible && reader.ready {
                    HStack {
                        Text(reader.chapter).lineLimit(1)
                        Spacer(minLength: 12)
                        Text(reader.position).monospacedDigit().lineLimit(1).minimumScaleFactor(0.85)
                            .layoutPriority(1).accessibilityIdentifier("reader.position")
                            .modifier(NativeReaderTestProgressValue(progress: reader.progress))
                    }.font(footerFont).foregroundStyle(NativeTheme.muted).padding(.horizontal, 24).frame(height: footerHeight)
                        // The page already reserves this footer space. Keep it
                        // transparent so the continuous ambient wash remains
                        // visible instead of ending at an opaque paper strip.
                        .allowsHitTesting(false)
                        .accessibilityElement(children: .contain).accessibilityIdentifier("reader.footer")
                        .overlay(NativeReaderFooterTapTarget(action: { run("showChrome") }))
                }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .NSProcessInfoPowerStateDidChange)
            .receive(on: DispatchQueue.main)) { _ in
            syncSystemLowPowerMode()
        }
        .animation(.easeOut(duration: 0.16), value: reader.ready)
        .accessibilityElement(children: .contain).accessibilityIdentifier("reader.page")
        .overlay(alignment: .top) {
            if reader.placingPageNote == true {
                Button { run("pageNote.place", ["enabled": false, "sessionId": appearanceSessionId]) } label: {
                    Label(L("轻点页面添加批注，点此取消"), systemImage: "xmark.circle")
                        .font(.callout).padding(.horizontal, 16).frame(minHeight: 44)
                }.buttonStyle(.plain)
                    .modifier(NativeLiquidGlassSurface.readerToolbar(shape: Capsule(), compact: true))
                    .padding(.top, surfaceTop + 8).accessibilityIdentifier(reader.isPdf ? "reader.pdf.cancelNote" : "reader.manga.cancelNote")
            }
        }
        .overlay {
            GeometryReader { geometry in
                if let text = reader.selectedText, panel == nil, noteRequest == nil, dictionaryTerm == nil, !showingSearchResults {
                    let bounds = reader.selectionBounds?.inContent(
                        topOffset: surfaceTop, height: max(1, geometry.size.height - readerBottomInset))
                    if let start = bounds?.start, let end = bounds?.end {
                        NativeSelectionHandles(start: start, end: end, inkRGB: bounds?.inkRGB) { leading, step in
                            run("adjustSelection", ["sessionId": appearanceSessionId, "start": leading, "step": step])
                        }
                        .offset(y: surfaceTop)
                    }
                    let barWidth = NativeSelectionToolbarLayout.width(in: geometry.size)
                    selectionBar(text, width: barWidth)
                        .frame(width: barWidth,
                               height: NativeSelectionToolbarLayout.height)
                        .position(NativeSelectionToolbarLayout.position(bounds: bounds,
                            in: geometry.size, chromeVisible: reader.chromeVisible,
                            speechVisible: speechBarVisible, bottomInset: readerBottomInset))

                    if showingHighlightPalette {
                        NativeSelectionHighlightBar(
                            currentStyle: NativeHighlightStyle.normalize(store.preferences.readerHighlightStyle),
                            currentColorHex: NativeHighlightPalette.normalizeHex(store.preferences.readerHighlightColor),
                            onSelectStyle: { style in
                                let color = style == .marker
                                    ? NativeHighlightPalette.normalizeHex(store.preferences.readerHighlightColor)
                                    : "#000000"
                                applySelectionHighlight(style: style.rawValue, color: color)
                            },
                            onSelectColor: { option in
                                applySelectionHighlight(style: NativeHighlightStyle.marker.rawValue, color: option.hex)
                            }
                        )
                        .frame(maxWidth: min(360, max(0, geometry.size.width - 16)))
                        .position(NativeSelectionToolbarLayout.palettePosition(bounds: bounds,
                            in: geometry.size, chromeVisible: reader.chromeVisible,
                            speechVisible: speechBarVisible, bottomInset: readerBottomInset))
                    }
                }
            }
            .transaction { $0.animation = nil }
        }
        // Keep the overlay as wide as the reading column even without a footer.
        .frame(maxWidth: .infinity)
        .overlay {
            GeometryReader { geometry in
                if let footnote = session.footnote, panel == nil,
                   !showingSearchResults, reader.selectedText == nil {
                    let layout = NativeFootnoteCardLayout(
                        footnote, cardHeight: footnoteCardHeight, in: geometry.size,
                        bodyInset: bodyInset, surfaceTop: surfaceTop,
                        bottomInset: readerBottomInset, chromeVisible: reader.chromeVisible)
                    ZStack {
                        Button(action: dismissFootnote) {
                            Color.clear.contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel(footnote.isMedia ? L("关闭图表") : L("关闭注释"))
                        NativeReaderFootnoteCard(
                            footnote: footnote, cardWidth: layout.width,
                            close: dismissFootnote, jump: jumpToFootnote, openMedia: openFootnoteMedia)
                            .frame(width: layout.width)
                            .background(GeometryReader { proxy in
                                Color.clear.preference(key: NativeFootnoteCardHeightKey.self, value: proxy.size.height)
                            })
                            .position(layout.center)
                    }
                }
            }
        }
        .onPreferenceChange(NativeFootnoteCardHeightKey.self) { height in
            if height > 0 { footnoteCardHeight = height }
        }
        .fullScreenCover(item: $session.media) { media in
            NativeReaderMediaViewer(media: media) { session.media = nil }
        }
        .onChange(of: panel) { _ in dismissFootnote() }
        .onChange(of: assistantOpen) { _ in dismissFootnote() }
        .onChange(of: showingSearchResults) { _ in dismissFootnote() }
        .onChange(of: reader.selectedText) { _ in dismissFootnote() }
        // Initial pagination and TOC resolution can update footer labels after
        // an early marker tap. Only actual navigation should close its note;
        // nil and the first revision (0) describe the same opening position.
        .onChange(of: reader.navigationRevision ?? 0) { _ in dismissFootnote() }
    }
    private func dismissFootnote() {
        guard session.footnote != nil else { return }
        session.footnote = nil
        store.perform { try? await store.command("reader.footnoteDismiss") }
    }
    private func jumpToFootnote() {
        guard session.footnote?.canJump == true else { return }
        session.footnote = nil
        store.perform { try await store.command("reader.footnoteJump") }
    }
    private func openFootnoteMedia() {
        guard session.footnote?.isMedia == true else { return }
        session.footnote = nil
        store.perform { try await store.command("reader.footnoteOpenMedia") }
    }
    private func returnFromFootnote() {
        guard !returningFromFootnote else { return }
        returningFromFootnote = true
        store.perform {
            defer { returningFromFootnote = false }
            try await store.command("reader.footnoteReturn")
        }
    }
    private func cancelSearchRequest() {
        let requestId = searchResults.searchId
        searchResults.clearRequest()
        searchGeneration += 1
        if !requestId.isEmpty {
            store.perform { try? await store.command("reader.searchCancel", ["searchId": requestId]) }
        }
    }
    private func closeSearch() {
        pendingSearch?.cancel(); pendingSearch = nil
        searchFocused = false; searchComposing = false; showingSearchResults = false
        withAnimation(.easeOut(duration: 0.2)) { searching = false }
    }
    private func dismissSearchResults() { closeSearch() }

    private var trimmedSearchQuery: String {
        searchQuery.trimmingCharacters(in: .whitespacesAndNewlines)
    }
    private func scheduleLiveSearch() {
        guard searching, !searchComposing else { return }
        pendingSearch?.cancel(); pendingSearch = nil
        let query = trimmedSearchQuery
        showingSearchResults = !query.isEmpty
        if query == searchResults.query, !searchResults.searchId.isEmpty { return }

        cancelSearchRequest()
        exitSearchNavigation()
        searchResults.reset(searchId: "", query: query, busy: !query.isEmpty)
        guard !query.isEmpty else { return }
        pendingSearch = Task {
            do { try await Task.sleep(nanoseconds: 250_000_000) }
            catch { return }
            guard !Task.isCancelled, searching, !searchComposing, query == trimmedSearchQuery else { return }
            startSearchRequest()
        }
    }
    private func startSearchRequest() {
        searchResults.startRequest(searchId: UUID().uuidString)
        searchGeneration += 1
    }
    private func submitSearch() {
        guard !jumpingToSearch, !searchComposing, !trimmedSearchQuery.isEmpty else { return }
        scheduleLiveSearch()
        searchFocused = false
        pendingSearch?.cancel(); pendingSearch = nil
        if searchResults.searchId.isEmpty { startSearchRequest() }
    }
    private func continueSearch() {
        guard !jumpingToSearch, !searchResults.busy, searchResults.hasMore,
              !searchResults.searchId.isEmpty else { return }
        searchFocused = false
        let requestId = searchResults.searchId
        searchResults.beginContinue()
        store.perform {
            do {
                let _: Done = try await store.request(
                    "reader.searchMore", ["searchId": requestId])
            } catch {
                if requestId == searchResults.searchId {
                    searchResults.failContinue(error: error.localizedDescription)
                }
            }
        }
    }
    private func openSearchResults(focus: Bool) {
        withAnimation(.easeOut(duration: 0.2)) { searching = true }
        searchFocused = focus; searchComposing = false
        scheduleLiveSearch()
    }
    private func exitSearchNavigation() {
        guard searchCursor.hitId != nil else { return }
        searchCursor.clear()
        run("searchClearHighlight")
    }
    private func jumpToSearch(_ hit: ReaderSearchHit) {
        guard !jumpingToSearch, !searchResults.searchId.isEmpty else { return }
        searchFocused = false
        jumpingToSearch = true
        let requestId = searchResults.searchId
        let revision = reader.navigationRevision
        store.perform {
            defer { jumpingToSearch = false }
            let reply: ReaderSearchJumpReply = try await store.request(
                "reader.searchJump", ["id": hit.id, "searchId": requestId])
            guard reply.jumped, requestId == searchResults.searchId, revision == reader.navigationRevision else { return }
            searchCursor.select(hit.id, navigationRevision: revision)
            closeSearch()
        }
    }
    private func moveSearchHit(_ direction: Int) {
        guard let id = searchCursor.neighbor(direction, in: searchResults.hits.map(\.id)),
              let hit = searchResults.hits.first(where: { $0.id == id }) else { return }
        jumpToSearch(hit)
    }
    private func searchNavigationBar(index: Int) -> some View {
        HStack(spacing: 0) {
            Button { moveSearchHit(-1) } label: {
                Image(systemName: "chevron.left").frame(width: 44, height: 44).contentShape(Rectangle())
            }.disabled(index == 0 || jumpingToSearch)
                .accessibilityLabel(L("上一条搜索结果")).accessibilityIdentifier("reader.search.previous")
            Button { openSearchResults(focus: false) } label: {
                HStack(spacing: 4) {
                    Image(systemName: "magnifyingglass").font(.system(size: 11))
                    let count = searchResults.hits.count
                    let moreSuffix = (!searchResults.isFinal || searchResults.hasMore) ? "+" : ""
                    Text("\(index + 1)/\(count)\(moreSuffix)")
                        .monospacedDigit().font(NativeTheme.font(13)).lineLimit(1)
                }.frame(minWidth: 76, minHeight: 44).contentShape(Rectangle())
            }.disabled(toolBlocksSearch)
                .accessibilityLabel(L("第 {0} 条，共 {1} 条搜索结果", index + 1, searchResults.hits.count))
                .accessibilityIdentifier("reader.search.cursor")
            Button { moveSearchHit(1) } label: {
                Image(systemName: "chevron.right").frame(width: 44, height: 44).contentShape(Rectangle())
            }.disabled(index + 1 >= searchResults.hits.count || jumpingToSearch)
                .accessibilityLabel(L("下一条搜索结果")).accessibilityIdentifier("reader.search.next")
            Button(action: exitSearchNavigation) {
                Image(systemName: "xmark").font(.system(size: 14))
                    .frame(width: 44, height: 44).contentShape(Rectangle())
            }.disabled(jumpingToSearch).accessibilityLabel(L("退出搜索条目导航")).accessibilityIdentifier("reader.search.navigation.close")
        }.font(.system(size: 17)).buttonStyle(.plain)
            .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 16, style: .continuous), compact: true))
            .accessibilityElement(children: .contain).accessibilityIdentifier("reader.search.navigation")
    }

    private var topBar: some View {
        HStack(spacing: 0) {
            Button {
                if searching { closeSearch(); return }
                closing = true
                Task { await store.closeReader(); closing = false }
            } label: {
                Group { if closing { ProgressView() } else { Image(systemName: "chevron.left") } }
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
                .disabled(closing || jumpingToSearch).accessibilityLabel(searching ? L("关闭搜索") : L("退出阅读")).accessibilityIdentifier("reader.close")
            ZStack(alignment: .trailing) {
                if searching {
                    NativeSearchField(text: $searchQuery, prompt: L("搜索全书"), focused: $searchFocused,
                                      identifier: "reader.search.query", submit: submitSearch)
                        .disabled(jumpingToSearch)
                        .transition(.move(edge: .trailing).combined(with: .opacity))
                } else {
                    Text(book.title).font(NativeTheme.font(14)).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                }
            }.frame(maxWidth: .infinity, minHeight: 44).padding(.horizontal, 2).clipped()
            if searching {
                Button(action: closeSearch) {
                    Image(systemName: "xmark").font(.system(size: 15)).frame(width: 44, height: 44)
                        .contentShape(Rectangle())
                }
                    .disabled(jumpingToSearch).accessibilityLabel(L("关闭搜索")).accessibilityIdentifier("reader.search.close")
            } else {
                Button {
                    openSearchResults(focus: true)
                } label: {
                    Image(systemName: "magnifyingglass").frame(width: 44, height: 44)
                        .contentShape(Rectangle())
                }.disabled(!reader.ready).accessibilityLabel(L("搜索全书")).accessibilityIdentifier("reader.search")
            }
            if reader.isPdf && !searching {
                ForEach([-1, 1], id: \.self) { direction in
                    Button { run("pdf.history", ["direction": direction, "sessionId": appearanceSessionId]) } label: {
                        Image(systemName: direction < 0 ? "arrow.uturn.backward" : "arrow.uturn.forward")
                            .frame(width: 40, height: 44).contentShape(Rectangle())
                    }
                    .disabled((direction < 0 ? reader.pdfBack : reader.pdfForward) != true)
                    .accessibilityLabel(direction < 0 ? L("返回上次位置") : L("前往下次位置"))
                    .accessibilityIdentifier(direction < 0 ? "reader.pdf.back" : "reader.pdf.forward")
                }
            }
            Button { run("bookmark") } label: {
                Image(systemName: reader.bookmark ? "bookmark.fill" : "bookmark").frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
                .disabled(!reader.ready).accessibilityLabel(L("书签")).accessibilityIdentifier("reader.bookmark")
        }.font(.system(size: 19, weight: .regular)).buttonStyle(NativeGlassToolbarButtonStyle()).padding(4)
            .modifier(NativeLiquidGlassSurface.readerToolbar(shape: Capsule(), compact: true))
            .accessibilityElement(children: .contain).accessibilityIdentifier("reader.topToolbar")
            .padding(.horizontal, chromeSideInset).padding(.top, 8)
    }
    private var bottomBar: some View {
        VStack(spacing: 0) {
            HStack { Text(reader.chapter).lineLimit(1); Spacer(); Text("\(seekProgress, specifier: "%.0f")%") }
                .font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
            HStack(spacing: 0) {
                Button { run("chapter", ["direction": -1]) } label: {
                    Image(systemName: "backward.end").frame(width: 36, height: 44)
                        .contentShape(Rectangle())
                }.accessibilityLabel(L("上一章或上一页"))
                Slider(value: $seekProgress, in: 0...100, onEditingChanged: { editing in
                    dragging = editing
                    if editing && (reader.isAutoScrolling == true || reader.isMangaAutoScrolling) {
                        run("autoScroll", ["sessionId": appearanceSessionId, "enabled": false])
                    }
                    if !editing { run("seek", ["progress": seekProgress]) }
                }).accessibilityLabel(L("阅读进度")).accessibilityIdentifier("reader.progress")
                Button { run("chapter", ["direction": 1]) } label: {
                    Image(systemName: "forward.end").frame(width: 36, height: 44)
                        .contentShape(Rectangle())
                }.accessibilityLabel(L("下一章或下一页"))
            }.font(.system(size: 17, weight: .regular)).buttonStyle(NativeGlassToolbarButtonStyle()).padding(.horizontal, -10).padding(.top, 2)
            HStack(spacing: 0) {
                tool(L("目录"), "list.bullet", identifier: "reader.目录", compactKey: "contents") { panel = .toc }
                speechTool
                tool("AI", "sparkles", identifier: "reader.AI") { openAssistant(with: "") }
                tool(reader.isPdf ? L("显示") : L("排版"), "Aa", identifier: reader.isPdf ? "reader.显示" : "reader.排版", compactKey: reader.isPdf ? nil : "type") { panel = .typography }
                    .popover(isPresented: typographyPopover, arrowEdge: .bottom) {
                        NativeTypographyPanel(
                            store: store,
                            isPdf: reader.isPdf,
                            sessionId: appearanceSessionId,
                            isAutoScrolling: reader.isAutoScrolling == true || reader.isMangaAutoScrolling,
                            isPopover: true,
                            popoverMaxHeight: viewportHeight > 0 ? viewportHeight : 800
                        ) { self.panel = nil }
                            .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(NativeTheme.ink)
                            .preferredColorScheme(readerColorScheme)
                    }
            }
        }.padding(.horizontal, 18).padding(.top, 14).padding(.bottom, 8)
            .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 26, style: .continuous)))
            .overlay(alignment: .top) {
                if dragging && reader.isManga {
                    NativeMangaScrubPreview(store: store, sessionId: appearanceSessionId, progress: $seekProgress,
                                            height: min(160, max(76, viewportHeight - 248)))
                        .id(appearanceSessionId)
                }
            }
            .onDisappear { dragging = false }
            .accessibilityElement(children: .contain).accessibilityIdentifier("reader.toolbar")
            .padding(.horizontal, chromeSideInset)
            .frame(maxWidth: NativeAdaptiveLayout.readerToolsMaxWidth)
            .frame(maxWidth: .infinity)
    }
    private func openSpeechPlayer() {
        if searching { closeSearch() }
        dismissFootnote()
        assistantInputFocused = false
        speechPlayerPresented = true
    }

    @ViewBuilder private var speechTool: some View {
        let button = tool(L("听书"), "headphones", identifier: "reader.听书", action: openSpeechPlayer)
        if supportsSpeechCache {
            button.contextMenu {
                Button { panel = .speechCache } label: {
                    Label(L("离线听书"), systemImage: "arrow.down.circle")
                }
                .accessibilityIdentifier("reader.speech.cache.menu")
            }
            .accessibilityAction(named: Text(L("离线听书"))) { panel = .speechCache }
        } else {
            button
        }
    }

    @ViewBuilder
    private func pageTabs(safeInsets: EdgeInsets, margin: CGFloat) -> some View {
        if !reader.isPdf, !reader.isManga, !closing {
            // Keep the rail mounted while reading so a turn or overlay doesn't reset its scroll position.
            let interactive = reader.ready && !jumpingToPageTab && !jumpingToSearch && !dragging
                && reader.selectedText == nil && session.footnote == nil && noteRequest == nil
                && !searching && !showingSearchResults && !speechPlayerPresented && panel == nil
                && pageTabRequest == nil && dictionaryTerm == nil && session.media == nil
            NativeReaderPageTabs(stream: session.pageTabs, mode: store.preferences.readerPageTabMode,
                chrome: reader.chromeVisible, margin: margin,
                top: safeInsets.top + (reader.chromeVisible ? 60 : 4),
                bottom: NativePageTabLayout.bottomInset(
                    safeBottom: safeInsets.bottom,
                    chromeVisible: reader.chromeVisible,
                    footerVisible: footerVisible,
                    footerHeight: footerHeight,
                    speechPresented: speechPlayerPresented,
                    speechBarVisible: speechBarVisible,
                    speechControlsHeight: speechControlsHeight
                ),
                onJump: jumpToPageTab,
                onEdit: { tab in
                    pageTabRequest = NativePageTabRequest(quote: tab.quote, tab: tab)
                })
            .environment(\.colorScheme, readerColorScheme)
            .allowsHitTesting(interactive)
            .accessibilityHidden(!interactive)
        }
    }

    private func jumpToPageTab(_ tab: NativePageTab) {
        guard !jumpingToPageTab, !closing, session.appearanceSessionId == appearanceSessionId else { return }
        jumpingToPageTab = true
        exitSearchNavigation()
        store.perform {
            defer { jumpingToPageTab = false }
            try await store.command("reader.pageTabJump", ["sessionId": appearanceSessionId, "id": tab.id])
        }
    }

    private func selectionBar(_ text: String, width: CGFloat) -> some View {
        let lookup = NativeSelectionLookup.primary(for: text)
        let dictionary = { selectedText = text; dictionaryTerm = text }
        let translate = { selectedText = text; panel = .translation }
        return HStack(spacing: 0) {
            selectionAction(L("复制"), "doc.on.doc", identifier: "reader.复制") {
                UIPasteboard.general.string = text; run("clearSelection"); store.showToast(L("已复制"), success: true)
            }
            selectionUnderlineAction(
                action: {
                    let style = NativeHighlightStyle.normalize(store.preferences.readerHighlightStyle)
                    let color = style == .marker
                        ? NativeHighlightPalette.normalizeHex(store.preferences.readerHighlightColor)
                        : "#000000"
                    applySelectionHighlight(style: style.rawValue, color: color)
                },
                onLongPress: {
                    UIImpactFeedbackGenerator(style: .medium).impactOccurred()
                    showingHighlightPalette = true
                }
            )
            selectionAction(L("笔记"), "square.and.pencil", identifier: "reader.笔记", xOffset: 0.2, yOffset: -1.5) { beginNote(text) }
            if lookup == .dictionary {
                selectionAction(L("词典"), "book", identifier: "reader.词典", xOffset: 0.33, action: dictionary)
            } else {
                selectionAction(L("翻译"), "character.bubble", identifier: "reader.翻译", xOffset: 0.25, action: translate)
            }
            Menu {
                if lookup == .dictionary {
                    Button(action: translate) { Label(L("翻译"), systemImage: "character.bubble") }
                        .accessibilityIdentifier("reader.翻译")
                } else {
                    Button(action: dictionary) { Label(L("词典"), systemImage: "book") }
                        .accessibilityIdentifier("reader.词典")
                }
                Button { openAssistant(with: text) } label: {
                    Label(L("AI 助手"), systemImage: "sparkles")
                }.accessibilityIdentifier("reader.AI")
                Button {
                    store.perform {
                        try await store.command("reader.clearSelection")
                        try await store.command("reader.showChrome")
                        searching = true; searchQuery = text; submitSearch()
                    }
                } label: { Label(L("搜索"), systemImage: "magnifyingglass") }
                    .accessibilityIdentifier("reader.搜索")
                Button { run("selectionSpeech") } label: {
                    Label(L("朗读"), systemImage: "speaker.wave.2")
                }.accessibilityIdentifier("reader.朗读")
                if !reader.isPdf && !reader.isManga {
                    Button { pageTabRequest = NativePageTabRequest(quote: text) } label: {
                        Label(L("页边贴"), systemImage: "tag")
                    }.accessibilityIdentifier("reader.pageTab.add")
                }
            } label: {
                Image(systemName: "ellipsis")
                    .font(.system(size: 18, weight: .regular))
                    .frame(width: NativeSelectionToolbarLayout.actionWidth, height: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(NativeGlassToolbarButtonStyle())
            .accessibilityLabel(L("更多"))
            .accessibilityIdentifier("reader.selection.more")
        }
        .frame(width: width, height: NativeSelectionToolbarLayout.height)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: Capsule(), compact: true))
        .accessibilityElement(children: .contain).accessibilityIdentifier("reader.selection.toolbar")
    }
    private func selectionAction(
        _ title: String,
        _ symbol: String,
        identifier: String,
        xOffset: CGFloat = 0,
        yOffset: CGFloat = 0,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 18, weight: .regular))
                .offset(x: xOffset, y: yOffset)
                .frame(width: 22, height: 22, alignment: .center)
                .frame(width: NativeSelectionToolbarLayout.actionWidth, height: 44)
                .contentShape(Rectangle())
        }.buttonStyle(NativeGlassToolbarButtonStyle()).accessibilityLabel(title).accessibilityIdentifier(identifier)
    }
    private func selectionUnderlineAction(
        action: @escaping () -> Void,
        onLongPress: @escaping () -> Void
    ) -> some View {
        let accent = NativeHighlightPalette.accentColor(
            style: store.preferences.readerHighlightStyle,
            hex: store.preferences.readerHighlightColor
        )
        return Button {
            if suppressNextHighlightTap {
                suppressNextHighlightTap = false
                return
            }
            action()
        } label: {
            ZStack {
                NativeSelectionUnderlineGlyph(includeBaseline: accent == nil)
                    .stroke(style: StrokeStyle(lineWidth: 1.5, lineCap: .round, lineJoin: .round))
                if let accent {
                    // Keep active highlight feedback centered directly in the underline bar
                    // instead of a corner dot that pulls the glyph off-center.
                    Capsule()
                        .fill(accent)
                        .frame(width: 18, height: 3.0)
                        .overlay(Capsule().stroke(NativeTheme.ink.opacity(0.22), lineWidth: 0.45))
                        .offset(y: 8.0)
                }
            }
            .frame(width: 18, height: 18, alignment: .center)
            .frame(width: 22, height: 22, alignment: .center)
            .frame(width: NativeSelectionToolbarLayout.actionWidth, height: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(NativeGlassToolbarButtonStyle())
        .simultaneousGesture(
            LongPressGesture(minimumDuration: 0.32, maximumDistance: 18)
                .onEnded { _ in
                    suppressNextHighlightTap = true
                    onLongPress()
                }
        )
        .accessibilityLabel(L("划线"))
        .accessibilityIdentifier("reader.划线")
    }
    private func tool(_ title: String, _ image: String, identifier: String, compactKey: String? = nil, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            VStack(spacing: 2) {
                if image == "Aa" { Text("Aa").font(NativeTheme.font(16)).frame(height: 21) }
                else { Image(systemName: image).font(.system(size: 21, weight: .regular)).frame(height: 21) }
                Text(compactKey.map { NativeLocalization.compact($0, fallback: title) } ?? title)
                    .font(NativeTheme.font(11, relativeTo: .caption2))
                    .lineLimit(NativeLocalization.language == "en-US" ? nil : 1)
                    .minimumScaleFactor(NativeLocalization.language == "en-US" ? 1 : 0.72)
                    .fixedSize(horizontal: false, vertical: true)
            }.frame(maxWidth: .infinity).frame(minHeight: 52).contentShape(Rectangle())
        }
            .buttonStyle(NativeGlassToolbarButtonStyle()).accessibilityLabel(Text(title)).accessibilityIdentifier(identifier)
    }
    @ViewBuilder private func panelContent(_ panel: ReaderPanel) -> some View {
        switch panel {
        case .toc: NativeReaderTocView(store: store, isPdf: reader.isPdf, paper: paper,
                                      usesAmbient: store.preferences.readerThemeFollowsAppearance && store.isColorfulModeActive,
                                      ambientOpacity: appColorScheme == .dark ? 0.14 : 0.10,
                                      close: { self.panel = nil })
        case .typography: EmptyView() // Presented separately as a sheet or popover.
        case .speech: NativeSpeechSettings(store: store, close: { self.panel = nil })
        case .speechCache:
            NativeReaderSpeechCache(store: store, onVoice: { self.panel = .speech }) { id in
                guard self.panel == .speechCache, !closing, session.appearanceSessionId == appearanceSessionId else { return }
                pendingCacheJobID = id
                speechCacheJob = nil
            }
        case .assistant: NativeAssistant(
            store: store,
            chat: session.aiChat(for: book.id),
            book: book,
            initialSelection: selectedText,
            isSidebar: false,
            onJumpToSource: jumpToAiSource,
            onClose: { assistantOpen = false })
        case .translation: NativeTranslation(store: store, text: selectedText)
        case .info: ScrollView { Text(dialog?.text ?? "").textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading).padding(24) }
        }
    }

    private func beginNote(
        _ quote: String,
        annotationId: String? = nil,
        pageDraftId: String? = nil,
        isPageNote: Bool = false,
        initial: String = "",
        style: String? = nil,
        color: String? = nil
    ) {
        selectedText = quote
        let resolvedStyle = NativeHighlightStyle.normalize(style ?? store.preferences.readerHighlightStyle).rawValue
        let resolvedColor = NativeHighlightPalette.normalizeHex(
            color ?? (resolvedStyle == NativeHighlightStyle.marker.rawValue ? store.preferences.readerHighlightColor : "#000000")
        )
        noteRequest = ReaderNoteRequest(
            quote: quote,
            annotationId: annotationId,
            pageDraftId: pageDraftId,
            isPageNote: isPageNote,
            initialNote: initial,
            initialStyle: resolvedStyle,
            initialColor: resolvedColor
        )
    }

    private func applySelectionHighlight(style: String, color: String) {
        showingHighlightPalette = false
        suppressNextHighlightTap = false
        run("annotate", ["note": "", "style": style, "color": color])
    }

    private func dismissNoteEditor() {
        noteRequest = nil
    }

    private func dismissDictionaryCard() {
        dictionaryTerm = nil
    }

    @ViewBuilder
    private func ambientOverlay(size: CGSize) -> some View {
        if !powerSavingActive && store.preferences.readerThemeFollowsAppearance && store.isColorfulModeActive {
            // The wash spans the entire window, including safe areas and
            // iPad margins, without shrinking the transition surface.
            NativeAmbientWash()
                .opacity(appColorScheme == .dark ? 0.14 : 0.10)
                .frame(width: size.width, height: size.height)
                .allowsHitTesting(false)
                .accessibilityHidden(true)
        }
    }

    @ViewBuilder
    private func statusBarBackdrop(height: CGFloat, width: CGFloat) -> some View {
        Group {
            if height > 0 {
                ZStack {
                    Rectangle().fill(.regularMaterial)
                    paper.opacity(0.45)
                }
                .frame(width: width, height: height)
                .mask(
                    LinearGradient(
                        stops: [
                            .init(color: .black, location: 0.0),
                            .init(color: .black, location: 0.65),
                            .init(color: .black.opacity(0.6), location: 0.82),
                            .init(color: .clear, location: 1.0)
                        ],
                        startPoint: .top,
                        endPoint: .bottom
                    )
                )
                .allowsHitTesting(false)
                .accessibilityHidden(true)
                .transition(.opacity)
            }
        }
        .animation(.easeOut(duration: 0.16), value: height > 0)
    }

    @ViewBuilder
    private func topChromeOverlay(
        safeInsets: EdgeInsets,
        readingViewportWidth: CGFloat,
        openTransition: NativeBookOpenTransition?
    ) -> some View {
        VStack(spacing: 8) {
            if openTransition == nil,
               NativeBookOpenTransitionPolicy.shouldShowReaderTopBar(
                   chromeVisible: reader.chromeVisible,
                   ready: reader.ready,
                   searching: searching,
                   hasError: reader.error != nil,
                   loadingChromeVisible: loadingChromeVisible
               ) {
                topBar.layoutPriority(1)
            }
            if !speechPlayerPresented, let id = searchCursor.hitId, !searching, let index = searchResults.hits.firstIndex(where: { $0.id == id }) {
                searchNavigationBar(index: index)
                    .padding(.top, reader.chromeVisible ? 0 : 8)
                    .transition(.opacity)
            }
            if !speechPlayerPresented && !showingSearchResults && reader.footnoteReturnVisible {
                Button(action: returnFromFootnote) {
                    HStack(spacing: 6) {
                        Image(systemName: "arrow.uturn.backward")
                            .font(.system(size: 12, weight: .semibold))
                        Text(L("返回原文")).font(NativeTheme.font(13))
                    }
                    .padding(.horizontal, 16)
                    .frame(minHeight: 40)
                    .contentShape(RoundedRectangle(cornerRadius: 16))
                }
                .buttonStyle(.plain)
                .disabled(returningFromFootnote)
                .modifier(NativeFloatingSurface())
                .contentShape(RoundedRectangle(cornerRadius: 16))
                .padding(.top, reader.chromeVisible ? 0 : 8)
                .accessibilityIdentifier("reader.footnote.return")
                .transition(.opacity)
            }
            if showingSearchResults {
                NativeReaderSearchResults(hits: searchResults.hits, query: searchResults.query, busy: searchResults.busy,
                                          loadingMore: searchResults.loadingMore, hasMore: searchResults.hasMore,
                                          isPdf: reader.isPdf, scanned: searchResults.scanned, total: searchResults.total,
                                          error: searchResults.error, jumping: jumpingToSearch,
                                          pick: jumpToSearch, loadMore: continueSearch, close: dismissSearchResults)
                    .frame(maxHeight: searchResults.hits.isEmpty ? 58 : min(340, CGFloat(searchResults.hits.count) * 96 + (searchResults.hasMore ? 96 : 38)))
                    .modifier(NativeFloatingSurface()).padding(.horizontal, 12)
            }
            Spacer(minLength: 0)
        }
        .padding(.bottom, showingSearchResults ? keyboardHeight : 0)
        .frame(maxWidth: NativeAdaptiveLayout.readerToolsMaxWidth)
        .frame(width: readingViewportWidth)
        .frame(maxHeight: .infinity, alignment: .top)
        .padding(.top, safeInsets.top)
        .padding(.bottom, safeInsets.bottom)
        .padding(.leading, safeInsets.leading)
    }

    @ViewBuilder
    private func bottomChromeOverlay(
        safeInsets: EdgeInsets,
        readingViewportWidth: CGFloat,
        openTransition: NativeBookOpenTransition?
    ) -> some View {
        VStack(spacing: 0) {
            Spacer(minLength: 0)
            if openTransition == nil && !showingSearchResults {
                // Toasts sit above whichever reader toolbars are showing instead of covering them.
                NativeToast(message: store.toast, bottomInset: 12)
                if speechPresentation != .hidden {
                    NativeReaderSpeechControls(
                        store: store, reader: reader, book: book, cacheJob: speechCacheJob,
                        presented: speechPlayerPresented, showingSettings: panel == .speech,
                        expand: openSpeechPlayer, collapse: { speechPlayerPresented = false },
                        contents: { panel = .toc }, settings: { panel = .speech },
                        offline: supportsSpeechCache ? { panel = .speechCache } : nil)
                    .background {
                        GeometryReader { proxy in
                            Color.clear
                                .onAppear { speechControlsHeight = proxy.size.height }
                                .onChange(of: proxy.size.height) { speechControlsHeight = $0 }
                                .onDisappear { speechControlsHeight = 0 }
                        }
                    }
                }
                if !speechPlayerPresented && !assistantOpen && reader.chromeVisible && reader.ready {
                    bottomBar
                } else if !speechPlayerPresented && footerVisible && reader.ready {
                    Color.clear
                        .frame(height: footerHeight)
                        .allowsHitTesting(false)
                }
            }
        }
        .frame(width: readingViewportWidth)
        .frame(maxHeight: .infinity, alignment: .bottom)
        .padding(.top, safeInsets.top)
        .padding(.bottom, safeInsets.bottom)
        .padding(.leading, safeInsets.leading)
        .padding(.trailing, safeInsets.trailing)
        .background {
            if speechPlayerPresented {
                Color.black.opacity(0.14)
                    .contentShape(Rectangle())
                    .onTapGesture { speechPlayerPresented = false }
                    .accessibilityHidden(true)
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.22), value: speechPlayerPresented)
        .modifier(NativeSpeechCacheObserver(store: store, sessionID: appearanceSessionId,
            suspended: panel != nil || closing,
            pendingID: $pendingCacheJobID, job: $speechCacheJob))
    }

    @ViewBuilder
    private func floatingModalOverlay(
        safeInsets: EdgeInsets,
        readingViewportWidth: CGFloat
    ) -> some View {
        if let term = dictionaryTerm {
            let bottomPad = keyboardHeight > 0 ? keyboardHeight + 12 : CGFloat(0)
            ZStack(alignment: .topLeading) {
                Color.black.opacity(0.08)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .ignoresSafeArea()
                    .onTapGesture { dismissDictionaryCard() }
                NativeFloatingDictionaryCard(store: store, initialTerm: term) {
                    dismissDictionaryCard()
                }
                .frame(width: min(440, NativeAdaptiveLayout.noteWidth(viewportWidth: readingViewportWidth)))
                .padding(.horizontal, chromeSideInset)
                .padding(.bottom, bottomPad)
                .frame(width: readingViewportWidth)
                .frame(maxHeight: .infinity, alignment: keyboardHeight > 0 ? .bottom : .center)
                .padding(.top, safeInsets.top)
                .padding(.bottom, safeInsets.bottom)
                .padding(.leading, safeInsets.leading)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .animation(.easeOut(duration: 0.22), value: keyboardHeight)
            .transition(.opacity)
        } else if let request = noteRequest {
            ZStack(alignment: .topLeading) {
                Color.black.opacity(0.06)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .ignoresSafeArea()
                    .contentShape(Rectangle())
                    .onTapGesture {
                        // Tapping outside dismisses the keyboard, not the draft.
                        UIApplication.shared.sendAction(#selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil)
                    }
                NativeFloatingNoteEditor(store: store, request: request, allowPageTab: !reader.isPdf && !reader.isManga,
                    addPageTab: {
                        pageTabRequest = NativePageTabRequest(quote: request.quote, annotationId: request.annotationId)
                    }, close: dismissNoteEditor)
                // Match the reader chrome's side inset so the floating
                // note card lines up with the top and bottom bars.
                .frame(width: NativeAdaptiveLayout.noteWidth(viewportWidth: readingViewportWidth))
                .padding(.horizontal, chromeSideInset)
                .padding(.bottom, keyboardHeight + 12)
                .frame(width: readingViewportWidth)
                .frame(maxHeight: .infinity, alignment: .bottom)
                .padding(.top, safeInsets.top)
                .padding(.bottom, safeInsets.bottom)
                .padding(.leading, safeInsets.leading)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .animation(.easeOut(duration: 0.22), value: keyboardHeight)
        }
    }

    private func assistantSidebarOverlay(
        contentWidth: CGFloat,
        sidebarWidth: CGFloat,
        topInset: CGFloat,
        safeInsets: EdgeInsets,
        fullSize: CGSize
    ) -> some View {
        let usesAmbient = store.preferences.readerThemeFollowsAppearance && store.isColorfulModeActive
        let resizing = assistantSidebarDragWidth != nil
        let assistantKeyboardInset = assistantInputFocused ? keyboardHeight : 0
        return HStack(spacing: 0) {
            Spacer(minLength: 0)
            ZStack(alignment: .leading) {
                HStack(spacing: 0) {
                    Rectangle()
                        .fill(resizing ? NativeTheme.ink.opacity(0.35) : NativeTheme.divider)
                        .frame(width: resizing ? 1.5 : 0.5)
                    NativeAssistant(
                        store: store,
                        chat: session.aiChat(for: book.id),
                        book: book,
                        initialSelection: selectedText,
                        isSidebar: true,
                        backgroundColor: .clear,
                        onJumpToSource: jumpToAiSource,
                        onClose: { assistantOpen = false },
                        onInputFocusChanged: { assistantInputFocused = $0 })
                }
                .frame(width: sidebarWidth)
                .padding(.top, topInset)
                .padding(.bottom, safeInsets.bottom + assistantKeyboardInset)
                .padding(.trailing, safeInsets.trailing)
                .background {
                    NativeReaderPaperBackground(
                        paper: paper,
                        usesAmbient: usesAmbient,
                        ambientOpacity: appColorScheme == .dark ? 0.14 : 0.10)
                }
                .contentShape(Rectangle())
                .animation(.easeOut(duration: 0.22), value: assistantKeyboardInset)
                .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(NativeTheme.ink)
                .preferredColorScheme(readerColorScheme)

                assistantResizeHandle(contentWidth: contentWidth, currentWidth: sidebarWidth)
            }
        }
        .frame(width: fullSize.width, height: fullSize.height)
    }

    private func assistantResizeHandle(contentWidth: CGFloat, currentWidth: CGFloat) -> some View {
        let resizing = assistantSidebarDragWidth != nil
        return ZStack(alignment: .leading) {
            Capsule()
                .fill(resizing ? NativeTheme.ink.opacity(0.55) : NativeTheme.muted.opacity(0.35))
                .frame(width: 3.5, height: 34)
                .padding(.leading, 3.5)
        }
        .frame(width: 16)
        .frame(maxHeight: .infinity)
        .contentShape(Rectangle())
        .accessibilityLabel(L("调整 AI 助手宽度"))
        .accessibilityIdentifier("reader.assistant.resizeHandle")
        .onTapGesture(count: 2) {
            assistantSidebarDragOrigin = nil
            assistantSidebarDragWidth = nil
            savedAssistantSidebarWidth = 0
        }
        .gesture(
            DragGesture(minimumDistance: 2, coordinateSpace: .global)
                .onChanged { value in
                    if assistantSidebarDragOrigin == nil {
                        assistantSidebarDragOrigin = currentWidth
                    }
                    let origin = assistantSidebarDragOrigin ?? currentWidth
                    assistantSidebarDragWidth = NativeAdaptiveLayout.assistantSidebarWidth(
                        contentWidth: contentWidth,
                        preferredWidth: origin - value.translation.width
                    )
                }
                .onEnded { value in
                    let origin = assistantSidebarDragOrigin ?? currentWidth
                    let resolved = NativeAdaptiveLayout.assistantSidebarWidth(
                        contentWidth: contentWidth,
                        preferredWidth: origin - value.translation.width
                    )
                    assistantSidebarDragOrigin = nil
                    assistantSidebarDragWidth = nil
                    savedAssistantSidebarWidth = Double(resolved)
                }
        )
    }

    private var keyboardPagingReversed: Bool {
        !reader.isPdf && ((reader.verticalWriting == true)
            || (store.preferences.mangaMode && store.preferences.mangaDirection == 0))
    }

    private var keyboardPagingEnabled: Bool {
        reader.ready && !closing && !searching && !showingSearchResults
            && noteRequest == nil && dictionaryTerm == nil && session.media == nil
            && panel == nil && !speechPlayerPresented && !assistantInputFocused && (!assistantOpen || docksAssistantSidebar)
    }

    @ViewBuilder
    private var readerKeyboardShortcuts: some View {
        Group {
            if keyboardPagingEnabled {
                Button("") { run("turn", ["direction": keyboardPagingReversed ? 1 : -1]) }
                    .keyboardShortcut(.leftArrow, modifiers: [])
                Button("") { run("turn", ["direction": keyboardPagingReversed ? -1 : 1]) }
                    .keyboardShortcut(.rightArrow, modifiers: [])
                Button("") { run("turn", ["direction": 1]) }
                    .keyboardShortcut(.space, modifiers: [])
            }
            if reader.ready && !closing && !toolBlocksSearch && noteRequest == nil && dictionaryTerm == nil && session.media == nil {
                Button("") { openSearchResults(focus: true) }
                    .keyboardShortcut("f", modifiers: .command)
            }
            if !closing && noteRequest == nil && dictionaryTerm == nil && session.media == nil {
                Button("") { handleEscapeShortcut() }
                    .keyboardShortcut(.escape, modifiers: [])
                Button("") {
                    closing = true
                    Task { await store.closeReader(); closing = false }
                }
                .keyboardShortcut("w", modifiers: .command)
            }
        }
        .frame(width: 0, height: 0)
        .opacity(0)
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }

    private func handleEscapeShortcut() {
        if searching || showingSearchResults { closeSearch(); return }
        if panel != nil { panel = nil; return }
        if speechPlayerPresented { speechPlayerPresented = false; return }
        if assistantOpen { assistantOpen = false; return }
        if session.footnote != nil { dismissFootnote(); return }
        if reader.selectedText != nil { run("clearSelection"); return }
        closing = true
        Task { await store.closeReader(); closing = false }
    }

    private func jumpToAiSource(_ source: AiSource) {
        if !docksAssistantSidebar {
            assistantOpen = false
        }
        store.perform {
            let _: AiJumpResult = try await store.request("reader.aiJump", [
                "isPdf": source.isPdf,
                "chapterIndex": source.chapterIndex,
                "offset": source.offset,
                "pdfPage": source.pdfPage
            ])
        }
    }

    private func openAssistant(with selection: String) {
        guard !openingAssistant else { return }
        openingAssistant = true
        store.perform {
            defer { openingAssistant = false }
            let accepted: Bool = try await store.request("settings.ai.enter")
            guard accepted, !Task.isCancelled, !closing, session.appearanceSessionId == appearanceSessionId else { return }
            selectedText = selection
            assistantOpen = true
        }
    }

    private func run(_ command: String, _ args: [String: Any] = [:]) { store.perform { try await store.command("reader.\(command)", args) } }
}

/// Strictly symmetric U + underline glyph matching the desktop selection bar proportions so
/// the icon centers cleanly alongside the other selection actions.
private struct NativeSelectionUnderlineGlyph: Shape {
    var includeBaseline = true

    func path(in rect: CGRect) -> Path {
        let w = rect.width
        let h = rect.height
        var path = Path()
        let left = rect.minX + w * 0.17
        let right = rect.maxX - w * 0.17
        let radius = (right - left) / 2
        let uTop = rect.minY + h * 0.03
        let arcCenterY = rect.minY + h * 0.73 - radius
        path.move(to: CGPoint(x: left, y: uTop))
        path.addLine(to: CGPoint(x: left, y: arcCenterY))
        path.addArc(center: CGPoint(x: rect.midX, y: arcCenterY),
                    radius: radius,
                    startAngle: .degrees(180),
                    endAngle: .degrees(0),
                    clockwise: true)
        path.addLine(to: CGPoint(x: right, y: uTop))
        if includeBaseline {
            let lineY = rect.maxY - h * 0.03
            path.move(to: CGPoint(x: rect.minX, y: lineY))
            path.addLine(to: CGPoint(x: rect.maxX, y: lineY))
        }
        return path
    }
}

struct NativeReaderTocView: View {
    @ObservedObject var store: NativeStore
    let isPdf: Bool
    let paper: Color
    let usesAmbient: Bool
    let ambientOpacity: Double
    let close: () -> Void
    @State private var items: [ReaderToc] = []
    @State private var collapsed: Set<Int> = []
    /// Large books can carry hundreds of entries; recomputing the outline on
    /// every body evaluation made every checkmark and layout pass O(n).
    @State private var parents: Set<Int> = []
    @State private var rows: [NativeReaderTocOutline.Row] = []

    private func refreshOutline() {
        parents = NativeReaderTocOutline.parentIDs(items)
        rows = NativeReaderTocOutline.visibleRows(items, collapsed: collapsed)
    }

    private var outline: some View {
        ScrollViewReader { proxy in
            List(rows) { row in
                let item = row.item
                HStack(spacing: 0) {
                    if row.hasChildren {
                        Button {
                            withAnimation(.easeInOut(duration: 0.18)) {
                                if collapsed.contains(item.id) { collapsed.remove(item.id) }
                                else { collapsed.insert(item.id) }
                            }
                        } label: {
                            Image(systemName: collapsed.contains(item.id) ? "chevron.right" : "chevron.down")
                                .font(.system(size: 12, weight: .medium)).frame(width: 32, height: 44)
                        }
                        .accessibilityLabel(L("{0}{1}的子章节", collapsed.contains(item.id) ? L("展开") : L("收起"), item.title))
                        .accessibilityIdentifier("reader.toc.toggle.\(item.id)")
                    } else if !parents.isEmpty {
                        Color.clear.frame(width: 32, height: 1)
                    }
                    Button {
                        store.perform { try await store.command("reader.jump", ["id": item.id]); close() }
                    } label: {
                        HStack {
                            Text(item.title).multilineTextAlignment(.leading).padding(.vertical, 8)
                            Spacer(minLength: 12)
                            if item.selected { Image(systemName: "checkmark") }
                        }.frame(minHeight: 44).contentShape(Rectangle())
                    }
                    .accessibilityIdentifier("reader.toc.\(item.id)")
                    .accessibilityAddTraits(item.selected ? .isSelected : [])
                }
                .padding(.leading, CGFloat(max(0, item.level) * 12)).buttonStyle(.borderless)
                .listRowInsets(EdgeInsets(top: 0, leading: 20, bottom: 0, trailing: 20))
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            }
            .listStyle(.plain)
            .modifier(NativeReaderTocMargins())
            .onChange(of: items.count) { _ in
                guard let current = items.first(where: \.selected) else { return }
                DispatchQueue.main.async { proxy.scrollTo(current.id, anchor: .center) }
            }
        }
        .onAppear {
            if isPdf { loadOutline() }
        }
    }

    private func loadOutline() {
        store.perform {
            items = try await store.request("reader.toc")
            refreshOutline()
        }
    }

    var body: some View {
        Group {
            if isPdf || store.session.state.isManga {
                NativePdfNavigation(store: store, session: store.session, close: close) { outline }
            } else { outline }
        }
        .background {
            NativeReaderPaperBackground(paper: paper, usesAmbient: usesAmbient, ambientOpacity: ambientOpacity)
        }
        .modifier(NativeReaderTocNavigationBackground())
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                if !parents.isEmpty {
                    let allCollapsed = parents.isSubset(of: collapsed)
                    Button {
                        withAnimation(.easeInOut(duration: 0.18)) {
                            if allCollapsed { collapsed.removeAll() }
                            else { collapsed = parents }
                        }
                    } label: {
                        Image(systemName: allCollapsed ? "chevron.down" : "chevron.up")
                    }
                    .accessibilityLabel(allCollapsed ? L("展开全部子目录") : L("收起全部子目录"))
                    .accessibilityIdentifier("reader.toc.toggleAll")
                }
            }
        }
        .onChange(of: collapsed) { _ in refreshOutline() }
        .task(id: store.uiLanguage) {
            if isPdf { return }
            do {
                items = try await store.request("reader.toc")
                refreshOutline()
            } catch {
                if !Task.isCancelled { store.failure = error.localizedDescription }
            }
        }
    }
}

private struct NativeReaderTocMargins: ViewModifier {
    func body(content: Content) -> some View {
        if #available(iOS 17.0, *) {
            content.scrollContentBackground(.hidden).contentMargins(.top, 0, for: .scrollContent)
        } else if #available(iOS 16.0, *) { content.scrollContentBackground(.hidden) }
        else { content }
    }
}

private struct NativeReaderPaperBackground: View {
    let paper: Color
    let usesAmbient: Bool
    let ambientOpacity: Double
    var body: some View {
        ZStack {
            paper
            if usesAmbient { NativeAmbientWash().opacity(ambientOpacity) }
        }.ignoresSafeArea().allowsHitTesting(false).accessibilityHidden(true)
    }
}

private struct NativeReaderTocNavigationBackground: ViewModifier {
    func body(content: Content) -> some View {
        if #available(iOS 16.0, *) { content.toolbarBackground(.hidden, for: .navigationBar) }
        else { content }
    }
}

private struct NativeReaderTocSheetBackground: ViewModifier {
    let enabled: Bool
    let paper: Color
    let usesAmbient: Bool
    let ambientOpacity: Double
    func body(content: Content) -> some View {
        if enabled, #available(iOS 16.4, *) {
            content.presentationBackground {
                NativeReaderPaperBackground(paper: paper, usesAmbient: usesAmbient, ambientOpacity: ambientOpacity)
            }
        } else { content }
    }
}

struct NativeReaderSearchResults: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.colorScheme) private var colorScheme
    let hits: [ReaderSearchHit]
    let query: String
    let busy: Bool
    let loadingMore: Bool
    let hasMore: Bool
    let isPdf: Bool
    let scanned: Int
    let total: Int
    let error: String?
    let jumping: Bool
    let pick: (ReaderSearchHit) -> Void
    let loadMore: () -> Void
    let close: () -> Void
    var body: some View {
        let _ = uiLocale

        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Group {
                    if let error { Text(error) }
                    else if busy && hits.isEmpty {
                        HStack(spacing: 8) {
                            ProgressView()
                            Text(scanned <= 1 ? L("正在搜索当前章节…") : L("正在搜索全书…"))
                        }
                    } else if loadingMore {
                        HStack(spacing: 8) {
                            ProgressView()
                            Text(L("正在继续搜索…"))
                        }
                    } else if busy {
                        HStack(spacing: 8) {
                            ProgressView()
                            Text(L("已找到 {0} 处，继续搜索…", hits.count))
                        }
                    } else if hasMore && total > 0 {
                        Text(isPdf
                             ? L("已找到 {0} 处（已搜索 {1}/{2} 页）", hits.count, scanned, total)
                             : L("已找到 {0} 处（已搜索 {1}/{2} 章）", hits.count, scanned, total))
                    } else {
                        Text(hits.isEmpty ? L("没有找到相关文字") : L("找到 {0} 处结果", hits.count))
                    }
                }
                Spacer(minLength: 8)
                if hasMore && !busy {
                    Button(action: loadMore) {
                        Text(L("继续搜索"))
                            .font(NativeTheme.font(12, relativeTo: .caption).weight(.medium))
                            .foregroundStyle(NativeTheme.ink)
                    }
                    .disabled(jumping)
                    .accessibilityIdentifier("reader.search.continue")
                }
            }.font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.muted)
                .padding(.horizontal, 20).padding(.top, 14).padding(.bottom, 6).accessibilityIdentifier("reader.search.status")
            ScrollView {
                LazyVStack(spacing: 0) {
                    ForEach(hits) { hit in
                        Button { pick(hit) } label: {
                            VStack(alignment: .leading, spacing: 5) {
                                Text(highlighted(hit.title)).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.muted).lineLimit(1)
                                Text(highlighted(hit.excerpt)).font(NativeTheme.font(14)).lineLimit(3).lineSpacing(5)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }.padding(.vertical, 14).contentShape(Rectangle())
                        }.disabled(jumping).accessibilityIdentifier("reader.search.hit.\(hit.id)")
                        NativeTheme.strong.frame(height: 0.5)
                    }
                    if loadingMore && !hits.isEmpty {
                        HStack(spacing: 8) {
                            ProgressView()
                            Text(L("正在继续搜索…"))
                                .font(NativeTheme.font(13, relativeTo: .subheadline))
                                .foregroundStyle(NativeTheme.muted)
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 16)
                    } else if hasMore && !busy {
                        let remaining = max(0, total - scanned)
                        Button(action: loadMore) {
                            VStack(spacing: 3) {
                                Text(L("继续搜索更多结果"))
                                    .font(NativeTheme.font(14).weight(.medium))
                                    .foregroundStyle(NativeTheme.ink)
                                if remaining > 0 {
                                    Text(isPdf ? L("还有 {0} 页未搜索", remaining) : L("还有 {0} 章未搜索", remaining))
                                        .font(NativeTheme.font(12, relativeTo: .caption))
                                        .foregroundStyle(NativeTheme.muted)
                                }
                            }
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 14)
                            .contentShape(Rectangle())
                        }
                        .disabled(jumping)
                        .accessibilityIdentifier("reader.search.loadMore")
                    }
                }.padding(.horizontal, 20).padding(.bottom, 20)
            }
        }.buttonStyle(.plain).accessibilityElement(children: .contain)
            .accessibilityIdentifier("reader.search.results").accessibilityAction(.escape, close)
    }

    private func highlighted(_ text: String) -> AttributedString {
        guard !query.isEmpty else { return AttributedString(text) }
        var result = AttributedString()
        var start = text.startIndex
        while start < text.endIndex,
              let match = text.range(of: query, options: .caseInsensitive, range: start..<text.endIndex, locale: .current),
              !match.isEmpty {
            result.append(AttributedString(text[start..<match.lowerBound]))
            var emphasis = AttributedString(text[match])
            emphasis.backgroundColor = colorScheme == .dark ? .white : .black
            emphasis.foregroundColor = colorScheme == .dark ? .black : .white
            emphasis.inlinePresentationIntent = .stronglyEmphasized
            result.append(emphasis)
            start = match.upperBound
        }
        result.append(AttributedString(text[start...]))
        return result
    }
}

private struct NativeFloatingNoteEditor: View {
    @ObservedObject var store: NativeStore
    let request: ReaderNoteRequest
    let allowPageTab: Bool
    let addPageTab: () -> Void
    let close: () -> Void
    @State private var note: String
    @State private var style: NativeHighlightStyle
    @State private var colorHex: String
    @State private var busy = false
    @State private var confirmingDelete = false
    @FocusState private var focused: Bool

    init(store: NativeStore, request: ReaderNoteRequest, allowPageTab: Bool,
         addPageTab: @escaping () -> Void, close: @escaping () -> Void) {
        self.store = store
        self.request = request
        self.allowPageTab = allowPageTab
        self.addPageTab = addPageTab
        self.close = close
        _note = State(initialValue: request.initialNote)
        _style = State(initialValue: NativeHighlightStyle.normalize(request.initialStyle))
        _colorHex = State(initialValue: NativeHighlightPalette.normalizeHex(request.initialColor))
    }

    private var isEditing: Bool { request.annotationId != nil }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .firstTextBaseline, spacing: 12) {
                Text(L("批注"))
                    .font(NativeTheme.font(17, relativeTo: .headline))
                Spacer(minLength: 0)
                if isEditing && allowPageTab {
                    Button {
                        focused = false
                        addPageTab()
                    } label: {
                        Label(L("页边贴"), systemImage: "tag")
                            .font(NativeTheme.font(14, relativeTo: .subheadline))
                    }
                    .disabled(busy)
                    .accessibilityIdentifier("reader.note.pageTab")
                }
                Button(action: close) {
                    Image(systemName: "xmark")
                        .font(.system(size: 17, weight: .regular))
                        .foregroundStyle(NativeTheme.secondary)
                        .frame(width: 28, height: 28, alignment: .center)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(L("关闭"))
                .accessibilityIdentifier("reader.note.close")
            }
            Text(request.quote)
                .font(NativeTheme.font(13, relativeTo: .footnote))
                .foregroundStyle(NativeTheme.secondary)
                .lineLimit(2)
            if request.isPageNote {
                HStack(spacing: 6) {
                    ForEach(NativeHighlightPalette.colors) { option in
                        NativeHighlightColorSwatch(option: option, isSelected: option.hex == colorHex, size: 17) {
                            colorHex = option.hex
                        }
                    }
                }
            } else { NativeHighlightStyleColorPickerRow(style: $style, colorHex: $colorHex) }
            TextEditor(text: $note)
                .font(NativeTheme.font(15, relativeTo: .body))
                .modifier(NativeScrollContentBackgroundHidden())
                .padding(.horizontal, 8)
                .padding(.vertical, 6)
                .frame(minHeight: 96, maxHeight: 150)
                .background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(NativeTheme.divider, lineWidth: 0.5))
                .focused($focused)
                .accessibilityIdentifier("reader.note.text")
            HStack(spacing: 16) {
                if isEditing {
                    Button {
                        focused = false
                        confirmingDelete = true
                    } label: {
                        Text(L("删除")).foregroundStyle(.red)
                            .frame(minWidth: 48, minHeight: 44).contentShape(Rectangle())
                    }.buttonStyle(.plain)
                        .disabled(busy)
                        .accessibilityIdentifier("reader.note.delete")
                }
                Spacer(minLength: 0)
                Button(L("取消"), action: close)
                    .buttonStyle(.plain)
                    .foregroundStyle(NativeTheme.secondary)
                    .accessibilityIdentifier("reader.note.cancel")
                Button(action: save) {
                    Text(L("保存"))
                        .font(NativeTheme.font(15, relativeTo: .body))
                        .foregroundStyle(NativeTheme.page)
                        .padding(.horizontal, 18)
                        .frame(height: 36)
                        .background(NativeTheme.ink, in: Capsule())
                        .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .opacity(busy ? 0.5 : 1)
                .disabled(busy || (request.isPageNote && note.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty))
                .accessibilityIdentifier("reader.note.save")
            }
        }
        .padding(16)
        .contentShape(Rectangle())
        .modifier(NativeFloatingSurface())
        .disabled(confirmingDelete || busy)
        .accessibilityHidden(confirmingDelete)
        .overlay {
            if confirmingDelete {
                VStack(spacing: 18) {
                    Text(L("删除批注")).font(.headline)
                    Text(L("删除后无法恢复，确定删除这条阅读资料吗？"))
                        .font(.callout).multilineTextAlignment(.center)
                    HStack(spacing: 12) {
                        Button {
                            confirmingDelete = false
                            focused = true
                        } label: {
                            Text(L("取消")).frame(maxWidth: .infinity, minHeight: 44)
                                .background(NativeTheme.sunk, in: Capsule()).contentShape(Capsule())
                        }.accessibilityIdentifier("reader.note.keep")
                        Button(action: delete) {
                            Text(L("删除")).foregroundStyle(.white).frame(maxWidth: .infinity, minHeight: 44)
                                .background(Color.red, in: Capsule()).contentShape(Capsule())
                        }.accessibilityIdentifier("reader.note.confirmDelete")
                    }.buttonStyle(.plain).disabled(busy)
                }
                .padding(24).frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(NativeTheme.surface, in: RoundedRectangle(cornerRadius: 16))
                .accessibilityElement(children: .contain).accessibilityAddTraits(.isModal)
            }
        }
        .onAppear {
            // Focus once the card is in the hierarchy, so the keyboard rises
            // for direct typing without covering the editor.
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) { focused = true }
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("reader.note.editor")
    }

    private func save() {
        guard !busy else { return }
        busy = true
        var args: [String: Any] = [
            "note": note,
            "style": style.rawValue,
            "color": style == .marker || colorHex != "#000000" ? colorHex : "#000000"
        ]
        if let annotationId = request.annotationId ?? request.pageDraftId { args["id"] = annotationId }
        args["sessionId"] = store.session.appearanceSessionId
        let command = request.pageDraftId != nil ? "reader.pageNote.save"
            : request.annotationId == nil ? "reader.annotate" : "reader.annotationEdit"
        store.perform {
            defer { busy = false }
            try await store.command(command, args)
            close()
        }
    }

    private func delete() {
        guard let annotationId = request.annotationId, !busy else { return }
        busy = true
        store.perform {
            defer { busy = false }
            try await store.command("reader.annotationDelete", ["id": annotationId])
            close()
        }
    }
}

struct NativeTranslation: View {
    @ObservedObject var store: NativeStore
    let text: String
    @State private var translated: String?
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 22) {
                Text(text).foregroundStyle(NativeTheme.secondary).textSelection(.enabled)
                Divider()
                if let translated { Text(translated).textSelection(.enabled) } else { ProgressView(L("正在翻译…")) }
            }.frame(maxWidth: .infinity, alignment: .leading).padding(24)
        }.task { do { let value: TextResult = try await store.request("reader.translate", ["text": text]); translated = value.text } catch { if !Task.isCancelled { translated = error.localizedDescription } } }
    }
}

private struct NativeAssistantSheetDetents: ViewModifier {
    let enabled: Bool
    @State private var detent: Any?

    func body(content: Content) -> some View {
        if enabled {
            if #available(iOS 16.0, *) {
                content
                    .modifier(NativeAssistantDetentsIos16())
            } else {
                content
            }
        } else {
            content
        }
    }
}

@available(iOS 16.0, *)
private struct NativeAssistantDetentsIos16: ViewModifier {
    @State private var selection: PresentationDetent = .large

    func body(content: Content) -> some View {
        content
            .presentationDetents([.medium, .large], selection: $selection)
            .presentationDragIndicator(.visible)
    }
}
