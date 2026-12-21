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
}
func L(_ value: String) -> String { value }

@MainActor final class NativeStore {
    struct Preferences { var onboardingAccepted = true }
    var preferences = Preferences()
    var account: AccountSnapshot? = AccountSnapshot(scope: NativeAccountScope(id: "one")) {
        didSet { if oldValue?.scope != account?.scope { syncRun = nil; syncRefreshTask?.cancel() } }
    }
    var restartRequired = false
    var syncRun: NativeSyncRun?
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
        expect(success.toasts.count == 1 && success.refreshes == 1, "no-change outcome needs one capsule and refresh")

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
        automatic.applySyncProgress(NativeEvent(sessionId: "auto", message: "uploading", totalFiles: 4, completedFiles: 2))
        expect(automatic.syncRun?.completedFiles == 2, "automatic progress must use the app run")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "auto", busy: false, status: "success", message: "done"))
        expect(automatic.syncRun?.message == "" && automatic.toasts == ["done"], "automatic success is transient")
        automatic.syncRun = NativeSyncRun(id: "new", scope: scope, providerID: "official-cloud", message: "working")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun?.id == "new" && automatic.toasts == ["done"], "old outcomes must not replace a newer run")
        automatic.syncRun?.running = false
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "error", message: "stale"))
        expect(automatic.syncRun?.id == "new" && automatic.toasts == ["done"], "old outcomes must not replace a completed newer run")
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "executing", busy: true, message: "working"))
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "new", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun?.id == "executing" && automatic.toasts == ["done"], "engine ownership must supersede a queued UI run and reject its late end")
        automatic.syncRun = nil
        automatic.applySyncRun(NativeEvent(account: automatic.account, providerId: "official-cloud", sessionId: "old", busy: false, status: "success", message: "stale"))
        expect(automatic.syncRun == nil && automatic.toasts == ["done"], "discarded runs must not resurrect after reset")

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
        print("Native sync run tests passed (9 scenarios)")
    }
}
