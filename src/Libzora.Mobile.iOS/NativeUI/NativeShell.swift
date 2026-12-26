import SwiftUI
import UIKit
import Combine
import ImageIO

extension NativeStore {
    var ambientFallbackCovers: [NativeVisibleCover] {
        library.filter { $0.coverPath != nil }
            .sorted { $0.updatedAt == $1.updatedAt ? $0.id < $1.id : $0.updatedAt > $1.updatedAt }
            .prefix(18).compactMap { NativeVisibleCover($0) }
    }
}

struct NativeShell: View {
    @ObservedObject var store: NativeStore
    @ObservedObject private var previewCenter = NativeBookPreviewCenter.shared
    @ObservedObject private var seriesCenter = NativeBookSeriesCenter.shared
    @State private var selectedTab = 0
    @State private var systemLowPowerMode = ProcessInfo.processInfo.isLowPowerModeEnabled
    @Environment(\.colorScheme) private var systemColorScheme
    private var appColorScheme: ColorScheme {
        switch store.preferences.themeMode {
        case 1: return .light
        case 2: return .dark
        default: return systemColorScheme
        }
    }
    private var showingLaunch: Bool { store.preparingLibrary || store.restoringReader }
    private var showingWelcome: Bool {
        !showingLaunch
            && !store.restartRequired
            && !store.dataBusy
            && store.libraryLoaded
            && !store.canOpenReader
    }

    var body: some View {
        let activeSeries = seriesCenter.request.flatMap { request in
            store.seriesSnapshot(for: request.seriesID).map { (request, $0) }
        }
        GeometryReader { geometry in
            // A stable parent owns the launch task. Do not construct and lay out
            // an empty library under the icon, then rebuild it for the snapshot.
            // Failure must mount the same tabs so the retry button remains usable.
            ZStack {
                if store.preparingLibrary {
                    Color.clear
                } else {
                    TabView(selection: $selectedTab) {
                        NavigationView { NativeLibraryPage(store: store, isActive: selectedTab == 0) }.navigationViewStyle(.stack)
                            .tabItem { NativeTabLabel(title: L("书库"), symbol: "book") }.tag(0)
                        NavigationView { NativeMaterials(store: store) }.navigationViewStyle(.stack)
                            .tabItem { NativeTabLabel(title: L("资料"), symbol: "note.text") }.tag(1)
                        NavigationView { NativeReadingDashboard(store: store) }.navigationViewStyle(.stack)
                            .tabItem { NativeTabLabel(title: L("统计"), symbol: "chart.bar") }.tag(2)
                        NavigationView { NativeProfilePage(store: store) }.navigationViewStyle(.stack)
                            .tabItem { NativeTabLabel(title: L("我的"), symbol: "person") }.tag(3)
                    }
                }
            }
            .opacity(showingLaunch ? 0 : 1)
            .offset(x: showingWelcome && !UIAccessibility.isReduceMotionEnabled ? geometry.size.width : 0)
            .animation(
                showingWelcome || UIAccessibility.isReduceMotionEnabled
                    ? nil
                    : .timingCurve(0.22, 1, 0.36, 1, duration: 0.34),
                value: showingWelcome
            )
            .allowsHitTesting(!showingLaunch && !showingWelcome)
            .accessibilityHidden(showingLaunch || showingWelcome || (activeSeries != nil && seriesCenter.isVisible))
            .onAppear {
                store.activeTab = selectedTab
                store.updateSafeInsets(geometry.safeAreaInsets)
                store.keepLaunchBrandOverlayOnTop()
            }
            .onChange(of: geometry.safeAreaInsets) { updated in
                store.updateSafeInsets(updated)
            }
            .task { await store.prepareLaunch(viewport: geometry.size) }
            .onChange(of: selectedTab) { tab in
                store.activeTab = tab
                previewCenter.dismiss()
                seriesCenter.dismiss()
                if #available(iOS 18.0, *) {
                    DispatchQueue.main.async {
                        NativeTabBarVisibility.reconcileActiveWindow(animated: false)
                    }
                }
            }
            .onChange(of: geometry.size) { _ in
                // A preview's source frame belongs to the previous window size.
                // Dismiss only the transient overlay, never the tab/navigation state.
                previewCenter.dismiss()
                seriesCenter.dismiss()
            }
        }
        .background {
            GeometryReader { fullWindow in
                let bounds = fullWindow.frame(in: .global)
                Color.clear
                    .onAppear { store.updateViewport(bounds) }
                    .onChange(of: bounds) { updated in store.updateViewport(updated) }
            }
            .ignoresSafeArea()
        }
        .font(NativeTheme.font()).foregroundStyle(NativeTheme.ink).tint(NativeTheme.ink)
        .environment(\.symbolVariants, .none)
        .statusBarHidden(NativeBookOpenTransitionPolicy.shouldHideShellStatusBar(
            openingReader: store.openingReader,
            hasOpenTransition: store.openingBookTransition != nil,
            readerPresented: store.readerBook != nil || store.readerPresentationActive,
            closingReader: store.closingReader,
            readerChromeVisible: store.readerChromeVisible,
            hasPendingWidgetBook: store.pendingOpenSource == .widget && store.pendingOpenBookId != nil,
            keepsStatusBarDuringCoverOpen: UIDevice.current.userInterfaceIdiom == .pad && store.readerOpenAnimation == .cover
        ))
        .background(NativeAmbientBackground()).preferredColorScheme(store.preferences.colorScheme)
        .fullScreenCover(item: $store.readerPresentation, onDismiss: store.readerPresentationDismissed) { presentation in
            NativeReaderPage(store: store, session: store.session, book: presentation.book,
                             appColorScheme: appColorScheme, appearanceSessionId: presentation.id,
                             openAnimation: presentation.animation)
                .id(presentation.id)
                .modifier(NativeClearFullScreenBackground())
                .onAppear { store.readerPresentationAppeared(for: presentation.id) }
        }
        .sheet(item: $store.txtReview, onDismiss: store.txtReviewDismissed) { review in
            NativeTxtReview(store: store, review: review).id(review.id)
                .onAppear { store.txtPresentationActive = true }
        }
        .modifier(NativeFeedback(store: store, active: store.readerBook == nil))
        .disabled(store.restartRequired || store.dataBusy)
        // The library array has copy-on-write identity on unrelated shell
        // updates. Only order the recent covers when the input actually changes.
        .task(id: store.isColorfulModeActive ? store.library : nil) {
            guard store.isColorfulModeActive else {
                store.initialAmbientTask?.cancel()
                store.initialAmbientTask = nil
                store.ambient.clear()
                return
            }
            let fallback = store.ambientFallbackCovers
            guard !fallback.isEmpty else {
                if store.libraryLoaded { store.ambient.clear() }
                return
            }
            let colors = await store.ambient.sampler.fallback(fallback)
            guard !Task.isCancelled, store.isColorfulModeActive else { return }
            if store.ambient.fallbackColors != colors {
                store.ambient.fallbackColors = colors
            }
        }
        .onReceive(store.$requestedTab) { tab in
            if tab != nil { showRequestedTabIfPossible(isNewRequest: true) }
        }
        .onReceive(store.$preparingLibrary) { preparing in
            if !preparing { showRequestedTabIfPossible() }
        }
        .onReceive(store.$libraryLoaded) { loaded in
            if loaded && !store.preparingLibrary { showRequestedTabIfPossible() }
        }
        .onReceive(store.$readerPresentationActive) { active in
            if !active { showRequestedTabIfPossible() }
        }
        .onReceive(store.$closingReader) { closing in
            if !closing { showRequestedTabIfPossible() }
        }
        .onReceive(store.$openingReader) { opening in
            if !opening { showRequestedTabIfPossible() }
        }
        .onReceive(NotificationCenter.default.publisher(for: .NSProcessInfoPowerStateDidChange)
            .receive(on: DispatchQueue.main)) { _ in
            let lowPower = ProcessInfo.processInfo.isLowPowerModeEnabled
            if lowPower != systemLowPowerMode { systemLowPowerMode = lowPower }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)
            .receive(on: DispatchQueue.main)) { _ in
            let lowPower = ProcessInfo.processInfo.isLowPowerModeEnabled
            if lowPower != systemLowPowerMode { systemLowPowerMode = lowPower }
        }
        .overlay {
            if store.restartRequired {
                VStack(spacing: 16) {
                    Image(systemName: "arrow.clockwise").font(.largeTitle)
                    Text(L("请重新打开 Libzora")).font(NativeTheme.font(21, relativeTo: .title2))
                    Text(L("请完全关闭并重新打开应用后继续使用，以载入恢复的数据。"))
                        .multilineTextAlignment(.center).foregroundStyle(.secondary)
                }.padding(32).frame(maxWidth: .infinity, maxHeight: .infinity).background(NativeTheme.page)
            } else if store.dataBusy {
                VStack(spacing: 14) {
                    if let progress = store.busyProgress {
                        Text(store.busyMessage)
                            .font(NativeTheme.font(15, relativeTo: .headline))
                            .foregroundStyle(NativeTheme.ink)
                            .multilineTextAlignment(.center)
                            .accessibilityIdentifier("shell.busy.message")
                        ProgressView(value: progress, total: 1)
                            .progressViewStyle(.linear)
                            .tint(NativeTheme.ink)
                            .frame(maxWidth: 260)
                            .accessibilityIdentifier("shell.busy.progress")
                        Text(NativeOfficialCloudStorage.formatBusyProgressDetail(
                            progress: progress,
                            completedBytes: store.busyCompletedBytes,
                            totalBytes: store.busyTotalBytes,
                            locale: NativeLocalization.locale))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .monospacedDigit()
                            .foregroundStyle(NativeTheme.secondary)
                            .accessibilityIdentifier("shell.busy.detail")
                    } else {
                        ProgressView()
                        Text(store.busyMessage)
                            .font(NativeTheme.font(14, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                            .multilineTextAlignment(.center)
                            .accessibilityIdentifier("shell.busy.message")
                    }
                }
                .padding(28)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(.regularMaterial)
            } else if showingLaunch {
                NativeLaunchBrandView()
                    .transition(.identity)
            } else if showingWelcome {
                NativeWelcomeView(store: store)
                    .transition(
                        UIAccessibility.isReduceMotionEnabled
                            ? .opacity
                            : .asymmetric(insertion: .identity, removal: .move(edge: .leading))
                    )
            }
        }
        .animation(
            showingWelcome
                ? nil
                : .timingCurve(0.22, 1, 0.36, 1, duration: 0.34),
            value: showingWelcome
        )
        .overlay {
            if let (request, series) = activeSeries {
                NativeBookSeriesOverlay(series: series, sourceFrame: request.sourceFrame,
                                        store: store, center: seriesCenter,
                                        selection: request.selection,
                                        close: { seriesCenter.dismiss() },
                                        preview: request.preview)
            }
        }
        .overlay {
            if let request = previewCenter.request {
                NativeBookPreviewOverlay(request: request, center: previewCenter)
            }
        }
        .overlay {
            if (store.pendingOpenBookId != nil || (store.openingReader && store.readerOpenAnimation != .cover)),
               store.pendingOpenSource == .widget,
               let snapshot = store.readerEntrySnapshot {
                Image(uiImage: snapshot).resizable().scaledToFill()
                    .ignoresSafeArea().allowsHitTesting(false).accessibilityHidden(true)
            }
        }
        // Include presented readers, sheets and standalone overlays without
        // changing view identity or resetting their navigation/session state.
        .environmentObject(store)
        .environment(\.locale, Locale(identifier: store.uiLanguage))
        .environment(\.nativeUiFont, store.uiFont)
    }

    private func showRequestedTabIfPossible(isNewRequest: Bool = false) {
        // Readiness notifications fire while an already-accepted handoff waits
        // for a display commit; do not cancel the in-flight slide transition.
        guard isNewRequest || store.requestedTab != nil else { return }
        store.widgetNavigationTask?.cancel()
        let revision = store.widgetNavigationIntent.revision
        store.widgetNavigationTask = Task { @MainActor in
            // This new MainActor task runs after the publishing setter returns.
            guard !Task.isCancelled else { return }
            // A target tab needs the modal gone, not a completed database
            // save. Book opens still serialize behind closingReader separately.
            guard store.widgetNavigationIntent.isCurrent(revision), store.requestedTab != nil, store.libraryLoaded,
                  NativeWidgetNavigationPolicy.canPresentTab(libraryPreparing: store.preparingLibrary,
                      readerVisible: store.readerBook != nil || store.readerPresentationActive) else { return }
            // Switch the tab quietly under the active snapshot/icon overlay while the destination loads.
            if let tab = store.requestedTab {
                var transaction = Transaction()
                transaction.disablesAnimations = true
                withTransaction(transaction) {
                    selectedTab = tab
                    store.activeTab = tab
                }
            }
            // Cold targets keep the icon page until their first content load
            // settles. Warm targets with retained content are already ready.
            let readinessDeadline = CACurrentMediaTime() + 10
            while store.launchBrandActive, let tab = store.requestedTab, !store.isWidgetTabReady(tab),
                  !Task.isCancelled, store.widgetNavigationIntent.isCurrent(revision),
                  CACurrentMediaTime() < readinessDeadline {
                await NativeDisplayFrame.waitForCommit()
            }
            guard !Task.isCancelled else { return }
            guard store.widgetNavigationIntent.isCurrent(revision), store.requestedTab != nil, store.libraryLoaded,
                  NativeWidgetNavigationPolicy.canPresentTab(libraryPreparing: store.preparingLibrary,
                      readerVisible: store.readerBook != nil || store.readerPresentationActive) else {
                if store.pendingOpenBookId == nil && store.requestedTab == nil {
                    store.dismissLaunchBrandCover()
                    store.widgetTabTransition?.finish()
                    store.widgetTabTransition = nil
                }
                return
            }
            store.requestedTab = nil
            let handoff: NativePageSlideTransition?
            let coldLaunch = store.launchBrandActive
            if coldLaunch {
                handoff = store.createLaunchBrandFadeTransition()
                store.dismissLaunchBrandCover()
            } else {
                handoff = store.takeWidgetTabTransition()
            }
            store.activeWidgetTabTransition = handoff
            defer {
                handoff?.finish()
                if store.activeWidgetTabTransition === handoff { store.activeWidgetTabTransition = nil }
            }
            await NativeDisplayFrame.waitForCommit()
            guard !Task.isCancelled, store.widgetNavigationIntent.isCurrent(revision) else { return }
            if coldLaunch {
                await handoff?.revealLiveDestination(duration: NativeWidgetNavigationPolicy.launchTransitionDuration)
            } else {
                await handoff?.show(store.navigationWindow?.rootViewController?.view, animation: .slide,
                                    duration: NativeReaderPresentationPolicy.widgetTransitionDuration)
            }
            if !Task.isCancelled { store.widgetNavigationIntent.markPresented(revision) }
        }
    }
}

struct NativeLaunchBrandView: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.nativeUiFont) private var uiFont

    private static let appIconImage: UIImage? = {
        if let icons = Bundle.main.infoDictionary?["CFBundleIcons"] as? [String: Any],
           let primary = icons["CFBundlePrimaryIcon"] as? [String: Any],
           let files = primary["CFBundleIconFiles"] as? [String] {
            for name in files.reversed() {
                if let image = UIImage(named: name) { return image }
            }
        }
        return UIImage(named: "Libzora60x60")
    }()

    var body: some View {
        let _ = uiLocale
        let _ = uiFont

        VStack(spacing: 16) {
            Spacer()
            if let icon = Self.appIconImage {
                Image(uiImage: icon)
                    .resizable()
                    .scaledToFit()
                    .frame(width: 82, height: 82)
                    .clipShape(RoundedRectangle(cornerRadius: 20, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 20, style: .continuous)
                            .stroke(NativeTheme.ink.opacity(0.08), lineWidth: 0.5)
                    )
                    .shadow(color: .black.opacity(0.08), radius: 14, y: 6)
            }
            Text("Libzora")
                .font(NativeTheme.font(24, relativeTo: .title2))
                .tracking(2.5)
                .foregroundStyle(NativeTheme.ink)
                .accessibilityIdentifier("launch.brand")
            Spacer()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(NativeTheme.page.ignoresSafeArea())
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("launch.screen")
    }
}

@MainActor
private enum NativeTabIconCache {
    private static var images: [String: UIImage] = [:]
    private static let symbolConfiguration = UIImage.SymbolConfiguration(
        pointSize: 19,
        weight: .medium,
        scale: .medium
    )

    static func outlineImage(symbol: String, scale: CGFloat) -> UIImage {
        let resolvedScale = max(scale, activeScreenScale)
        let key = "\(symbol)@\(Int(resolvedScale.rounded()))x"
        if let cached = images[key] { return cached }
        guard let source = UIImage(systemName: symbol, withConfiguration: symbolConfiguration) else {
            return UIImage()
        }
        // Rasterize the outline glyph into a non-symbol template image
        // (isSymbolImage == false). Passing a raw UIImage(systemName:) still
        // carries SF Symbol metadata, which allows iOS 26's Liquid Glass
        // UITabBar to transiently render filled variants (e.g. book.fill,
        // chart.bar.fill, person.fill) on launch before settling to outline.
        let size = source.size
        guard size.width > 0, size.height > 0 else { return UIImage() }
        let format = UIGraphicsImageRendererFormat()
        format.scale = resolvedScale
        format.opaque = false
        format.preferredRange = .standard
        let rendered = UIGraphicsImageRenderer(size: size, format: format).image { _ in
            source.withTintColor(.black, renderingMode: .alwaysOriginal)
                .draw(in: CGRect(origin: .zero, size: size))
        }
        let template = rendered
            .withRenderingMode(.alwaysTemplate)
            .withAlignmentRectInsets(source.alignmentRectInsets)
        images[key] = template
        return template
    }

    private static var activeScreenScale: CGFloat {
        let sceneScale = UIApplication.shared.connectedScenes
            .compactMap { $0 as? UIWindowScene }
            .first { $0.activationState == .foregroundActive }?
            .screen.scale
        return max(sceneScale ?? UIScreen.main.scale, 1)
    }
}

struct NativeTabLabel: View {
    @Environment(\.displayScale) private var displayScale
    let title: String
    let symbol: String
    var body: some View {
        Label {
            Text(title)
        } icon: {
            Image(uiImage: NativeTabIconCache.outlineImage(symbol: symbol, scale: displayScale))
                .renderingMode(.template)
        }
        .environment(\.symbolVariants, .none)
    }
}

struct NativeToastMessage {
    let text: String
    let success: Bool
}

/// The desktop SettingsSavedCapsule, constrained to the current iOS viewport.
/// Only the capsule moves; the surrounding reader and tab controls stay fixed.
struct NativeToast: View {
    @Environment(\.nativeUiFont) private var uiFont
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let message: NativeToastMessage?
    let bottomInset: CGFloat

    private var transition: AnyTransition {
        let fade = AnyTransition.opacity.animation(.linear(duration: 0.18))
        if reduceMotion { return fade }
        return fade.combined(with: .offset(y: 12).animation(.timingCurve(0.33, 1, 0.68, 1, duration: 0.24)))
    }

    var body: some View {
        let _ = uiFont
        VStack(spacing: 0) {
            if let message {
                HStack(spacing: 8) {
                    if message.success {
                        Path { path in
                            path.move(to: CGPoint(x: 1, y: 5.5))
                            path.addLine(to: CGPoint(x: 4.5, y: 9))
                            path.addLine(to: CGPoint(x: 11, y: 1.5))
                        }
                        .stroke(lineWidth: 2)
                        .frame(width: 12, height: 11)
                        .accessibilityHidden(true)
                    }
                    Text(verbatim: message.text)
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .multilineTextAlignment(.center)
                        .lineLimit(5)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("feedback.toast.message")
                }
                .foregroundStyle(Color(uiColor: .systemBackground))
                .padding(.horizontal, 20)
                .padding(.vertical, 9)
                .background {
                    // A pill on one line; cap the radius so wrapped text and
                    // larger accessibility fonts stay inside the rounded ends.
                    RoundedRectangle(cornerRadius: 20, style: .circular)
                        .fill(Color(uiColor: .label))
                        .shadow(color: .black.opacity(0.15), radius: 9, y: 6)
                }
                .accessibilityElement(children: .contain)
                .accessibilityIdentifier(message.success ? "feedback.toast.success" : "feedback.toast.info")
                .frame(maxWidth: message.success ? 520 : 500)
                .padding(.horizontal, 16)
                .padding(.bottom, bottomInset)
                .transition(transition)
            }
        }
        .animation(.easeOut(duration: reduceMotion ? 0.18 : 0.24), value: message != nil)
        .allowsHitTesting(false)
    }
}

struct NativeFeedback: ViewModifier {
    @ObservedObject var store: NativeStore
    let active: Bool
    func body(content: Content) -> some View {
        content.overlay(alignment: .bottom) {
            let message = active ? store.toast : nil
            let tabHeight = message == nil ? 0 : NativeTheme.bottomTabBarInset - store.windowSafeAreaInsets.bottom
            // Keep the detail page’s fixed Read action clear even when it hides the tab bar.
            NativeToast(message: message, bottomInset: max(80, tabHeight + 12))
        }
    }
}

@MainActor
enum NativeCoverCache {
    private struct Request: Hashable {
        let path: String
        let version: String
        let pixels: Int
        var key: NSString { "\(path):\(version):\(pixels)" as NSString }
    }
    private static let images: NSCache<NSString, UIImage> = {
        let cache = NSCache<NSString, UIImage>()
        cache.totalCostLimit = 24 * 1024 * 1024
        return cache
    }()
    private static var pending: [Request: Task<UIImage?, Never>] = [:]
    private static var cachedPixelSizes: [String: Set<Int>] = [:]

    static func cachedImage(path: String, version: String, pixels: Int) -> UIImage? {
        images.object(forKey: Request(path: path, version: version, pixels: pixels).key)
    }

    /// Returns the highest-resolution already-decoded cover in cache for this
    /// asset so open/close transitions never flash a placeholder on frame 0.
    static func bestCachedImage(path: String, version: String) -> UIImage? {
        let assetKey = "\(path):\(version)"
        guard let sizes = cachedPixelSizes[assetKey] else { return nil }
        for pixels in sizes.sorted(by: >) {
            if let image = images.object(forKey: Request(path: path, version: version, pixels: pixels).key) {
                return image
            }
        }
        return nil
    }

    static func image(path: String, version: String, pixels: Int) async -> UIImage? {
        let request = Request(path: path, version: version, pixels: pixels)
        if let image = images.object(forKey: request.key) { return image }
        guard !Task.isCancelled else { return nil }
        let task: Task<UIImage?, Never>
        if let existing = pending[request] { task = existing }
        else {
            task = Task.detached(priority: .userInitiated) { () -> UIImage? in
                guard let source = CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL, nil),
                      let thumbnail = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                        kCGImageSourceCreateThumbnailFromImageAlways: true,
                        kCGImageSourceCreateThumbnailWithTransform: true,
                        kCGImageSourceThumbnailMaxPixelSize: pixels,
                        kCGImageSourceShouldCacheImmediately: true
                      ] as CFDictionary) else { return nil }
                return UIImage(cgImage: thumbnail)
            }
            pending[request] = task
        }
        let image = await task.value
        pending.removeValue(forKey: request)
        if let image {
            images.setObject(image, forKey: request.key, cost: Int(image.size.width * image.size.height) * 4)
            cachedPixelSizes["\(path):\(version)", default: []].insert(pixels)
        }
        return image
    }

    /// Warm the same cache and sizes that BookCover renders. Only the initial
    /// viewport is needed: grid/list order, collection stacks and continue card
    /// follow the actual shelf preferences, instead of preloading every cover.
    static func prepareLibrary(books: [LibraryBook], folders: [LibraryFolder], preferences: MobilePreferences,
                               continueBookId: String?, viewport: CGSize) async {
        var requests: [Request] = []
        func append(_ book: LibraryBook, width: CGFloat) {
            guard let path = book.coverPath else { return }
            let request = Request(path: path, version: book.updatedAt, pixels: Int(width * 3))
            if !requests.contains(request) { requests.append(request) }
        }
        let width = max(1, NativeAdaptiveLayout.pageWidth(viewportWidth: viewport.width))
        let height = max(1, viewport.height - 49) // Conservative initial toolbar estimate.
        if preferences.collectionsView {
            let grid = NativeAdaptiveLayout.collectionGrid(pageWidth: width)
            let cardWidth = grid.itemWidth
            let rows = max(1, Int(ceil(max(1, height - 124) / (cardWidth * 1.48 + grid.spacing))))
            for folder in folders.prefix(rows * grid.columns) {
                let covers = books.filter { $0.collectionIds.contains(folder.id) }
                    .sorted { $0.updatedAt > $1.updatedAt }.prefix(3)
                for book in covers { append(book, width: cardWidth * 0.46) }
            }
        } else {
            let ordered = NativeBookOrder.sorted(books, sort: preferences.sort)
            let continueBook = ordered.first { $0.id == continueBookId }
            if let continueBook { append(continueBook, width: 48) }
            let availableHeight = max(1, height - 180 - (continueBook == nil ? 0 : 88))
            if preferences.listView {
                let count = max(1, Int(ceil(availableHeight / 86)))
                for book in ordered.prefix(count) { append(book, width: 46) }
            } else {
                let coverWidth = NativeBookShelf.coverWidth(pageWidth: width)
                let rowHeight = coverWidth * 1.45 + (preferences.galleryMode ? 18 : 82)
                let rows = max(1, Int(ceil(availableHeight / rowHeight)))
                let count = rows * NativeBookShelf.columnCount(pageWidth: width)
                for book in ordered.prefix(count) { append(book, width: coverWidth) }
            }
        }
        // Four prefetch workers at most. The hidden shelf can request the same
        // cover; in-flight requests are shared rather than decoding it twice.
        await withTaskGroup(of: Void.self) { group in
            var remaining = requests.makeIterator()
            for _ in 0..<4 {
                guard let request = remaining.next() else { break }
                group.addTask { _ = await image(path: request.path, version: request.version, pixels: request.pixels) }
            }
            while await group.next() != nil {
                if Task.isCancelled { group.cancelAll(); break }
                if let request = remaining.next() {
                    group.addTask { _ = await image(path: request.path, version: request.version, pixels: request.pixels) }
                }
            }
        }
    }
}

struct BookCover: View {
    let title: String
    let coverPath: String?
    let updatedAt: String
    var width: CGFloat = 62
    var height: CGFloat? = nil
    @Environment(\.colorScheme) private var scheme
    @State private var image: UIImage?

    init(book: LibraryBook, width: CGFloat = 62, height: CGFloat? = nil) {
        self.title = book.title
        self.coverPath = book.coverPath
        self.updatedAt = book.updatedAt
        self.width = width
        self.height = height
    }

    init(title: String, coverPath: String?, updatedAt: String = "", width: CGFloat = 62, height: CGFloat? = nil) {
        self.title = title
        self.coverPath = coverPath
        self.updatedAt = updatedAt
        self.width = width
        self.height = height
    }

    private var displayImage: UIImage? {
        if let image { return image }
        guard let path = coverPath else { return nil }
        return NativeCoverCache.cachedImage(path: path, version: updatedAt, pixels: Int(width * 3))
            ?? NativeCoverCache.bestCachedImage(path: path, version: updatedAt)
    }
    var body: some View {
        Group {
            if let image = displayImage { Image(uiImage: image).resizable().scaledToFill() }
            else { ZStack { NativeTheme.sunk; Text(String(title.prefix(1))).font(NativeTheme.font(width * 0.27)).foregroundStyle(NativeTheme.muted) } }
        }
        .frame(width: width, height: height ?? width * 1.45)
        .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
        .shadow(color: .black.opacity(scheme == .dark ? 0 : 0.12), radius: 5, y: 2)
        .accessibilityHidden(true)
        .task(id: "\(coverPath ?? ""):\(updatedAt):\(width)") {
            guard let path = coverPath else { image = nil; return }
            let result = await NativeCoverCache.image(path: path, version: updatedAt, pixels: Int(width * 3))
            if !Task.isCancelled { image = result }
        }
    }
}

struct ReaderSurface: UIViewControllerRepresentable {
    let controller: UIViewController
    func makeUIViewController(context: Context) -> UIViewController { controller }
    func updateUIViewController(_ uiViewController: UIViewController, context: Context) {}
}

private struct NativeClearFullScreenBackground: ViewModifier {
    func body(content: Content) -> some View {
        if #available(iOS 16.4, *) {
            content.presentationBackground(.clear)
        } else {
            content
        }
    }
}
