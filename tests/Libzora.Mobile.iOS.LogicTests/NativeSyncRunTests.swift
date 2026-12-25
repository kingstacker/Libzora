import Foundation

struct NativeAccountScope: Equatable {
    var id: String
    var bridgeArguments: [String: Any] { ["expectedAccountId": id] }
}
struct AccountSnapshot { var scope: NativeAccountScope? }
struct MessageResult: Decodable { let message: String; let warning: String?; let success: Bool?; let paused: Bool? }
struct NativeEvent {
    var account: AccountSnapshot?
    var providerId: String?
    var sessionId: String?
    var busy: Bool?
    var status: String?
    var message: String?
    var totalFiles: Int?
    var completedFiles: Int?
    var bookId: String?
    var direction: String?
    var progress: Double?
    var uploadBytesPerSecond: Int64?
    var historyEntry: String?
}
func L(_ value: String) -> String { value }

@MainActor final class NativeStore {
    struct Preferences { var onboardingAccepted = true }
    var preferences = Preferences()
    var account: AccountSnapshot? = AccountSnapshot(scope: NativeAccountScope(id: "one")) {
        didSet { if oldValue?.scope != account?.scope { syncRun = nil; syncHistory.removeAll(); syncRefreshTask?.cancel() } }
    }
    var restartRequired = false
    var syncRun: NativeSyncRun?
    var syncHistory: [NativeSyncHistoryEntry] = []
    var bookTransferProgress: [String: NativeBookTransferProgress] = [:]
    var syncRefreshTask: Task<Void, Never>?
    var replies = "{\"message\":\"同步完成，当前已是最新。\",\"success\":true}"
    var requestError = false
    var requestDelay: UInt64 = 0
    var requests = 0
    var refreshes = 0
    var toasts: [String] = []
    func request<Value: Decodable>(_ command: String, _ args: [String: Any] = [:]) async throws -> Value {
        requests += 1
        if requestDelay > 0 { try await Task.sleep(nanoseconds: requestDelay) }
        if requestError { throw NSError(domain: "fixture", code: 1) }
        return try JSONDecoder().decode(Value.self, from: Data(replies.utf8))
    }
    func refreshLibrary() async throws { refreshes += 1 }
    func showToast(_ text: String, success: Bool = false) { toasts.append(text) }
}

@main struct NativeSyncRunTests {
    @MainActor static func main() async {
        func expect(_ condition: @autoclosure () -> Bool, _ message: String) {
            precondition(condition(), message)
        }
        func settle(_ store: NativeStore) async {
            for _ in 0..<100 {
                if store.syncRun?.running != true { return }
                try? await Task.sleep(nanoseconds: 10_000_000)
            }
            preconditionFailure("sync did not settle")
        }
        let scope = NativeAccountScope(id: "one")
        let success = NativeStore()
        success.startSync(providerID: "official-cloud", scope: scope)
        await settle(success)
        expect(success.syncRun?.message == "", "successful outcome must not persist in the footer")
        expect(success.toasts.isEmpty && success.refreshes == 1, "settings sync finishes silently and refreshes library")

        let paused = NativeStore()
        paused.replies = "{\"message\":\"paused\",\"paused\":true}"
        paused.startSync(providerID: "official-cloud", scope: scope)
        await settle(paused)
        expect(paused.syncRun?.paused == true && paused.syncRun?.message == "paused", "pause must remain resumable")
        expect(paused.toasts.isEmpty, "pause is retained, not announced as success")

        let failed = NativeStore()
        failed.requestError = true
        failed.startSync(providerID: "official-cloud", scope: scope)
        await settle(failed)
        expect(failed.syncRun?.message.hasPrefix("同步失败") == true, "errors must remain readable")

        let automatic = NativeStore()
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "auto", busy: true, message: "working"))
        automatic.applySyncProgress(NativeEvent(sessionId: "auto", message: "uploading", totalFiles: 4, completedFiles: 2, progress: 0.4, uploadBytesPerSecond: 1_250_000, historyEntry: "开始上传 book.epub（10.0 MB）"))
        expect(automatic.syncRun?.completedFiles == 2 && automatic.syncRun?.currentFileProgress == 0.4 && automatic.syncRun?.uploadBytesPerSecond == 1_250_000, "automatic progress must record file progress and upload speed")
        expect(automatic.syncHistory.last?.message == "开始上传 book.epub（10.0 MB）", "history entry must append to syncHistory")
        automatic.applySyncProgress(NativeEvent(sessionId: "auto", message: "checking", totalFiles: 4, completedFiles: 2))
        expect(automatic.syncRun?.uploadBytesPerSecond == 1_250_000, "progress without a new speed sample must retain the previous speed to avoid flicker")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "auto", busy: false, status: "success", message: "done"))
        expect(automatic.syncRun?.uploadBytesPerSecond == nil, "finishing sync run must clear upload speed")
        expect(automatic.syncRun?.message == "" && automatic.toasts.isEmpty, "automatic success stays silent")
        automatic.syncRun = NativeSyncRun(id: "new", scope: scope, providerID: "official-cloud", message: "working")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun?.id == "new" && automatic.toasts.isEmpty, "old outcomes must not replace a newer run")
        automatic.syncRun?.running = false
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "error", message: "stale"))
        expect(automatic.syncRun?.id == "new" && automatic.toasts.isEmpty, "old outcomes must not replace a completed newer run")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "executing", busy: true, message: "working"))
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "new", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun?.id == "executing" && automatic.toasts.isEmpty, "engine ownership must supersede a queued UI run and reject its late end")
        automatic.syncRun = nil
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun == nil && automatic.toasts.isEmpty, "discarded runs must not resurrect after reset")

        let pull = NativeStore()
        pull.requestDelay = 100_000_000
        async let first: Void = pull.refreshWithSync()
        async let second: Void = pull.refreshWithSync()
        _ = await (first, second)
        expect(pull.requests == 1 && pull.refreshes == 1 && pull.toasts.count == 1, "concurrent pulls must coalesce")

        let leaving = NativeStore()
        leaving.requestDelay = 100_000_000
        let page = Task { @MainActor in await leaving.refreshWithSync() }
        try? await Task.sleep(nanoseconds: 20_000_000)
        page.cancel()
        await page.value
        expect(leaving.requests == 1 && leaving.toasts.count == 1, "leaving a pulled page must not cancel the app transfer")

        let switched = NativeStore()
        switched.requestDelay = 100_000_000
        let oldPull = Task { @MainActor in await switched.refreshWithSync() }
        try? await Task.sleep(nanoseconds: 20_000_000)
        switched.account = AccountSnapshot(scope: NativeAccountScope(id: "two"))
        await oldPull.value
        expect(switched.toasts.isEmpty && switched.refreshes == 0, "old-account pulls must not refresh or announce success")

        let noConsent = NativeStore()
        noConsent.preferences.onboardingAccepted = false
        await noConsent.refreshWithSync()
        expect(noConsent.requests == 0 && noConsent.toasts.isEmpty, "pull must not bypass onboarding")

        let bookProgress = NativeStore()
        let bookA = "11111111-1111-1111-1111-111111111111"
        bookProgress.applyBookSyncProgress(NativeEvent(bookId: bookA.uppercased(), direction: "upload", progress: 0.42))
        expect(bookProgress.transferProgress(for: bookA)?.progress == 0.42, "upload progress must normalize book ID case")
        expect(bookProgress.transferProgress(for: bookA)?.badgeStatus == 0, "upload progress maps to upload badge")
        bookProgress.applyBookSyncProgress(NativeEvent(bookId: bookA, direction: "download", progress: 1.5))
        expect(bookProgress.transferProgress(for: bookA)?.progress == 1.0, "progress must clamp to 1.0")
        expect(bookProgress.transferProgress(for: bookA)?.badgeStatus == 2, "download progress maps to download badge")
        bookProgress.applyBookSyncProgress(NativeEvent(bookId: bookA, direction: "download", progress: nil))
        expect(bookProgress.transferProgress(for: bookA) == nil, "nil progress must clear transfer overlay")
        bookProgress.applySyncRun(NativeEvent(account: bookProgress.account, providerId: "official-cloud", sessionId: "run1", busy: true, message: "syncing"))
        bookProgress.applyBookSyncProgress(NativeEvent(bookId: bookA, direction: "upload", progress: 0.75))
        bookProgress.applySyncRun(NativeEvent(account: bookProgress.account, providerId: "official-cloud", sessionId: "run1", busy: false, status: "success", message: "done"))
        expect(bookProgress.bookTransferProgress.isEmpty, "finishing sync run must clear per-book transfer progress")
        print("Native sync run tests passed (10 scenarios)")
    }
}
