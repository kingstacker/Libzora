import Combine
import Foundation
import SwiftUI
import UIKit

public typealias ManagedRequest = @convention(c) (Int64, UnsafePointer<CChar>?) -> Void

struct NativeFailure: LocalizedError {
    let message: String
    let code: String?
    let retryAfterSeconds: Int?
    init(message: String, code: String? = nil, retryAfterSeconds: Int? = nil) {
        self.message = message; self.code = code; self.retryAfterSeconds = retryAfterSeconds
    }
    var errorDescription: String? { message }
}

private struct Reply<Value: Decodable>: Decodable {
    let ok: Bool
    let result: Value?
    let error: String?
    let errorCode: String?
    let retryAfterSeconds: Int?
}

struct Done: Decodable {}

struct MobilePreferences: Codable, Equatable {
    var uiLanguage = "auto"
    /// 0 = Bundled KingHwaOldSong (default), 1 = System Default
    var uiFont = 0
    var themeMode = 0
    var listView = false
    var galleryMode = false
    var colorfulMode = false
    var showBookSyncStatus = false
    var showBookRating = false
    var stackBookSeries = true
    var previewTxtImport: Bool? = false
    var precacheOnImport: Bool? = true
    /// 0 = Smart, 1 = Compact, 2 = Performance. Older snapshots omit this field.
    var readerCacheMode: Int? = 0
    var manualBookReadingStatuses: [String: Int]?
    var collectionsView = false
    var pdfZoom = 1.0
    var pdfDisplayMode = 0
    var pdfFitMode = 0
    var pdfAutoCrop = false
    var mangaMode = false
    var mangaDirection = 0
    var mangaAutoCrop = false
    var mangaBlackBackground = false
    var mangaCoverAlone = false
    var mangaSmartSpread = true
    var mangaSpreadOffset = false
    var mangaTwoPageInLandscape = false
    var mangaFitMode = 0
    var mangaImageGap = 0
    var mangaContrast = 100
    var mangaSharpness = 0
    var mangaAutoScrollSpeed = 40
    var mangaZoom = 1.0
    var sort = 0
    var readerTheme = 0
    var readerThemeFollowsAppearance = true
    var readerFontScale = 1.35
    var readerFontFamily = "京华老宋体"
    var readerLatinFontFamily = "auto"
    var readerTypographyMode = 0
    var readerSpacingPreset = 1
    var readerLineHeightManual = false
    var readerParagraphSpacingManual = false
    var readerBodyPaddingManual = false
    var readerLineHeight = 1.75
    var readerParagraphSpacing = 0.5
    var readerBodyPadding = 24.0
    var readerPageTabMode = 0
    var readerParagraphIndent = false
    var readerAutomaticIndent: Bool? = true
    var readerAutomaticDirection: Bool? = true
    var readerHyphenation = true
    var readerAlignLeft = false
    var readerCjkLatinSpacing = true
    var readerAvoidWidowsAndOrphans = false
    var readerVerticalWriting = false
    var readerFlowMode = 1
    var readerAutoScrollSpeed: Int? = 40
    var readerTwoPageInLandscape = true
    var readerPageAnimation = 3
    var readerProgressDisplay = 0
    /// 0 = Off, 1 = Follow OS Low Power Mode, 2 = Always On
    var readerPowerSavingMode = 1
    var readerHighlightStyle = "solid"
    var readerHighlightColor = "#000000"
    var preferencesSchemaVersion: Int? = 1
    var onboardingAccepted = false

    func isPowerSaving(systemLowPower: Bool) -> Bool {
        switch readerPowerSavingMode {
        case 2: return true
        case 1: return systemLowPower
        default: return false
        }
    }

    var colorScheme: ColorScheme? {
        themeMode == 1 ? .light : themeMode == 2 ? .dark : nil
    }
    /// The page colours from `ReaderPalette`. SwiftUI fills the margins around
    /// the rendered page, so any difference shows as a band above and below it.
    func paper(for theme: Int, pureBlackOled: Bool = false) -> Color {
        switch theme {
        case 1: return Color(red: 244 / 255, green: 242 / 255, blue: 236 / 255)
        case 2: return Color(red: 238 / 255, green: 243 / 255, blue: 236 / 255)
        case 5: return pureBlackOled ? .black : Color(red: 14 / 255, green: 14 / 255, blue: 14 / 255)
        default: return .white
        }
    }
}

struct LibraryFolder: Decodable, Identifiable, Equatable {
    let id: String
    let name: String
    let count: Int
    let automatic: Bool
}

struct LibrarySnapshot: Decodable {
    let books: [LibraryBook]
    let collections: [LibraryFolder]
    let preferences: MobilePreferences
    let continueBookId: String?
    let canRemoveICloudDownload: Bool?
}

struct NativePromptChoice: Decodable {
    let id: String
    let title: String
    let cancel: Bool?
}

struct NativePrompt: Decodable, Identifiable {
    let id: Int64
    let title: String
    let message: String
    let confirm: String
    let choices: [NativePromptChoice]?
}

struct ReaderSnapshot: Decodable, Equatable {
    var ready = false
    var chromeVisible = false
    var isPdf = false
    var pdfPage: Int?
    var pdfPageCount: Int?
    var pdfBack: Bool?
    var pdfForward: Bool?
    var verticalWriting: Bool?
    var placingPageNote: Bool?
    var title = ""
    var chapter = ""
    var position = ""
    var progress = 0.0
    var bookmark = false
    var error: String?
    var speechState = 0
    var speechStatus = ""
    var speechSegmentIndex = 0
    var speechSegmentCount = 0
    var speechSpeed = 1.0
    var speechSleepMinutesRemaining = 0
    var speechSleepAfterChapter = false
    var selectedText: String?
    var selectionBounds: NativeSelectionBounds?
    var footnoteReturnVisible = false
    var navigationRevision: Int64?
    var isManga = false
    var isMangaVerticalScroll = false
    var isMangaAutoScrolling = false
    var isAutoScrolling: Bool?
    var presentationFrameReady = false
    var presentationFrameRevision: Int64 = 0
    var isDownloading: Bool?
    var loadingMessage: String?
    var downloadProgress: Double?
    var downloadCompletedBytes: Int64?
    var downloadTotalBytes: Int64?
}

struct ReaderFootnoteAnchor: Decodable, Equatable {
    let x: Double
    let y: Double
    let width: Double
    let height: Double
    let viewportWidth: Double
    let viewportHeight: Double
}

/// One in-page note card. The anchor is in the rendered reader surface's
/// coordinates, which is the same space the selection toolbar already uses.
struct ReaderFootnote: Decodable, Equatable, Identifiable {
    let id: Int64
    let visible: Bool
    let title: String
    let text: String?
    let loading: Bool
    let canJump: Bool
    let anchor: ReaderFootnoteAnchor
    let error: String?
    let mediaKind: String?
    let mediaPath: String?

    var isMedia: Bool { mediaKind == "image" || mediaKind == "table" }
}

@MainActor
final class NativeStore: ObservableObject {
    let handler: ManagedRequest
    let readerController: UIViewController
    /// Shown during cold launch (into library, restored reader, or widget target)
    /// so the Libzora icon page stays visible until its in-place fade out.
    @Published var launchBrandActive = true
    @Published var openingBookTransition: NativeBookOpenTransition?
    @Published var openingBookReadyId: UUID?
    @Published var readerEntrySnapshot: UIImage?
    var readerOpenAnimation: NativeBookOpenAnimation = .none
    var readerOpenSource: NativeBookOpenSource = .other
    var readerInitialTopSafeInset: CGFloat = 0
    @Published var closingBookTransition: NativeBookOpenTransition?
    var closingWindowTransition: NativeBookCloseTransition?
    var closingTransitionWaiters: [UUID: CheckedContinuation<Void, Never>] = [:]
    var activeTab = 0
    private(set) var viewportRect: CGRect = UIScreen.main.bounds
    private(set) var windowSafeAreaInsets = EdgeInsets()
    var lastBookOpenOrigin: (bookId: String, sourceKey: String)?
    @Published var readerPresentationActive = false
    var widgetNavigationIntent = NativeWidgetNavigationIntent()
    var readyWidgetTabs: Set<Int> = []
    var widgetNavigationTask: Task<Void, Never>?
    var activeWidgetTabTransition: NativePageSlideTransition?
    var readerEntryTransition: NativePageSlideTransition?
    var widgetTabTransition: NativePageSlideTransition?
    var widgetTabTask: Task<Void, Never>?
    var awaitingWidgetBookForeground = false
    weak var rootViewController: UIViewController?
    var launchBrandOverlay: UIView?
    var widgetEntrySnapshotCover: UIView?
    var pendingWidgetReaderSnapshot: UIImage?
    @Published var closingReader = false
    @Published var readerChromeVisible = false
    @Published var readerCloseRevision = 0
    @Published var readingMaterialsRevision = 0
    @Published var syncDataRevision = 0
    var openingReaderBookId: String?
    var openingReaderGeneration: Int?
    var queuedReaderOpen = NativeReaderOpenQueue<NativeReaderOpenRequest>()
    var pendingOpenSource: NativeBookOpenSource = .other
    @Published var library: [LibraryBook] = [] {
        didSet { librarySeriesCache = nil }
    }
    var librarySeriesCache: [NativeBookSeries.ID: NativeBookSeries]?
    static let bookOpenOrderKey = "libzora.reader.bookOpenOrder"
    @Published var bookOpenOrder = UserDefaults.standard.dictionary(forKey: bookOpenOrderKey) as? [String: Int] ?? [:]
    @Published var folders: [LibraryFolder] = []
    @Published private(set) var preparingLibrary = true
    @Published private(set) var onboardingConfirmed = false
    // This only governs automatic refreshes for upgraded offline installations.
    // It is not reachability or an iOS permission; explicit actions use the system.
    @Published private(set) var automaticServicesEnabled = false
    var canRefreshAutomatically: Bool { automaticServicesEnabled && onboardingConfirmed }
    private var bypassWelcome: Bool {
#if DEBUG
        return ProcessInfo.processInfo.arguments.contains("--libzora-skip-onboarding")
#else
        return false
#endif
    }
    var canOpenReader: Bool {
        NativeOnboardingPolicy.canOpenReader(confirmedAcceptance: onboardingConfirmed, debugBypass: bypassWelcome)
    }
    @Published private(set) var canRemoveICloudDownload = false
    @Published private(set) var libraryLoaded = false
    @Published private(set) var libraryLoadError: String?
    /// Isolated from `NativeStore.objectWillChange` so scroll-driven palette
    /// updates only re-render ambient background layers, never the shelf grid.
    let ambient = NativeAmbientState()
    var initialAmbientTask: Task<Void, Never>?
    @Published var preferences = MobilePreferences() {
        didSet {
            applyUiLanguage(NativeLocalization.resolvedLanguage(preferences.uiLanguage))
            applyUiFont(preferences.uiFont)
            refreshLaunchBrandAppearance()
        }
    }
    @Published private(set) var uiLanguage = NativeLocalization.language
    @Published private(set) var uiFont = NativeTheme.useSystemFont ? 1 : 0
    @Published var continueBookId: String?
    @Published var readerPresentation: NativeReaderPresentation?
    var readerBook: LibraryBook? {
        get { readerPresentation?.book }
        set {
            readerPresentation = newValue.map {
                NativeReaderPresentation(id: session.appearanceSessionId, book: $0, animation: readerOpenAnimation)
            }
        }
    }
    @Published var openingReader = false
    /// Hides the shelf until the launch restore either presents its book or
    /// proves there is nothing to restore, so the library never flashes first.
    @Published var restoringReader = false
    let syncPurchase = NativeSyncPurchase()
    let cloudPurchase = NativeCloudPurchase()
    let membershipReads = NativeAccountMembershipReads()
    @Published private(set) var serverMaintenance = false
    @Published var syncPurchaseEnabled = false {
        didSet { syncPurchase.bind(self) }
    }
    @Published var internationalAccountAvailable = true
    @Published var accountAvatar: NativeAccountAvatarSnapshot?
    @Published var account: AccountStatus? {
        didSet {
            accountRevision += 1
            if oldValue?.scope != account?.scope || account?.requiresDataRestart == true {
                syncRun = nil
                bookTransferProgress.removeAll()
                syncHistory.removeAll()
                syncSettingsCache = nil
                syncRefreshTask?.cancel()
            }
            if let accountAvatar, accountAvatar.scope != accountAvatarScope { self.accountAvatar = nil }
            syncPurchase.bind(self)
            cloudPurchase.bind(self)
            accountDidChange(from: oldValue)
        }
    }

    func isAccountAvailable(for region: Int) -> Bool {
        NativeAccountRegionPolicy.isAccountAvailable(
            region: region,
            internationalAvailable: internationalAccountAvailable
        )
    }

    func isRegistrationAvailable(for region: Int) -> Bool {
        NativeAccountRegionPolicy.isRegistrationAvailable(
            region: region,
            internationalAvailable: internationalAccountAvailable
        )
    }
    var accountRevision = 0
    @Published var accountDevicesRevision = 0
    func updateMembershipPresentation(_ scope: NativeAccountScope, discardCurrent: Bool = true) {
        guard account?.scope == scope, account?.requiresDataRestart == false else { return }
        membershipReads.refresh(scope, discardCurrent: discardCurrent)
    }
    @Published var syncAccessRevision = 0
    @Published var memberPerksUnlocked = false
    var accountRefreshTask: Task<Void, Never>?
    var syncRefreshTask: Task<Void, Never>?
    var pendingAppleWrite: (scope: NativeAccountScope, id: String)?
    var pendingAppleRevocation = false
    var appleCredentialCheckTask: Task<Void, Never>?
    let session = NativeReaderSession()
    @Published var prompt: NativePrompt?
    @Published var toast: NativeToastMessage?
    @Published var failure: String? {
        didSet { if let failure { NativeAlerts.error(failure) { [weak self] in self?.failure = nil } } }
    }
    @Published var restartRequired = false
    @Published private(set) var dataProgress: NativeDataProgress?
    var dataBusy: Bool { dataProgress != nil }
    @Published var txtReview: TxtReview?
    var txtPresentationActive = false
    private var nextTxtReview: TxtReview?

    func txtReviewDismissed() {
        txtPresentationActive = false
        if let next = nextTxtReview {
            nextTxtReview = nil
            txtReview = next
            return
        }
        openPendingReaderIfNeeded()
        openQueuedReaderIfNeeded()
        restorePendingReaderIfNeeded()
    }
    @Published var syncRun: NativeSyncRun?
    @Published var syncHistory: [NativeSyncHistoryEntry] = []
    @Published var bookTransferProgress: [String: NativeBookTransferProgress] = [:]
    let cloudResetProgress = PassthroughSubject<(channel: UUID, stage: NativeCloudResetProgress.Stage), Never>()
    let fontDownloadProgress = PassthroughSubject<(channel: String, progress: Double), Never>()
    var syncSettingsCache: NativeSyncSettingsCache?
    @Published var requestedTab: Int?
    static let lastReaderKey = "libzora.reader.lastBookId"
    var pendingReaderRestore: String?
    @Published var pendingOpenBookId: String?
    /// Bumped whenever a widget link supersedes the reader that is opening.
    var readerOpenGeneration = 0
#if DEBUG
    private var reflectionLoadFailureInjected = false
#endif
    private var nextId: Int64 = 0
    private var pending: [Int64: (Data) -> Void] = [:]
    private var toastTask: Task<Void, Never>?
    private var preferenceEdits = NativePreferenceEdits(MobilePreferences())
    private var preferenceRevision: Int { preferenceEdits.revision }
    private var preferenceWrites = 0
    private var preferenceSaveTask: Task<Void, Never>?
    private static let localizedCommands: Set<String> = [
        "settings.profile", "dashboard.get", "materials.get", "reader.toc", "reader.fonts"
    ]
    var libraryRefreshRevision = 0
    var appliedLibraryRevision = 0
    var pendingBookRequiredRevision = 0
    var pendingBookRefreshTask: Task<Void, Never>?
    private var launchStarted = false
    private var libraryChangedDuringLaunch = false
    private var appleRevokedCancellable: AnyCancellable?
    private var membershipResumeCancellable: AnyCancellable?
    var membershipForeground = NativeMembershipForeground(
        uiKitIsBackground: UIApplication.shared.applicationState == .background)

    init(handler: @escaping ManagedRequest, readerController: UIViewController) {
        self.handler = handler
        self.readerController = readerController
        projectCompanionNames()
        let savedReader = ProcessInfo.processInfo.arguments.contains("--libzora-disable-restore")
            ? nil : UserDefaults.standard.string(forKey: Self.lastReaderKey)
        launchBrandActive = true
        pendingReaderRestore = savedReader
        restoringReader = savedReader != nil
        appleRevokedCancellable = observeAppleCredentials()
        membershipResumeCancellable = observeMembershipResumption()
        refreshAccountForCredentialCheck()
        Task { [weak self] in
            guard let self else { return }
            let _: Bool? = try? await self.request("membership.perks")
        }
#if DEBUG
        // XCTest.open(URL) can omit launch arguments. This isolated fixture
        // hook enters the same widget pipeline before the first library load.
        let arguments = ProcessInfo.processInfo.arguments
        if Bundle.main.bundleIdentifier == "com.kingstacker.libzora.readerfootnotepreview",
           let index = arguments.firstIndex(of: "--libzora-test-cold-widget-book"), index + 1 < arguments.count,
           let bookId = UUID(uuidString: arguments[index + 1])?.uuidString.lowercased() {
            openRequestedBook(bookId, source: .widget)
        }
#endif
    }

    func request<Value: Decodable>(_ command: String, _ args: [String: Any] = [:],
                                   timeoutNanoseconds: UInt64? = nil) async throws -> Value {
        // SwiftUI starts locale-dependent tasks as soon as the optimistic
        // selection changes. Wait until managed preferences have caught up.
        // The save command itself and its library refresh must never wait here.
        // A queued comic edit belongs to the current file. Finish it before the
        // managed reader is detached or replaced, including widget-driven opens.
        let switchingComic = (command == "reader.close" || command == "reader.open")
            && preferenceEdits.changes.keys.contains(where: { $0.hasPrefix("manga") })
        if Self.localizedCommands.contains(command) || switchingComic {
            while let saving = preferenceSaveTask {
                await saving.value
                try Task.checkCancellation()
            }
        }
#if DEBUG
        let testArguments = ProcessInfo.processInfo.arguments
        if let fixture = try NativeSpeechCachePreview.reply(command, args) {
            guard let value = fixture as? Value else {
                throw NativeFailure(message: "Unexpected offline cache preview reply type")
            }
            return value
        }
        if command == "reflection.get", args["editor"] as? Bool == true,
           testArguments.contains("--libzora-test-editor-load-failure"), !reflectionLoadFailureInjected {
            reflectionLoadFailureInjected = true
            throw NativeFailure(message: L("操作失败"))
        }
        if command == "materials.delete", testArguments.contains("--libzora-test-material-delete-failure") {
            throw NativeFailure(message: L("操作失败"))
        }
        if command == "reflection.save", testArguments.contains("--libzora-test-slow-reflection-save") {
            try await Task.sleep(nanoseconds: 6_000_000_000)
        }
#endif
        nextId += 1
        let id = nextId
        let data = try JSONSerialization.data(withJSONObject: ["command": command, "args": args])
        let json = String(decoding: data, as: UTF8.self)
        var timeoutTask: Task<Void, Never>?
        defer { timeoutTask?.cancel() }
        return try await withTaskCancellationHandler(operation: {
            try await withCheckedThrowingContinuation { continuation in
                pending[id] = { data in
                    do {
                        let reply = try JSONDecoder().decode(Reply<Value>.self, from: data)
                        if reply.ok, let value = reply.result { continuation.resume(returning: value) }
                        else { continuation.resume(throwing: NativeFailure(message: reply.error ?? L("操作失败"), code: reply.errorCode, retryAfterSeconds: reply.retryAfterSeconds)) }
                    } catch { continuation.resume(throwing: error) }
                }
                if Task.isCancelled { cancel(id); return }
                if let timeoutNanoseconds {
                    timeoutTask = Task { [weak self] in
                        do { try await Task.sleep(nanoseconds: timeoutNanoseconds) }
                        catch { return }
                        self?.cancel(id, timedOut: true)
                    }
                }
                json.withCString { handler(id, $0) }
            }
        }, onCancel: {
            Task { @MainActor in self.cancel(id) }
        })
    }

    private func cancel(_ id: Int64, timedOut: Bool = false) {
        guard let completion = pending.removeValue(forKey: id) else { return }
        let message = timedOut ? L("书库加载超时，请重试。") : L("操作已取消")
        let data = Data("{\"ok\":false,\"error\":\"\(message)\"}".utf8)
        completion(data)
        "{\"command\":\"cancel\"}".withCString { handler(id, $0) }
    }

    func resolve(_ id: Int64, json: String) {
        pending.removeValue(forKey: id)?(Data(json.utf8))
    }

    func receive(_ json: String) {
        guard let event = try? JSONDecoder().decode(NativeEvent.self, from: Data(json.utf8)) else { return }
        if event.type.hasPrefix("reader"), event.sessionId != session.appearanceSessionId { return }
        switch event.type {
        case "reader":
            if let reader = event.reader, reader != session.state {
                session.state = reader
                if readerChromeVisible != reader.chromeVisible {
                    readerChromeVisible = reader.chromeVisible
                }
            }
        case "preferences": if let value = event.preferences { receivePreferences(value) }
        case "language":
            // An older save may still be returning while the user makes a
            // newer choice. Its locale must not undo the optimistic selection.
            if preferenceWrites == 0, let language = event.language { applyUiLanguage(language) }
        case "automaticServices":
            automaticServicesEnabled = event.enabled == true
            syncPurchase.bind(self)
            cloudPurchase.bind(self)
            if canRefreshAutomatically { validateAppleCredential() }
        case "maintenance":
            serverMaintenance = event.enabled == true
            showToast(event.message ?? "", success: !serverMaintenance)
            if !serverMaintenance && canRefreshAutomatically {
                syncPurchase.resumeDelivery()
                cloudPurchase.resumeDelivery()
            }
        case "syncPurchase": syncPurchaseEnabled = event.enabled ?? false
        case "accountAvailability":
            if let international = event.international { internationalAccountAvailable = international }
        case "cloudResetProgress":
            if let channel = event.channel.flatMap(UUID.init(uuidString:)),
               let stage = event.status.flatMap(NativeCloudResetProgress.Stage.init(rawValue:)) {
                cloudResetProgress.send((channel, stage))
            }
        case "fontDownloadProgress":
            if let channel = event.channel, let progress = event.progress {
                fontDownloadProgress.send((channel, progress))
            }
        case "readingMaterialsChanged": readingMaterialsRevision += 1
        case "syncDataChanged": syncDataRevision += 1
        case "libraryChanged":
            // Keep a single owner for the first snapshot. A sync notification
            // must not supersede it and release the splash before data arrives.
            if preparingLibrary { libraryChangedDuringLaunch = true }
            else { perform { try await self.refreshLibrary() } }
        case "confirm": if let prompt = event.prompt { self.prompt = prompt; NativeAlerts.confirm(prompt, store: self) }
        case "confirmDismissed": if let id = event.id { NativeAlerts.dismissPrompt(id); if prompt?.id == id { prompt = nil } }
        case "readerCurrentPageTabs": session.pageTabs.currentIDs = Set(event.currentPageTabIds ?? [])
        case "readerPageTabs": session.pageTabs.update(event.pageTabs ?? [])
        case "readerDialog": session.dialog = event.dialog
        case "readerMedia": session.media = event.media
        case "readerFootnote":
            receiveFootnote(event.footnote)
        case "readerSearch":
            if let search = event.search {
                session.searchBatch = search
                session.searchBatches.send(search)
            }
        case "txtImport":
            if txtPresentationActive { nextTxtReview = event.txtImport }
            else { txtReview = event.txtImport }
        case "txtImportDismissed":
            if txtReview?.id == event.id { txtReview = nil }
            if nextTxtReview?.id == event.id { nextTxtReview = nil }
        case "dataBusy":
            dataProgress = NativeDataProgress(event)
            launchBrandOverlay?.isHidden = dataBusy
        case "syncRun": applySyncRun(event)
        case "syncProgress": applySyncProgress(event)
        case "bookSyncProgress": applyBookSyncProgress(event)
        case "aiText":
            if let id = event.sessionId {
                session.receiveAiStream(
                    sessionId: id,
                    text: event.text ?? "",
                    reasoning: event.reasoning ?? "",
                    status: event.status ?? "",
                    sources: event.sources ?? [])
            }
        case "restart":
            syncRun = nil
            syncHistory.removeAll()
            bookTransferProgress.removeAll()
            syncSettingsCache = nil
            memberPerksUnlocked = false
            restartRequired = true
            dismissLaunchBrandCover()
        case "toast": showToast(event.message ?? "", success: event.status == "success")
        case "accountChanged":
            if let updated = event.account, (updated.sessionGeneration ?? 0) >= (account?.sessionGeneration ?? 0) {
                account = updated
            }
        case "memberPerks": memberPerksUnlocked = event.enabled ?? false
        case "syncAccessChanged":
            syncSettingsCache = nil
            syncAccessRevision += 1
        case "accountDevicesChanged":
            syncSettingsCache = nil
            accountDevicesRevision += 1
        case "appleCredential":
            if let identifier = event.appleUserIdentifier, let updated = event.account {
                rememberAppleCredentialIdentifier(identifier, for: updated)
            }
        case "accountInvalidated":
            memberPerksUnlocked = false
            // Legacy/fixture events still preserve the selected region and endpoint.
            account = event.account ?? account.map {
                AccountStatus(serverUrl: $0.serverUrl, user: nil, expiresAt: nil, isLoggedIn: false,
                              region: $0.region, requiresDataRestart: $0.requiresDataRestart)
            }
        case "openBook", "openWidgetBook":
            if let id = event.bookId {
                openRequestedBook(id, source: event.type == "openWidgetBook" ? .widget : .external)
            }
        case "openTab": if let tab = event.tab { openRequestedTab(tab) }
        case "closeReader": if readerBook != nil { perform { await self.closeReader() } }
        default: break
        }
    }

    func seriesSnapshot(for id: NativeBookSeries.ID) -> NativeBookSeries? {
        if librarySeriesCache == nil { librarySeriesCache = NativeBookSeries.groups(library) }
        return librarySeriesCache?[id]
    }

    /// The root owns startup, rather than waiting for a tab's onAppear. Cold
    /// launch keeps the Libzora icon page visible until the first destination
    /// is ready, then fades it out over that destination without moving it.
    func prepareLaunch(viewport: CGSize) async {
        guard !launchStarted else { return }
        launchStarted = true
        keepLaunchBrandOverlayOnTop()
        do {
#if DEBUG
            if Bundle.main.bundleIdentifier == "com.kingstacker.libzora.readerfootnotepreview",
               ProcessInfo.processInfo.arguments.contains("--libzora-test-launch-library-failure") {
                throw NativeFailure(message: L("操作失败"))
            }
#endif
            try await refreshLibrary(timeoutNanoseconds: 30_000_000_000)
            try Task.checkCancellation()
        } catch {
            if !libraryLoaded {
                libraryLoadError = Task.isCancelled ? L("书库加载已中断，请重试。") : error.localizedDescription
            }
        }
        let snapshotBooks = library
        let canRestoreBook = canOpenReader
            && libraryLoaded
            && pendingOpenBookId == nil
            && requestedTab == nil
            && txtReview == nil
            && !txtPresentationActive
            && pendingReaderRestore.flatMap { id in snapshotBooks.first(where: { $0.id == id }) } != nil
        let destination = NativeWidgetNavigationPolicy.launchDestination(
            libraryLoaded: libraryLoaded, cancelled: Task.isCancelled, requestedTab: requestedTab,
            hasReader: canRestoreBook || (canOpenReader && pendingOpenBookId != nil)
        )
        if destination == .retry {
            // Do not strand a widget under its cover. Keep the pending target
            // through Retry; only a fresh snapshot can resolve it.
            preparingLibrary = false
            dismissLaunchBrandCover()
            releaseLaunchRestore()
        } else if destination == .shelf {
            // The palette is decorative. Its worker can finish after the first
            // usable frame, and must not hold an explicit widget link hostage.
            startInitialAmbientPreparation(viewport: viewport)
            if !snapshotBooks.isEmpty {
                let snapshotFolders = folders
                let snapshotPreferences = preferences
                let snapshotContinueBookId = continueBookId
                Task {
                    await NativeCoverCache.prepareLibrary(
                        books: snapshotBooks,
                        folders: snapshotFolders,
                        preferences: snapshotPreferences,
                        continueBookId: snapshotContinueBookId,
                        viewport: viewport)
                }
            }
            if libraryLoaded && !snapshotBooks.isEmpty,
               let restoreId = pendingReaderRestore,
               !snapshotBooks.contains(where: { $0.id == restoreId }) {
                pendingReaderRestore = nil
                UserDefaults.standard.removeObject(forKey: Self.lastReaderKey)
            }
            let handoff = createLaunchBrandFadeTransition()
            // A widget link arriving mid-fade can finish this cover before
            // capturing its own (now warm) starting page.
            activeWidgetTabTransition = handoff
            defer {
                handoff?.finish()
                if activeWidgetTabTransition === handoff { activeWidgetTabTransition = nil }
            }
            dismissLaunchBrandCover()
            var transaction = Transaction()
            transaction.disablesAnimations = true
            withTransaction(transaction) {
                preparingLibrary = false
                restoringReader = false
            }
            await NativeDisplayFrame.waitForCommit()
            if Task.isCancelled {
                handoff?.finish()
            } else {
                await handoff?.revealLiveDestination(duration: NativeWidgetNavigationPolicy.launchTransitionDuration)
            }
        } else {
            preparingLibrary = false
            openPendingReaderIfNeeded()
            restorePendingReaderIfNeeded()
        }
        if libraryChangedDuringLaunch {
            libraryChangedDuringLaunch = false
            perform { try await self.refreshLibrary() }
        }
    }

    func refreshLibrary(timeoutNanoseconds: UInt64? = nil) async throws {
        let revision = preferenceRevision
        libraryRefreshRevision += 1
        let refreshRevision = libraryRefreshRevision
        let value: LibrarySnapshot
        do {
            value = try await request("library.get", timeoutNanoseconds: timeoutNanoseconds)
        } catch {
            if refreshRevision == libraryRefreshRevision && !Task.isCancelled {
                libraryLoadError = error.localizedDescription
            }
            throw error
        }
        guard refreshRevision == libraryRefreshRevision else { return }
        // Every assignment re-renders all tabs, even with an equal value.
        if library != value.books { library = value.books }
        if syncRun?.running == false, syncRun?.uploadedBookIDs.isEmpty == false {
            syncRun?.uploadedBookIDs.removeAll()
        }
        if folders != value.collections { folders = value.collections }
        let removalAllowed = value.canRemoveICloudDownload == true
        if canRemoveICloudDownload != removalAllowed { canRemoveICloudDownload = removalAllowed }
        if revision == preferenceRevision && preferenceWrites == 0 { receivePreferences(value.preferences) }
        appliedLibraryRevision = refreshRevision
        if continueBookId != value.continueBookId { continueBookId = value.continueBookId }
        libraryLoadError = nil
        if !libraryLoaded { libraryLoaded = true }
        guard !preparingLibrary else { return }
        openPendingReaderIfNeeded()
        restorePendingReaderIfNeeded()
    }

    private func applyUiLanguage(_ language: String) {
        NativeLocalization.setLanguage(language)
        let effective = NativeLocalization.language
        if uiLanguage != effective { uiLanguage = effective }
    }

    private func applyUiFont(_ font: Int) {
        let normalized = font == 1 ? 1 : 0
        if NativeTheme.useSystemFont != (normalized == 1) {
            NativeTheme.setUseSystemFont(normalized == 1)
        }
        if uiFont != normalized { uiFont = normalized }
    }

    private func receivePreferences(_ value: MobilePreferences) {
        do {
            try preferenceEdits.receive(value)
            if preferences != preferenceEdits.value { preferences = preferenceEdits.value }
            updateOnboardingConfirmation()
        } catch { failure = error.localizedDescription }
    }

    private func updateOnboardingConfirmation() {
        let accepted = preferenceEdits.confirmed.onboardingAccepted
        guard accepted != onboardingConfirmed else { return }
        onboardingConfirmed = accepted
        // Local snapshots and the confirmed preferences can arrive in either order.
        syncPurchase.bind(self)
        cloudPurchase.bind(self)
        if accepted {
            validateAppleCredential()
            openPendingReaderIfNeeded()
            openQueuedReaderIfNeeded()
            restorePendingReaderIfNeeded()
        }
    }

    /// A Binding setter updates the native control immediately. Persistence and
    /// reader reflow complete asynchronously; older replies cannot undo a tap.
    func setPreferences(_ value: MobilePreferences) {
        guard value != preferences else { return }
        do { try preferenceEdits.select(value) }
        catch { failure = error.localizedDescription; return }
        let revision = preferenceRevision
        preferences = preferenceEdits.value
        preferenceWrites += 1
        let precedingSave = preferenceSaveTask
        preferenceSaveTask = Task { [weak self] in
            await precedingSave?.value
            guard let self else { return }
            defer {
                self.preferenceWrites -= 1
                if self.preferenceWrites == 0 { self.preferenceSaveTask = nil }
            }
            // Preserve write order and skip taps superseded before their save
            // starts, so an older request cannot become the persisted choice.
            guard self.preferenceRevision == revision else { return }
            do {
                // Send only user-edited fields; renderer-owned changes such as
                // PDF pinch zoom must not be overwritten by a stale native copy.
                let hadBadges = self.preferenceEdits.confirmed.showBookSyncStatus
                let saved: MobilePreferences = try await self.request("preferences.save", ["preferences": self.preferenceEdits.changes])
                try self.preferenceEdits.saved(saved, revision: revision)
                self.preferences = self.preferenceEdits.value
                self.updateOnboardingConfirmation()
                // A newer tap may already be pending. Compare confirmed snapshots so
                // a badge toggle still refreshes once, even if that tap edits typography.
                if saved.showBookSyncStatus != hadBadges {
                    do { try await self.refreshLibrary() }
                    catch { if !Task.isCancelled { self.failure = error.localizedDescription } }
                }
            } catch {
                self.preferenceEdits.failed(revision: revision)
                self.preferences = self.preferenceEdits.value
                if !Task.isCancelled { self.failure = error.localizedDescription }
            }
        }
    }

    func updateViewport(_ rect: CGRect) {
        guard rect.width > 120, rect.height > 160,
              rect.origin.x.isFinite, rect.origin.y.isFinite else { return }
        viewportRect = rect
    }

    func updateSafeInsets(_ insets: EdgeInsets) {
        windowSafeAreaInsets = insets
        guard openingBookTransition != nil else { return }
        refreshOpeningBookTransitionFrame()
        DispatchQueue.main.async { [weak self] in
            self?.refreshOpeningBookTransitionFrame()
        }
    }

    func perform(_ work: @escaping @MainActor () async throws -> Void) {
        Task {
            do { try await work() }
            catch { if !Task.isCancelled { failure = error.localizedDescription } }
        }
    }

    func command(_ command: String, _ args: [String: Any] = [:], message: String? = nil) async throws {
        let _: Done = try await request(command, args)
        if let message { showToast(message, success: true) }
    }

    func showToast(_ text: String, success: Bool = false) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        toastTask?.cancel()
        toast = NativeToastMessage(text: text, success: success)
        let voiceOver = UIAccessibility.isVoiceOverRunning
        if voiceOver { UIAccessibility.post(notification: .announcement, argument: text) }
        toastTask = Task {
            do { try await Task.sleep(nanoseconds: voiceOver ? 6_000_000_000 : 3_000_000_000) }
            catch { return }
            toast = nil
        }
    }

    func answerPrompt(_ value: NativePrompt, choice: String) {
        prompt = nil
        perform { try await self.command("ui.confirm", ["id": value.id, "choice": choice]) }
    }
}

@MainActor
private enum NativeRuntime {
    static var store: NativeStore?
}

@_cdecl("lz_ios_set_ui_language")
public func setNativeUiLanguage(_ pointer: UnsafePointer<CChar>?) {
    guard let pointer else { return }
    NativeLocalization.setLanguage(String(cString: pointer))
}

@_cdecl("lz_ios_set_ui_font")
@MainActor
public func setNativeUiFont(_ font: Int32) {
    NativeTheme.setUseSystemFont(font == 1)
}

@_cdecl("lz_ios_create_shell")
@MainActor
public func createNativeShell(_ handler: ManagedRequest?, _ readerPointer: UnsafeMutableRawPointer?) -> UnsafeMutableRawPointer? {
    guard let handler, let readerPointer else { return nil }
    NativeTheme.configureControls()
    let readerController = Unmanaged<UIViewController>.fromOpaque(readerPointer).takeUnretainedValue()
    let store = NativeStore(handler: handler, readerController: readerController)
    NativeRuntime.store = store
    let controller = UIHostingController(rootView: NativeShell(store: store))
    store.rootViewController = controller
    controller.view.backgroundColor = .systemBackground
    controller.view.tintColor = .label
    return Unmanaged.passRetained(controller).toOpaque()
}

@_cdecl("lz_ios_release_shell")
@MainActor
public func releaseNativeShell(_ pointer: UnsafeMutableRawPointer?) {
    if let pointer { Unmanaged<UIViewController>.fromOpaque(pointer).release() }
}

@_cdecl("lz_ios_resolve_request")
@MainActor
public func resolveNativeRequest(_ id: Int64, _ json: UnsafePointer<CChar>?) {
    if let json { NativeRuntime.store?.resolve(id, json: String(cString: json)) }
}

@_cdecl("lz_ios_publish_event")
@MainActor
public func publishNativeEvent(_ json: UnsafePointer<CChar>?) {
    if let json { NativeRuntime.store?.receive(String(cString: json)) }
}
